using System.Text;
using System.Text.RegularExpressions;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Assets.Exports.SkeletalMesh;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>Character accessories (饰品, "Shipin"): Client/Content/Aki/WW_CharacterAccessories.json
/// from what the game applies, plus their icons, meshes, ABPs and animations.
/// Source and equip path (JavaScript): CharacterOutlookComponent.js equips CreatureData.GetOrnamentIds() merged with the skin's
/// defaults (RoleOrnamentModel.MergeDefaultOrnaments: a DefaultOrnament row of the skin, unless a worn ornament has its
/// OrGroupId); GetDecorationModelId = Ornament.ModelId[0], [1] for the female Rover; BaseOutlookComponent.js (DecorationItem)
/// reads that row of Data/Entity/CDT_DecorationConfig: SkeletalMesh (or StaticMesh), AnimBlueprint, then either
/// SetMasterFollow (leader pose of the component SubMeshName, attached at its origin, no transform) or AttachSocket[0] on the
/// character mesh with AttachTrans[k] as the relative transform, k = SkinAttachTrans[skin id] when set, else 0.
/// The ornament rows: ConfigDB/db_ornament.db Ornament (fields: Core/Define/Config/Ornament.js).</summary>
public static class CharacterAccessories
{
    public const string FileName = "Client/Content/Aki/WW_CharacterAccessories.json";
    const string OrnamentDb = "db_ornament.db";
    static readonly Regex RoleModelFolder = new(@"/Game/Aki/(Character/Role/[\w/]+?/\w+Md\d{5})/", RegexOptions.CultureInvariant);

    public record Result(int Accessories, int Icons, int IconsFailed, string Path, List<string> Notes);

    static string S(string v) => string.IsNullOrEmpty(v) ? null : v;
    static string Pkg(string gamePath) => S(gamePath) is { } p ? Rules.Normalize(p, out _) : null;
    static string Leaf(string p) => p.Substring(p.LastIndexOf('/') + 1);

