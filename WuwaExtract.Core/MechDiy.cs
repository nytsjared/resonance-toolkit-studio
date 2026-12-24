using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Assets.Exports.SkeletalMesh;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>The mech's parts, paint and presets: WW_MechDIY.json with its icons, and the whole mech for the previews.
/// The blueprint's body mesh is a plain stand-in; the game lays the part meshes (head, torso, legs, thrusters, weapon) over it and gives
/// them their materials at run time from a DataAsset per part (materials by slot index).</summary>
public static class MechDiy
{
    public const string FileName = "Client/Content/Aki/WW_MechDIY.json";
    const string Db = "db_Mecha.db", Root = "Client/Content/Aki/Character/MobilityKit/Mech/";

    public record Result(int Parts, int Colors, int Presets, int Icons, int IconsFailed, string Path, List<string> Notes);

    /// <summary>One mesh of the mech: its materials by slot, and the blueprint component and bone that carry it.</summary>
    public record PartMesh(string Mesh, List<string> Slots, List<string> Materials, string Component, string Parent, string Bone, bool MaterialsGuessed = false,
                           bool PlacedByAnimation = false);

    sealed record Part(long Id, int Type, string DataAsset, List<PartMesh> Meshes);
    sealed record Model(string Blueprint, string Body, List<Part> Parts, List<PartMesh> Fixed, Dictionary<int, int> Defaults);

    static readonly object Gate = new();
    static IFileProvider cachedFor; static Model cached;

    static string S(string v) => string.IsNullOrEmpty(v) ? null : v;
    static string Pkg(string gamePath) => S(gamePath) is { } p ? Rules.Normalize(p, out _) : null;
    static string Leaf(string p) => p.Substring(p.LastIndexOf('/') + 1);
    static bool IsEmpty(string material) => material == null || Leaf(material) is "M_Empty" or "MI_Empty" or "M_RayTrace_Empty";

    /// <summary>A package of the mech (its blueprint, body or one of its parts).</summary>
    public static bool IsMech(string package) => package != null && package.StartsWith(Root, StringComparison.OrdinalIgnoreCase);

    /// <summary>The mech as it stands by default (default parts and launchers; not the thrusters, whose bones rest
    /// on the ground beside the feet until an animation moves them), with its body mesh (only its bones are used), or
    /// null when the blueprint is not the mech's or the game has no mech table.</summary>
    public static (string Body, List<PartMesh> Meshes)? Whole(IFileProvider prov, string blueprint)
    {
        if (!IsMech(blueprint) || Read(prov) is not { } m || !m.Blueprint.Equals(blueprint, StringComparison.OrdinalIgnoreCase)) return null;
        var list = m.Parts.Where(p => m.Defaults.ContainsValue((int)p.Id)).SelectMany(p => p.Meshes).Where(x => !x.PlacedByAnimation).Concat(m.Fixed).ToList();
        return list.Count == 0 ? null : (m.Body, list);
    }

    /// <summary>The materials (by slot) the game gives a mesh of the mech, or null when the mesh is not one of its parts.</summary>
    public static List<string> MaterialsOf(IFileProvider prov, string mesh)
    {
        if (!IsMech(mesh) || Read(prov) is not { } m) return null;
        return m.Parts.SelectMany(p => p.Meshes).Concat(m.Fixed).FirstOrDefault(x => x.Mesh.Equals(mesh, StringComparison.OrdinalIgnoreCase))?.Materials;
    }

    static Model Read(IFileProvider prov)
    {
        lock (Gate)
        {
            if (ReferenceEquals(cachedFor, prov)) return cached;
            Model m = null;
            try { m = ReadModel(prov); } catch (Exception) { }
            cachedFor = prov; cached = m;
            return m;
        }
    }

    static bool HasTable(IFileProvider prov) => prov.TryGetGameFile("Client/Content/Aki/ConfigDB/" + Db, out _);

    static Model ReadModel(IFileProvider prov)
    {
        if (!HasTable(prov)) return null;
        var models = Weapons.Table(prov, Db, "mechamodel", "Id");
        if (models.Count == 0) return null;
        var row = models[0].row;
        string bp = Roles.BlueprintOf(Roles.Preload(prov, new HashSet<int> { row.Int(8) }).GetValueOrDefault(row.Int(8)));
        if (bp == null) return null;
        string folder = bp.Substring(0, bp.LastIndexOf('/')), body = folder + "/Model/" + Leaf(folder);
        var exports = Roles.ComponentExports(prov.LoadPackage(bp + ".uasset"));
        var carried = Blueprint.ReadAttachments(exports);
        // components whose mesh the game sets at run time (the thrusters)
        var open = exports.OfType<JObject>().Where(o => (string)o["Type"] == "SCS_Node").Select(o => o["Properties"] as JObject)
            .Where(p => p?["InternalVariableName"] != null && ((string)p["ComponentClass"]?["ObjectName"] ?? "").Contains("SkeletalMeshComponent")
                        && carried.All(a => a.Component != (string)p["InternalVariableName"])).ToList();
        var meshes = prov.Files.Keys.Where(k => k.StartsWith(Root, StringComparison.OrdinalIgnoreCase) && k.Contains("/Model/", StringComparison.OrdinalIgnoreCase)
                                                && k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase)).Select(k => k.Substring(0, k.Length - 7)).ToList();
        var defaults = row.Tables(13).ToDictionary(t => t.Int(0), t => t.Int(1));
        var rows = Weapons.Table(prov, Db, "mechapart", "Id").OrderBy(x => x.key).ToList();
        var parts = new List<Part>();
        var weaponCarrier = new Dictionary<int, Attachment>();   // part type -> the component of its default mesh
        foreach (var pass in new[] { true, false })
            foreach (var (id, r) in rows.Where(x => defaults.ContainsValue((int)x.key) == pass))
            {
                int type = r.Int(1);
                string da = Pkg(r.Str(21));
                if (da == null) continue;
                var mats = Materials(prov, da);
                string name = Leaf(da);   // DA_Fx_<mesh>[_Normal]; a pair of meshes is <mesh>_L and <mesh>_R
                if (name.StartsWith("DA_Fx_", StringComparison.OrdinalIgnoreCase)) name = name.Substring(6);
                if (name.EndsWith("_Normal", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 7);
                var own = new[] { name, name + "_L", name + "_R" }.Select(n => meshes.FirstOrDefault(k => Leaf(k).Equals(n, StringComparison.OrdinalIgnoreCase))).Where(k => k != null).ToList();
                var list = new List<PartMesh>();
                foreach (var mesh in own)
                {
                    var at = carried.FirstOrDefault(a => a.Mesh.Equals(mesh, StringComparison.OrdinalIgnoreCase));
                    if (at != null) weaponCarrier[type] = at;
                    else if (own.Count == 1) at = weaponCarrier.GetValueOrDefault(type);
                    string comp = at?.Component, parent = at?.Parent, bone = at?.Bone;
                    bool animated = false;
                    if (at == null && open.FirstOrDefault(p => ((string)p["InternalVariableName"]).EndsWith(mesh.Substring(mesh.Length - 1), StringComparison.Ordinal)) is { } node)
                        (comp, parent, bone, animated) = ((string)node["InternalVariableName"], (string)node["ParentComponentOrVariableName"], (string)node["AttachToName"], true);
                    list.Add(new PartMesh(mesh, SlotNames(prov, mesh).names, mats, comp, parent, bone, PlacedByAnimation: animated));
                }
                parts.Add(new Part(id, type, da, list));
            }
        parts = parts.OrderBy(p => p.Id).ToList();
        // the launchers: carried by the blueprint, no parts of the table. A mesh holding empty materials gets the material of its slot's name
        var known = parts.SelectMany(p => p.Meshes).Select(x => x.Mesh).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var all = parts.SelectMany(p => p.Meshes).SelectMany(x => x.Slots.Zip(x.Materials)).ToList();
        var fixedMeshes = new List<PartMesh>();
        foreach (var a in carried.Where(a => !known.Contains(a.Mesh) && a.Component != "CharacterMesh0"))
        {
            var (names, mats) = SlotNames(prov, a.Mesh);
            bool guessed = mats.Any(IsEmpty);
            if (guessed) mats = names.Select((n, i) => IsEmpty(mats[i]) ? all.FirstOrDefault(x => x.First.Equals(n, StringComparison.OrdinalIgnoreCase)).Second ?? mats[i] : mats[i]).ToList();
            fixedMeshes.Add(new PartMesh(a.Mesh, names, mats, a.Component, a.Parent, a.Bone, guessed));
        }
        return new Model(bp, body, parts, fixedMeshes, defaults);
    }