    public static Result Run(IFileProvider prov, string exportRoot, Action<string> log, string gameVersion = null, string language = "en",
                             CancellationToken cancel = default)
    {
        var notes = new List<string>();
        using var imports = new ImportCache();   // packages several entries refer to are opened once
        // Ornament.js slots: 0 Id, 1 QualityId, 2 RoleSkinIds, 3 DefaultOrnament, 4 OrGroupId, 5 Name, 10 TypeDescription,
        // 12 SortIndex, 15 Icon, 16 IconMiddle, 17 IconSmall, 19 ModelId (int[]), 31 HideInUi, 39 UiModelEquipTags
        var rows = Weapons.Table(prov, OrnamentDb, "Ornament", "Id");
        if (rows.Count == 0) { log?.Invoke("character accessories: no Ornament rows (db_ornament.db missing?)"); return new Result(0, 0, 0, null, notes); }

        // skins: roleskin id -> (role id, title key, model package)
        var skins = new Dictionary<long, (long role, string titleKey, string model)>();
        ModelNames.Rows(prov, Cues.RoleDb, "SELECT Id, RoleId, BinData FROM roleskin", rd =>
        {
            if (rd.IsDBNull(2)) return;
            string text = Encoding.ASCII.GetString((byte[])rd.GetValue(2));
            var m = RoleModelFolder.Match(text);
            string model = m.Success ? "Client/Content/Aki/" + m.Groups[1].Value + "/Model/" + Leaf(m.Groups[1].Value) : null;
            skins[Convert.ToInt64(rd.GetValue(0))] = (Convert.ToInt64(rd.GetValue(1)), $"RoleSkin_{rd.GetValue(0)}_TitleName", model);
        });
        var roles = Roles.Playable(prov, "en").Where(r => r.Id != null).GroupBy(r => r.Id.Value).ToDictionary(g => g.Key, g => g.First());

        var keys = rows.Select(r => S(r.row.Str(5))).Where(k => k != null)
            .Concat(rows.SelectMany(r => r.row.Ints(2)).Distinct().Where(s => skins.ContainsKey(s)).Select(s => skins[s].titleKey)).Distinct().ToList();
        var en = Roles.Texts(prov, "en", keys);
        var loc = language != "en" ? Roles.Texts(prov, language, keys) : null;
        var deco = VehicleDiy.DecorationConfig(prov, notes);
        var icons = new List<string>();
        var assets = new List<(string mesh, List<string> abps, List<string> anims)>();
        var bpAttach = new Dictionary<string, List<Attachment>>(StringComparer.OrdinalIgnoreCase);
        List<Attachment> Attachments(string bp)
        {
            if (bp == null) return new List<Attachment>();
            if (bpAttach.TryGetValue(bp, out var l)) return l;
            try { l = Blueprint.ReadAttachments(Roles.ComponentExports(prov.LoadPackage(bp + ".uasset"))); }
            catch (Exception x) { notes.Add($"{bp}: {x.GetType().Name}: {x.Message}"); l = new List<Attachment>(); }
            return bpAttach[bp] = l;
        }

        var list = new JArray();
        foreach (var r in rows.OrderBy(x => x.key))
        {
            long id = r.key;
            cancel.ThrowIfCancellationRequested();
            string nameKey = S(r.row.Str(5));
            var o = new JObject { ["id"] = id, ["name_key"] = nameKey, ["name_en"] = nameKey != null && en.TryGetValue(nameKey, out var t) ? t : null };
            if (loc != null) o["name"] = nameKey != null && loc.TryGetValue(nameKey, out var lt) ? lt : null;
            o["quality"] = r.row.Int(1);
            o["group"] = r.row.Int(4);
            o["sort"] = r.row.Int(12);
            o["default"] = r.row.Bool(3);
            o["hide_in_ui"] = r.row.Bool(31);
            var ic = new JObject();
            foreach (var (n, slot) in new[] { ("icon", 15), ("icon_middle", 16), ("icon_small", 17) })
                if (Pkg(r.row.Str(slot)) is { } p) { ic[n] = p; icons.Add(p); }
            o["icons"] = ic;
            var models = r.row.Ints(19);
            var skinIds = r.row.Ints(2);
            o["any_character"] = skinIds.Count == 0;

            // variants: one per ModelId (Rover: [0] male, [1] female)
            var variants = new JArray();
            for (int k = 0; k < models.Count; k++)
            {
                var v = new JObject { ["model_id"] = models[k], ["for"] = models.Count > 1 ? (k == 0 ? "default / male Rover" : "female Rover") : "all" };
                if (!deco.TryGetValue(models[k].ToString(), out var dc)) { v["error"] = "no CDT_DecorationConfig row"; notes.Add($"accessory {id}: model {models[k]} has no CDT_DecorationConfig row"); variants.Add(v); continue; }
                bool useStatic = (bool?)VehicleDiy.Field(dc, "UseStaticMesh") ?? false;
                string mesh = VehicleDiy.Asset(VehicleDiy.Field(dc, useStatic ? "StaticMesh" : "SkeletalMesh"));
                string abp = VehicleDiy.Asset(VehicleDiy.Field(dc, "AnimBlueprint"));
                if (abp != null && abp.EndsWith("_C", StringComparison.Ordinal)) abp = abp.Substring(0, abp.Length - 2);
                var linked = new List<string>();
                var anims = abp != null ? VehicleDiy.AbpAnims(prov, abp, linked) : new List<string>();
                bool master = (bool?)VehicleDiy.Field(dc, "SetMasterFollow") ?? false;
                string sub = (string)VehicleDiy.Field(dc, "SubMeshName");
                var sockets = (VehicleDiy.Field(dc, "AttachSocket") as JArray)?.Select(x => (string)x).ToList() ?? new List<string>();
                var trans = (VehicleDiy.Field(dc, "AttachTrans") as JArray)?.OfType<JObject>().ToList() ?? new List<JObject>();
                v["mesh"] = mesh; v["static_mesh"] = useStatic; v["mesh_in_paks"] = mesh != null && prov.TryGetGameFile(mesh + ".uasset", out _);
                v["anim_blueprint"] = abp;
                if (linked.Count > 0) v["linked_anim_blueprints"] = new JArray(linked);
                v["anims"] = new JArray(anims);
                var real = anims.Where(a => !Leaf(a).Contains("Empty", StringComparison.OrdinalIgnoreCase)).ToList();   // EmptyAnimSeq: a physics-only ABP's placeholder
                v["idle_anim"] = real.Count == 1 ? real[0] : real.FirstOrDefault(a => Regex.IsMatch(Leaf(a), "Stand|Idle|Pose|Loop", RegexOptions.IgnoreCase)) ?? real.FirstOrDefault();
                v["physics_asset"] = PhysicsAsset(prov, mesh, useStatic);
                v["kawaii_physics"] = abp != null && AbpUsesKawaii(prov, new[] { abp }.Concat(linked));
                v["placement"] = master
                    ? new JObject
                    {
                        ["mode"] = "leader_pose", ["follow_component"] = sub == "None" ? null : sub,
                        ["note"] = "SetMasterFollow: skinned to the character; it follows the component follow_component of the character's blueprint (leader pose) and is attached to it at its origin with no transform",
                    }
                    : new JObject
                    {
                        ["mode"] = "socket", ["socket"] = sockets.FirstOrDefault() is { } so && so != "None" ? so : null,
                        ["transforms"] = new JArray(trans.Select(VehicleDiy.Transform)),
                        ["skin_transform_index"] = VehicleDiy.Field(dc, "SkinAttachTrans")?.DeepClone() ?? new JArray(),
                        ["note"] = "attached to the character mesh at socket (a bone or mesh socket; null = the component origin) with transforms[k] as the relative transform (cm, quaternion x y z w, scale); k per skin below",
                    };
                v["hide_tags"] = VehicleDiy.Field(dc, "HideTags")?.DeepClone();
                v["display_tags"] = VehicleDiy.Field(dc, "DisplayTags")?.DeepClone();
                v["effects"] = (VehicleDiy.Field(dc, "Effects") as JArray)?.Count ?? 0;
                v["config_row"] = models[k].ToString();
                variants.Add(v);
                assets.Add((mesh, new[] { abp }.Concat(linked).Where(x => x != null).ToList(), anims));
            }
            o["variants"] = variants;

            // who wears it: per skin of RoleSkinIds, its character, model, the variant and transform the game picks
            var owners = new JArray();
            foreach (var sid in skinIds)
            {
                var so = new JObject { ["skin_id"] = sid };
                if (skins.TryGetValue(sid, out var sk))
                {
                    var role = roles.GetValueOrDefault(sk.role);
                    bool female = sk.model != null && Regex.IsMatch(sk.model, "PlayerFemale|Nvzhu", RegexOptions.IgnoreCase);
                    int vi = models.Count > 1 && female ? 1 : 0;
                    so["role_id"] = sk.role;
                    so["character"] = role?.Name;
                    so["skin_name"] = en.GetValueOrDefault(sk.titleKey);
                    so["model"] = sk.model;
                    so["blueprint"] = role?.Blueprint;
                    so["variant"] = vi;
                    so["default_worn"] = r.row.Bool(3);
                    if (vi < variants.Count && variants[vi] is JObject vv && vv["placement"] is JObject pl)
                    {
                        if ((string)pl["mode"] == "socket")
                        {
                            int ti = (pl["skin_transform_index"] as JArray)?.OfType<JObject>().FirstOrDefault(e => (string)e["Key"] == sid.ToString())?["Value"]?.Value<int>() ?? 0;
                            so["transform_index"] = ti;
                        }
                        else if ((string)pl["follow_component"] is { } fc && role?.Blueprint != null)
                        {
                            var at = Attachments(role.Blueprint).FirstOrDefault(a => a.Component == fc);
                            so["follow"] = at == null ? null : new JObject
                            {
                                ["component"] = at.Component, ["mesh"] = at.Mesh, ["parent"] = at.Parent, ["socket"] = at.Bone,
                                ["location"] = at.Location != null ? new JArray(at.Location) : null, ["rotation_pyr"] = at.Rotation != null ? new JArray(at.Rotation) : null,
                                ["scale"] = at.Scale != null ? new JArray(at.Scale) : null, ["visible"] = at.Visible,
                            };
                            if (at == null) notes.Add($"accessory {id}: {fc} not in {Leaf(role.Blueprint)}");
                        }
                    }
                }
                else so["error"] = "no roleskin row";
                owners.Add(so);
            }
            o["owners"] = owners;
            o["characters"] = new JArray(owners.OfType<JObject>().Select(x => (string)x["character"]).Where(x => x != null).Distinct());
            list.Add(o);
        }

        var doc = new JObject
        {
            ["format"] = "wuwa.character_accessories", ["version"] = 1, ["game_version"] = gameVersion,
            ["generated"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
            ["source"] = "ConfigDB/db_ornament.db Ornament (names lang_multi_text, skins db_role roleskin) -> ModelId -> Data/Entity/CDT_DecorationConfig; " +
                         "equip code Game/NewWorld/Character/Common/Component/CharacterOutlookComponent.js + Game/NewWorld/Common/Component/BaseOutlookComponent.js",
            ["note"] = "default true = worn by default on its skins (RoleOrnamentModel.MergeDefaultOrnaments), unless another worn accessory has the same " +
                       "group (OrGroupId, 0 = none); owners = the skins that may wear it (RoleSkinIds) with the variant (Rover: 0 male, 1 female) and, for a " +
                       "socket placement, the transform index the game uses on that skin; hide_tags = gameplay tags under which the game hides it",
            ["accessories"] = list,
        };
        string path = Path.Combine(exportRoot, FileName.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllText(path, doc.ToString(Formatting.Indented) + "\n", new UTF8Encoding(false));
        foreach (var n in notes) log?.Invoke("character accessories: " + n);
        log?.Invoke($"character accessories: {list.Count} accessories -> {path}");

        var (ni, nf) = Catalog.WriteIcons(prov, exportRoot, icons, log, cancel);
        if (assets.Count > 0)
        {
            var exMesh = new ChainExtractor(prov, new ChainOptions { OutDir = exportRoot, Log = log, Cancel = cancel });
            var exAnim = new ChainExtractor(prov, new ChainOptions { OutDir = exportRoot, MaxDepth = 0, Log = log, Cancel = cancel });
            foreach (var (mesh, abps, anims) in assets.DistinctBy(a => a.mesh))
            {
                cancel.ThrowIfCancellationRequested();
                if (mesh != null && prov.TryGetGameFile(mesh + ".uasset", out _)) exMesh.Run(mesh, "<accessory>");
                foreach (var b in abps) exAnim.Run(b, "<accessory>");
                foreach (var a in anims) exAnim.Run(a, abps.FirstOrDefault() ?? "<accessory>");
            }
            ExportRecord.AddShared(exportRoot, "accessories", exMesh.Exported.Concat(exAnim.Exported));
            foreach (var m in exMesh.Missing.Concat(exAnim.Missing)) log?.Invoke($"character accessories: missing {m.Reference} (from {m.From}): {m.Reason}");
            foreach (var e in exMesh.Errors.Concat(exAnim.Errors)) log?.Invoke($"character accessories: error {e.Package}: {e.Error}");
            log?.Invoke($"character accessories: {exMesh.Exported.Count + exAnim.Exported.Count} packages exported (meshes with materials and textures, ABPs, animations)");
        }
        log?.Invoke($"character accessories: {ni} icons written or present, {nf} failed");
        return new Result(list.Count, ni, nf, path, notes);
    }

    static string PhysicsAsset(IFileProvider prov, string mesh, bool isStatic)
    {
        if (mesh == null || isStatic || !prov.TryGetGameFile(mesh + ".uasset", out _)) return null;
        try
        {
            var m = prov.LoadPackage(mesh + ".uasset").GetExports().OfType<USkeletalMesh>().FirstOrDefault();
            string p = m?.PhysicsAsset?.ResolvedObject?.GetPathName();
            return p == null ? null : Rules.Normalize(p, out _) ?? p;
        }
        catch (Exception) { return null; }
    }

    static bool AbpUsesKawaii(IFileProvider prov, IEnumerable<string> abps)
    {
        foreach (var a in abps)
            try { if (JsonConvert.SerializeObject(prov.LoadPackage(a + ".uasset").GetExports()).Contains("KawaiiPhysics", StringComparison.Ordinal)) return true; }
            catch (Exception) { }
        return false;
    }
}