    static List<string> Materials(IFileProvider prov, string dataAsset)
    {
        var x = JArray.Parse(JsonConvert.SerializeObject(prov.LoadPackage(dataAsset + ".uasset").GetExports()));
        // the asset holds the same list twice (its own setting and a copy in a sub-object): the first one counts
        var list = x.SelectTokens("..ReplaceBaseMaterials").OfType<JArray>().FirstOrDefault(l => l.Count > 0) ?? new JArray();
        return list.Select(t => t is JObject o && (string)o["ObjectPath"] is { } path ? Rules.Normalize(path, out _) : null).ToList();
    }

    static (List<string> names, List<string> materials) SlotNames(IFileProvider prov, string mesh)
    {
        var m = prov.LoadPackage(mesh + ".uasset").GetExports().OfType<USkeletalMesh>().FirstOrDefault();
        var l = m?.SkeletalMaterials ?? Array.Empty<FSkeletalMaterial>();
        return (l.Select(s => s.MaterialSlotName.Text).ToList(),
                l.Select(s => s.MaterialInterface?.ResolvedObject?.GetPathName() is { } p ? Rules.Normalize(p, out _) : null).ToList());
    }

    /// <summary>Writes the table and its icons; with withParts also every part's meshes, materials and textures (parts that are not
    /// worn by default are not reached from the blueprint). Nothing is written when the game has no mech table.</summary>
    public static Result Run(IFileProvider prov, string exportRoot, Action<string> log, string gameVersion = null, CancellationToken cancel = default, bool withParts = false)
    {
        var notes = new List<string>();
        if (!HasTable(prov) || ReadModel(prov) is not { } model) { log?.Invoke("mech: no mech table in the game files"); return new Result(0, 0, 0, 0, 0, null, notes); }
        using var imports = new ImportCache();   // packages several entries refer to are opened once
        var models = Weapons.Table(prov, Db, "mechamodel", "Id").OrderBy(x => x.key).ToList();
        var types = Weapons.Table(prov, Db, "mechaparttype", "Id").OrderBy(x => x.key).ToList();
        var zones = Weapons.Table(prov, Db, "mechadyezone", "Id").OrderBy(x => x.key).ToList();
        var partRows = Weapons.Table(prov, Db, "mechapart", "Id").ToDictionary(x => x.key, x => x.row);
        var colors = Weapons.Table(prov, Db, "mechadyecolor", "Id").OrderBy(x => x.key).ToList();
        var presets = Weapons.Table(prov, Db, "mechapreset", "Id").OrderBy(x => x.key).ToList();
        var presetParts = Weapons.Table(prov, Db, "mechapresetpart", "Id");
        var keys = models.Select(x => x.row.Str(1)).Concat(types.Select(x => x.row.Str(1))).Concat(zones.Select(x => x.row.Str(1)))
            .Concat(partRows.Values.SelectMany(r => new[] { r.Str(2), r.Str(4) })).Concat(colors.Select(x => x.row.Str(3))).Concat(presets.Select(x => x.row.Str(3)))
            .Where(k => S(k) != null).Distinct(StringComparer.Ordinal).ToList();
        var en = Roles.Texts(prov, "en", keys);
        JToken T(string k) => k != null && en.TryGetValue(k, out var t) ? t : JValue.CreateNull();
        JObject Named(long id, string key) => new() { ["id"] = id, ["name_key"] = key, ["name_en"] = T(key) };
        var icons = new List<string>();
        JObject Icons(params (string name, string path)[] list)
        {
            var o = new JObject();
            foreach (var (n, p) in list) if (Pkg(p) is { } pkg) { o[n] = pkg; icons.Add(pkg); }
            return o;
        }
        JArray SlotRows(PartMesh p) => new(p.Slots.Select((n, i) => new JObject { ["index"] = i, ["slot"] = n, ["material"] = i < p.Materials.Count ? p.Materials[i] : null }));
        var hex = colors.ToDictionary(c => (int)c.key, c => c.row.Str(5));
        var defaults = models.ToDictionary(m => (int)m.key, m => m.row.Tables(13).ToDictionary(t => t.Int(0), t => t.Int(1)));

        var mechRows = new JArray(models.Select(m =>
        {
            var o = Named(m.key, m.row.Str(1));
            o["model_id"] = m.row.Int(8);
            o["blueprint"] = model.Blueprint; o["body_mesh"] = model.Body;
            o["icons"] = Icons(("avatar", m.row.Str(3)), ("title", m.row.Str(2)));
            o["default_parts"] = new JObject(defaults[(int)m.key].Select(d => new JProperty(d.Key.ToString(), d.Value)));
            return o;
        }));
        if (models.Count > 1) notes.Add($"{models.Count} mechs in the table; meshes and attachments are read from the first one's blueprint");
        var typeRows = new JArray(types.Select(t => { var o = Named(t.key, t.row.Str(1)); o["icons"] = Icons(("sprite", t.row.Str(2)), ("icon", t.row.Str(3))); return o; }));
        var zoneRows = new JArray(zones.Select(z =>
        {
            var o = Named(z.key, z.row.Str(1));
            o["parameter"] = $"{z.key - 1}_DyeColor"; o["mask_channel"] = z.key is >= 1 and <= 4 ? "RGBA"[(int)z.key - 1].ToString() : null;
            o["icons"] = Icons(("sprite", z.row.Str(2)));
            return o;
        }));
        var parts = new JArray();
        foreach (var p in model.Parts)
        {
            var r = partRows[p.Id];
            if (p.Meshes.Count == 0) notes.Add($"part {p.Id}: no mesh found for {Leaf(p.DataAsset)}");
            foreach (var x in p.Meshes.Where(x => x.Slots.Count != x.Materials.Count)) notes.Add($"{Leaf(x.Mesh)}: {x.Slots.Count} slots, {x.Materials.Count} materials");
            var o = new JObject { ["id"] = p.Id, ["part_type"] = p.Type, ["name_key"] = r.Str(2), ["name_en"] = T(r.Str(2)), ["desc_key"] = r.Str(4), ["desc_en"] = T(r.Str(4)) };
            o["icons"] = Icons(("icon", r.Str(3)), ("icon_160", r.Str(22)), ("icon_80", r.Str(23)));
            o["mechs"] = new JArray(r.Ints(16)); o["model_ids"] = new JArray(r.Ints(17)); o["default_colors"] = new JArray(r.Ints(12));
            o["data_asset"] = p.DataAsset;
            o["meshes"] = new JArray(p.Meshes.Select(x => new JObject
            {
                ["mesh"] = x.Mesh, ["slots"] = SlotRows(x),
                ["attach"] = x.Component == null ? null : new JObject { ["component"] = x.Component, ["parent"] = x.Parent, ["bone"] = x.Bone },
            }));
            parts.Add(o);
        }
        var colorRows = new JArray(colors.Select(c =>
        {
            string h = c.row.Str(5);
            var o = new JObject { ["id"] = c.key, ["part_type"] = c.row.Int(1), ["zone"] = c.row.Int(2), ["name_key"] = c.row.Str(3), ["name_en"] = T(c.row.Str(3)), ["hex"] = h };
            o["linear_rgb"] = h is { Length: >= 7 } ? new JArray(new[] { 1, 3, 5 }.Select(i => Math.Round(Convert.ToInt32(h.Substring(i, 2), 16) / 255.0, 6))) : null;
            o["icons"] = Icons(("icon", c.row.Str(4)), ("icon_160", c.row.Str(10)), ("icon_80", c.row.Str(11)));
            return o;
        }));
        var presetRows = new JArray(presets.Select(p =>
        {
            var o = Named(p.key, p.row.Str(3));
            int mech = p.row.Int(1);
            o["mech"] = mech; o["sort"] = p.row.Int(5); o["icons"] = Icons(("card", p.row.Str(4)));
            o["parts"] = new JArray(presetParts.Where(x => x.row.Int(1) == p.key).OrderBy(x => x.row.Int(2)).Select(x =>
            {
                int type = x.row.Int(2), part = x.row.Int(3);
                var z = x.row.Tables(4);
                return new JObject
                {
                    ["part_type"] = type, ["part"] = part != 0 ? part : defaults.GetValueOrDefault(mech)?.GetValueOrDefault(type) ?? 0, ["part_given"] = part != 0,
                    ["zone_colors"] = new JObject(z.Select(t => new JProperty(t.Int(0).ToString(), t.Int(1)))),
                    ["zone_hex"] = new JObject(z.Select(t => new JProperty(t.Int(0).ToString(), hex.GetValueOrDefault(t.Int(1))))),
                };
            }));
            return o;
        }));
        var doc = new JObject
        {
            ["format"] = "wuwa.mech_diy", ["version"] = 1, ["game_version"] = gameVersion,
            ["generated"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
            ["source"] = "ConfigDB/db_Mecha.db (mechamodel, mechapart, mechaparttype, mechadyezone, mechadyecolor, mechapreset, mechapresetpart); names lang_multi_text; materials from each part's data_asset (replaced by slot index)",
            ["note"] = "icons are package paths, exported beside as <icon>.png + .json (\"sprite\" / \"title\" entries are UI sprites: <sprite>.png is their rectangle cut out of the atlas texture). " +
                       "linear_rgb = hex / 255, used as linear values without an sRGB conversion. default_colors = the four colours of the \"no change\" slot, zones 1 to 4. A preset part with part_given false " +
                       "names no part of its own: the mech's default part is filled in. attach = the blueprint component that carries the mesh (thrusters and the second sword: the component is there, the game sets the mesh at run time).",
            ["mechs"] = mechRows, ["part_types"] = typeRows, ["zones"] = zoneRows, ["parts"] = parts, ["colors"] = colorRows, ["presets"] = presetRows,
            ["fixed_attachments"] = new JArray(model.Fixed.Select(x => new JObject
            {
                ["component"] = x.Component, ["mesh"] = x.Mesh, ["parent"] = x.Parent, ["bone"] = x.Bone, ["slots"] = SlotRows(x),
                ["materials_from"] = x.MaterialsGuessed ? "slot name (the mesh holds empty materials and no table names the real ones)" : "mesh",
            })),
        };
        string path = Path.Combine(exportRoot, FileName.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllText(path, doc.ToString(Formatting.Indented) + "\n", new UTF8Encoding(false));
        foreach (var n in notes) log?.Invoke("mech: " + n);
        log?.Invoke($"mech: {parts.Count} parts, {colorRows.Count} colours, {presetRows.Count} presets -> {path}");
        var (ok, failed) = VehicleDiy.WriteIcons(prov, exportRoot, icons, log, cancel, "mech");
        if (withParts)
        {
            var ex = new ChainExtractor(prov, new ChainOptions { OutDir = exportRoot, Log = log, Cancel = cancel });
            foreach (var p in model.Parts)
            {
                cancel.ThrowIfCancellationRequested();
                foreach (var x in p.Meshes) ex.Run(x.Mesh, "<mech part>");
                ex.Run(p.DataAsset, "<mech part>");   // brings the part's materials and their textures
            }
            foreach (var mat in model.Fixed.SelectMany(x => x.Materials).Where(x => !IsEmpty(x)).Distinct(StringComparer.OrdinalIgnoreCase)) ex.Run(mat, "<mech part>");
            ExportRecord.AddShared(exportRoot, "mechs", ex.Exported);
            foreach (var e in ex.Errors) log?.Invoke($"mech: error {e.Package}: {e.Error}");
            log?.Invoke($"mech: {ex.Exported.Count} packages of its parts exported");
        }
        return new Result(parts.Count, colorRows.Count, presetRows.Count, ok, failed, path, notes);
    }
}
