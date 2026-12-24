using System.Text;
using CUE4Parse.FileProvider;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>The motorcycle DIY catalog: Client/Content/Aki/WW_VehicleDIY.json with
/// the wraps (motorsticker), frames (motorframe), preset skins (motorskin), the three wrap parts (motorstickerpart) and the
/// quality frames (motorquality) of db_MotorDIY.db, plus every icon they name as PNG + texture JSON (one package at a time).
/// Field slots from the game's accessors (JavaScript Core/Define/Config/MotorSticker.js, MotorFrame.js, MotorSkin.js,
/// MotorStickerPart.js, MotorQuality.js). Names: the row's own text key (Title / Name) in lang_multi_text, English always,
/// plus the asset language when it is not English. A wrap's material: its DataAsset's ReplaceMaterial (the character
/// controller data that swaps the slot named in CustomParts). A frame's blueprint: its model id in db_model_config_preload;
/// its mesh: the blueprint's CharacterMesh0, its own or its parent's.</summary>
public static class VehicleDiy
{
    public const string FileName = "Client/Content/Aki/WW_VehicleDIY.json";
    const string Db = "db_MotorDIY.db";
    static readonly string[] PartNames = { null, "AL", "AR", "B" };

    public record Result(int Wraps, int Frames, int Skins, int Icons, int IconsFailed, string Path, List<string> Notes);

    static string S(string v) => string.IsNullOrEmpty(v) ? null : v;
    static string Pkg(string gamePath) => S(gamePath) is { } p ? Rules.Normalize(p, out _) : null;

    /// <param name="withWraps">also export every wrap material with its textures and decals (the picker's bike export; Import
    /// Vehicle needs them). Packages already on disk are skipped by the extractor.</param>
    public static Result Run(IFileProvider prov, string exportRoot, Action<string> log, string gameVersion = null, string language = "en",
                             CancellationToken cancel = default, bool withWraps = false)
    {
        var notes = new List<string>();
        using var imports = new ImportCache();   // packages several entries refer to are opened once
        var stickers = Weapons.Table(prov, Db, "motorsticker", "Id");
        var frames = Weapons.Table(prov, Db, "motorframe", "Id");
        var skins = Weapons.Table(prov, Db, "motorskin", "Id");
        var parts = Weapons.Table(prov, Db, "motorstickerpart", "Id");
        var qualities = Weapons.Table(prov, Db, "motorquality", "QualityId");
        var decorations = Weapons.Table(prov, Db, "motordecorations", "Id");
        var decoParts = Weapons.Table(prov, Db, "motordecorationspart", "Id");
        if (stickers.Count == 0) { log?.Invoke("vehicle DIY: no motorsticker rows (db_MotorDIY.db missing?)"); return new Result(0, 0, 0, 0, 0, null, notes); }

        // MotorSticker: 0 Id, 1 GroupId, 2 PartId, 3 FreeFlag, 4 QualityId, 5 SortIndex, 6 MaterialDA, 7 StickerPath, 8 StickerPBRPath,
        //   9 StickerIconPath, 10 Icon, 11 IconMiddle, 12 IconSmall, 13 Title, 14 SubTitle, 15 TypeDescription, 16 AttributesDescription
        // MotorFrame: 0 Id, 1 DefaultFlag, 2 Show, 3 GroupId, 4 QualityId, 5 SortIndex, 6 ModelId, 7 Wing, 8 ModelBuff, 9 ModelAnim,
        //   10 ModelIconPath, 11 IconBig, 12 Icon, 13 PresetIcon, 14 IconMiddle, 15 IconSmall, 16 Title, 17 SubTitle
        // MotorSkin: 0 Id, 1 DefaultFlag, 2 SortIndex, 3 Editable, 4 BindSticker, 5 BindFrame, 6 BindDecorations, 7 ModelId,
        //   8 StandAnim, 9 QualityId, 10 Name, 11 TypeDescription, 15 SkinIcon, 16 MainIcon, 17 Icon, 18 IconBig, 19 IconMiddle,
        //   20 IconSmall, 21 Mesh
        // MotorStickerPart: 0 Id, 1 Icon, 2 IconSelect; MotorQuality: 0 QualityId, 1 Path, 2 FramePath, 3 FrameShinePath
        var keys = new List<string>();
        foreach (var (_, r) in stickers) keys.AddRange(new[] { S(r.Str(13)), S(r.Str(14)) }.Where(k => k != null));
        foreach (var (_, r) in frames) keys.AddRange(new[] { S(r.Str(16)), S(r.Str(17)) }.Where(k => k != null));
        foreach (var (_, r) in skins) keys.AddRange(new[] { S(r.Str(10)), S(r.Str(11)) }.Where(k => k != null));
        foreach (var (_, r) in decorations) keys.AddRange(new[] { S(r.Str(11)), S(r.Str(12)) }.Where(k => k != null));
        keys = keys.Distinct(StringComparer.Ordinal).ToList();
        var en = Roles.Texts(prov, "en", keys);
        var loc = language != "en" ? Roles.Texts(prov, language, keys) : null;
        void Names(JObject o, string key)
        {
            o["name_key"] = key;
            o["name_en"] = key != null && en.TryGetValue(key, out var t) ? t : null;
            if (loc != null) o["name"] = key != null && loc.TryGetValue(key, out var l) ? l : null;
        }
        var icons = new List<string>();
        JObject Icons(params (string name, string path)[] list)
        {
            var o = new JObject();
            foreach (var (n, p) in list)
                if (Pkg(p) is { } pkg) { o[n] = pkg; icons.Add(pkg); }
            return o;
        }

        // wraps
        var wraps = new JArray();
        int noName = 0, noMi = 0;
        foreach (var (id, r) in stickers.OrderBy(x => x.key))
        {
            cancel.ThrowIfCancellationRequested();
            int part = r.Int(2);
            string da = Pkg(r.Str(6));
            var (mi, slot) = da != null ? WrapMaterial(prov, da) : (null, null);
            if (mi == null) noMi++;
            var o = new JObject { ["id"] = id, ["part"] = part, ["part_name"] = part is >= 1 and <= 3 ? PartNames[part] : null };
            Names(o, S(r.Str(13)));
            if (o["name_en"].Type == JTokenType.Null) noName++;
            o["quality"] = r.Int(4);
            o["quality_key"] = S(r.Str(14));
            o["group"] = r.Int(1);
            o["sort"] = r.Int(5);
            o["free"] = r.Int(3);
            o["icons"] = Icons(("large", r.Str(9)), ("icon", r.Str(10)), ("icon_160", r.Str(11)), ("icon_80", r.Str(12)));
            o["data_asset"] = da;
            o["wrap_material"] = mi;
            o["wrap_slot"] = slot;
            if (Pkg(r.Str(7)) is { } sp) o["sticker"] = sp;
            if (Pkg(r.Str(8)) is { } spbr) o["sticker_pbr"] = spbr;
            wraps.Add(o);
        }
        if (noName > 0) notes.Add($"{noName} wraps without an English name");
        if (noMi > 0) notes.Add($"{noMi} wraps without a ReplaceMaterial in their DataAsset");

        // frames (a row without a title, e.g. the mini-game frame 89400006, is left out)
        var pre = Roles.Preload(prov, frames.Select(f => f.row.Int(6)).Concat(skins.Select(s => s.row.Int(7))).ToHashSet());
        var meshOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string MeshOf(string bp)
        {
            if (bp == null) return null;
            if (meshOf.TryGetValue(bp, out var m)) return m;
            try { m = Roles.Body(prov, bp)?.Mesh; }
            catch (Exception x) { notes.Add($"{bp}: {x.GetType().Name}: {x.Message}"); m = null; }
            return meshOf[bp] = m;
        }
        var frameRows = new JArray();
        Dictionary<string, JObject> deco = null;
        var effectGroups = new List<string>();                                  // effect DataAssets and Niagara systems to export
        var attachAssets = new List<(string mesh, List<string> abps, List<string> anims)>();
        foreach (var (id, r) in frames.OrderBy(x => x.key))
        {
            if (S(r.Str(16)) == null) { notes.Add($"frame {id} left out: no title (model {r.Int(6)})"); continue; }
            int model = r.Int(6);
            string bp = Roles.BlueprintOf(pre.GetValueOrDefault(model));
            var o = new JObject { ["id"] = id };
            Names(o, S(r.Str(16)));
            o["quality"] = r.Int(4);
            o["quality_key"] = S(r.Str(17));
            o["sort"] = r.Int(5);
            o["model_id"] = model;
            o["blueprint"] = bp;
            o["mesh"] = MeshOf(bp);
            o["model_anim"] = Pkg(r.Str(9));
            o["icons"] = Icons(("frame", r.Str(10)), ("big", r.Str(11)), ("icon", r.Str(12)), ("preset", r.Str(13)), ("icon_160", r.Str(14)), ("icon_80", r.Str(15)));
            // the glider wing (MotorFrame.Wing, slot 7; MotorcycleOutlookComponent.js, default
            // 800001), the frame's buffs (ModelBuff, slot 8, float64 ids) with the cues and effect groups they play, the
            // blueprint's own Niagara components
            int wing = r.Int(7);
            o["wing"] = Wing(prov, wing == 0 ? 800001 : wing, deco ??= DecorationConfig(prov, notes), attachAssets);
            var buffs = r.DoubleIds(8);
            o["buffs"] = new JArray(buffs);
            o["effects"] = Effects(prov, buffs, effectGroups, notes);
            o["blueprint_niagara"] = BlueprintNiagara(prov, bp, effectGroups);
            frameRows.Add(o);
        }

        // preset skins
        var skinRows = new JArray();
        var frameById = frameRows.OfType<JObject>().ToDictionary(f => (long)f["id"]);
        foreach (var (id, r) in skins.OrderBy(x => x.key))
        {
            // a skin is a preset (MotorcycleDiyModel: equipping it selects FrameId = BindFrame, StickerIds = BindSticker,
            // DecorateIds = BindDecorations); its own ModelId (900000 on both rows) is not what the game shows: the model is the frame's
            int model = r.Int(7);
            var bound = frameById.GetValueOrDefault(r.Int(5));
            string bp = (string)bound?["blueprint"] ?? Roles.BlueprintOf(pre.GetValueOrDefault(model));
            var o = new JObject { ["id"] = id };
            Names(o, S(r.Str(10)));
            o["type_key"] = S(r.Str(11));
            o["frame"] = r.Int(5);
            o["wraps"] = new JArray(r.Ints(4));
            o["accessories"] = new JArray(r.Ints(6));
            o["quality"] = r.Int(9);
            o["model_id"] = (int?)bound?["model_id"] ?? model;
            o["skin_model_id_field"] = model;
            o["blueprint"] = bp;
            o["mesh"] = (string)bound?["mesh"] ?? Pkg(r.Str(21)) ?? MeshOf(bp);
            o["icons"] = Icons(("skin", r.Str(15)), ("main", r.Str(16)), ("icon", r.Str(17)), ("big", r.Str(18)), ("icon_160", r.Str(19)), ("icon_80", r.Str(20)));
            skinRows.Add(o);
        }

        // accessories (motordecorations): MotorDecorations.js slots 0 Id, 1 GroupId, 2 PartId (default 1), 3 FreeFlag, 4 QualityId,
        // 5 SortIndex, 6 ModelId, 7 DecorationsIconPath, 8 Icon, 9 IconMiddle, 10 IconSmall, 11 Title, 12 SubTitle, 18 Scale
        // (float[]), 19 SocketName. The game equips ModelId through CDT_DecorationConfig (BaseOutlookComponent.js,
        // DataTable 29, row = the model id): SkeletalMesh (or StaticMesh when UseStaticMesh), AnimBlueprint, AttachSocket[0]
        // on the bike mesh, AttachTrans[k] relative to it, k = SkinAttachTrans[skin id] when set, else 0.
        var decoConfig = DecorationConfig(prov, notes);
        var accRows = new JArray();
        var accAssets = new List<(string mesh, List<string> abps, List<string> anims)>();
        foreach (var (id, r) in decorations.OrderBy(x => x.key))
        {
            cancel.ThrowIfCancellationRequested();
            int model = r.Int(6);
            var o = new JObject { ["id"] = id, ["part"] = r.Int(2, 1) };
            Names(o, S(r.Str(11)));
            o["quality"] = r.Int(4);
            o["quality_key"] = S(r.Str(12));
            o["group"] = r.Int(1);
            o["sort"] = r.Int(5);
            o["free"] = r.Int(3);
            o["model_id"] = model;
            o["icons"] = Icons(("large", r.Str(7)), ("icon", r.Str(8)), ("icon_160", r.Str(9)), ("icon_80", r.Str(10)));
            o["db_socket_name"] = S(r.Str(19));
            o["db_scale"] = new JArray(r.Floats(18).Select(f => (double)f));
            if (decoConfig.TryGetValue(model.ToString(), out var dc))
            {
                bool useStatic = (bool?)Field(dc, "UseStaticMesh") ?? false;
                string mesh = Asset(Field(dc, useStatic ? "StaticMesh" : "SkeletalMesh"));
                string abp = Asset(Field(dc, "AnimBlueprint"));
                if (abp != null && abp.EndsWith("_C", StringComparison.Ordinal)) abp = abp.Substring(0, abp.Length - 2);
                var linked = new List<string>();
                var anims = abp != null ? AbpAnims(prov, abp, linked) : new List<string>();
                o["mesh"] = mesh;
                o["static_mesh"] = useStatic;
                o["anim_blueprint"] = abp;
                if (linked.Count > 0) o["linked_anim_blueprints"] = new JArray(linked);
                o["anims"] = new JArray(anims);
                o["idle_anim"] = anims.Count == 1 ? anims[0] : anims.FirstOrDefault(a => System.Text.RegularExpressions.Regex.IsMatch(Leaf(a), "Stand|Idle|Pose", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
                o["mesh_in_paks"] = mesh != null && prov.TryGetGameFile(mesh + ".uasset", out _);
                var sockets = (Field(dc, "AttachSocket") as JArray)?.Select(t => (string)t).ToList() ?? new List<string>();
                var trans = (Field(dc, "AttachTrans") as JArray)?.OfType<JObject>().ToList() ?? new List<JObject>();
                o["placement"] = new JObject
                {
                    ["socket"] = sockets.FirstOrDefault(),
                    ["transforms"] = new JArray(trans.Select(Transform)),
                    ["skin_transform_index"] = Field(dc, "SkinAttachTrans")?.DeepClone() ?? new JArray(),
                    ["frames"] = "all frames: transforms[0] (skin_transform_index is empty); any accessory goes on any frame",
                };
                o["hide_tags"] = Field(dc, "HideTags")?.DeepClone();
                o["config_row"] = model.ToString();
                accAssets.Add((mesh, new[] { abp }.Concat(linked).Where(x => x != null).ToList(), anims));
            }
            else notes.Add($"accessory {id}: model {model} has no CDT_DecorationConfig row");
            accRows.Add(o);
        }
        var accPartRows = new JArray(decoParts.OrderBy(x => x.key).Select(p => new JObject
        {
            ["id"] = p.key, ["icons"] = Icons(("icon", p.row.Str(1)), ("selected", p.row.Str(2))), ["hang_points"] = new JArray(p.row.Strs(5)),
        }));

        var partRows = new JArray(parts.OrderBy(x => x.key).Select(p => new JObject
        {
            ["id"] = p.key, ["name"] = p.key is >= 1 and <= 3 ? PartNames[p.key] : null,
            ["icons"] = Icons(("icon", p.row.Str(1)), ("selected", p.row.Str(2))),
        }));
        var qualityRows = new JArray(qualities.OrderBy(x => x.key).Select(q => new JObject
        {
            ["id"] = q.key, ["icons"] = Icons(("sprite", q.row.Str(1)), ("frame", q.row.Str(2)), ("frame_shine", q.row.Str(3))),
        }));

        var doc = new JObject
        {
            ["format"] = "wuwa.vehicle_diy", ["version"] = 3, ["game_version"] = gameVersion,
            ["generated"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
            ["source"] = "ConfigDB/db_MotorDIY.db (motorsticker, motorframe, motorskin, motorstickerpart, motorquality, motordecorations, motordecorationspart); names lang_multi_text; accessory assets and placement Data/Entity/CDT_DecorationConfig",
            ["note"] = "part 1 AL / 2 AR / 3 B (motorsticker PartId); icons are package paths, exported beside as <icon>.png + .json " +
                       "(SP_ quality entries are UI sprites: <sprite>.png is their rectangle cut out of the atlas texture, exported too); wrap_material = the DataAsset's " +
                       "ReplaceMaterial for the slot wrap_slot",
            ["parts"] = partRows, ["qualities"] = qualityRows, ["wraps"] = wraps, ["frames"] = frameRows, ["skins"] = skinRows,
            ["accessories"] = accRows, ["accessory_parts"] = accPartRows,
            ["accessories_note"] = "placement: attach the accessory mesh to the bike mesh's socket, then apply transforms[0] (UE units cm, " +
                                   "rotation quaternion x y z w, scale) relative to the socket, as BaseOutlookComponent.js does " +
                                   "(K2_AttachToComponent + SetRelativeTransform); db_socket_name / db_scale are the DIY table's own " +
                                   "fields, which the equip code does not read",
        };
        string path = Path.Combine(exportRoot, FileName.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllText(path, doc.ToString(Formatting.Indented) + "\n", new UTF8Encoding(false));
        foreach (var n in notes) log?.Invoke("vehicle DIY: " + n);
        log?.Invoke($"vehicle DIY: {wraps.Count} wraps, {frameRows.Count} frames, {skinRows.Count} skins, {accRows.Count} accessories -> {path}");

        var (iconsOk, iconsFailed) = WriteIcons(prov, exportRoot, icons, log, cancel, "vehicle DIY");
        // frame effects (effect groups -> Niagara systems with their transforms / tables) and the blueprints' Niagara systems,
        // one root at a time; layering for every system they bring
        if (effectGroups.Count > 0)
        {
            var exFx = new ChainExtractor(prov, new ChainOptions { OutDir = exportRoot, Log = log, Cancel = cancel });
            foreach (var g in effectGroups.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                cancel.ThrowIfCancellationRequested();
                if (prov.TryGetGameFile(g + ".uasset", out _)) exFx.Run(g, "<vehicle effect>");
                else notes.Add($"effect not in the paks: {g}");
            }
            ExportRecord.AddShared(exportRoot, "bikes", exFx.Exported);
            int nl = Layering.WriteAll(exFx.Exported, exportRoot, exFx.Errors);
            foreach (var e in exFx.Errors) log?.Invoke($"vehicle DIY: error {e.Package}: {e.Error}");
            log?.Invoke($"vehicle DIY: frame effects: {effectGroups.Distinct(StringComparer.OrdinalIgnoreCase).Count()} roots, {exFx.Exported.Count} packages exported, {nl} layering files");
        }
        accAssets.AddRange(attachAssets);
        // accessory meshes (with materials and textures) and their ABPs' animations, one root at a time
        if (accAssets.Count > 0)
        {
            var exMesh = new ChainExtractor(prov, new ChainOptions { OutDir = exportRoot, Log = log, Cancel = cancel });
            var exAnim = new ChainExtractor(prov, new ChainOptions { OutDir = exportRoot, MaxDepth = 0, Log = log, Cancel = cancel });
            foreach (var (mesh, abps, anims) in accAssets)
            {
                cancel.ThrowIfCancellationRequested();
                if (mesh != null) exMesh.Run(mesh, "<accessory>");
                foreach (var b in abps) exAnim.Run(b, "<accessory>");
                foreach (var a in anims) exAnim.Run(a, abps.FirstOrDefault() ?? "<accessory>");
            }
            ExportRecord.AddShared(exportRoot, "bikes", exMesh.Exported.Concat(exAnim.Exported));
            foreach (var m in exMesh.Missing.Concat(exAnim.Missing)) log?.Invoke($"vehicle DIY: missing {m.Reference} (from {m.From}): {m.Reason}");
            foreach (var e in exMesh.Errors.Concat(exAnim.Errors)) log?.Invoke($"vehicle DIY: error {e.Package}: {e.Error}");
            var lost = accAssets.SelectMany(a => a.anims).Distinct().Where(a => !File.Exists(Local(exportRoot, a + ".ueanim"))).ToList();
            log?.Invoke($"vehicle DIY: accessories: {exMesh.Exported.Count + exAnim.Exported.Count} packages exported"
                        + (lost.Count > 0 ? $"; animations without a .ueanim: {string.Join(", ", lost)}" : "; every accessory animation on disk"));
        }
        if (withWraps)
        {   // the wrap materials (with their textures) and the decal textures, one root at a time
            var exWrap = new ChainExtractor(prov, new ChainOptions { OutDir = exportRoot, Log = log, Cancel = cancel });
            var roots = wraps.OfType<JObject>().SelectMany(w => new[] { (string)w["wrap_material"], (string)w["sticker"], (string)w["sticker_pbr"] })
                             .Where(p => p != null).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var r in roots)
            {
                cancel.ThrowIfCancellationRequested();
                if (prov.TryGetGameFile(r + ".uasset", out _)) exWrap.Run(r, "<vehicle wrap>");
            }
            ExportRecord.AddShared(exportRoot, "bikes", exWrap.Exported);
            foreach (var e in exWrap.Errors) log?.Invoke($"vehicle DIY: error {e.Package}: {e.Error}");
            log?.Invoke($"vehicle DIY: wraps: {roots.Count} roots, {exWrap.Exported.Count} packages exported");
        }
        return new Result(wraps.Count, frameRows.Count, skinRows.Count, iconsOk, iconsFailed, path, notes);
    }

    static string Leaf(string p) => p.Substring(p.LastIndexOf('/') + 1);

    /// <summary>CDT_DecorationConfig rows (row name = decoration model id; the composite's Rows already merge its parents).</summary>
    /// <summary>The glider wing of a frame: its CDT_DecorationConfig row (mesh, ABP, socket, transform); shown only while the
    /// bike has a soaring tag (MotorcycleOutlookComponent.js: gameplay tags -1809415382 / 933315870 add it, a timer hides it after).</summary>
    static JObject Wing(IFileProvider prov, int id, Dictionary<string, JObject> deco, List<(string, List<string>, List<string>)> assets)
    {
        var o = new JObject { ["id"] = id };
        if (!deco.TryGetValue(id.ToString(), out var dc)) { o["error"] = "no CDT_DecorationConfig row"; return o; }
        bool useStatic = (bool?)Field(dc, "UseStaticMesh") ?? false;
        string mesh = Asset(Field(dc, useStatic ? "StaticMesh" : "SkeletalMesh"));
        string abp = Asset(Field(dc, "AnimBlueprint"));
        if (abp != null && abp.EndsWith("_C", StringComparison.Ordinal)) abp = abp.Substring(0, abp.Length - 2);
        var linked = new List<string>();
        var anims = abp != null ? AbpAnims(prov, abp, linked) : new List<string>();
        var sockets = (Field(dc, "AttachSocket") as JArray)?.Select(x => (string)x).ToList() ?? new List<string>();
        var trans = (Field(dc, "AttachTrans") as JArray)?.OfType<JObject>().ToList() ?? new List<JObject>();
        o["mesh"] = mesh; o["static_mesh"] = useStatic; o["anim_blueprint"] = abp;
        if (linked.Count > 0) o["linked_anim_blueprints"] = new JArray(linked);
        o["anims"] = new JArray(anims);
        o["socket"] = sockets.FirstOrDefault() is { } so && so != "None" ? so : null;
        o["transforms"] = new JArray(trans.Select(Transform));
        o["skin_transform_index"] = Field(dc, "SkinAttachTrans")?.DeepClone() ?? new JArray();
        o["shown"] = "only while soaring / gliding (MotorcycleOutlookComponent: the gameplay tags -1809415382 / 933315870 show it and sync its anim states; hidden again shortly after both are gone)";
        o["config_row"] = id.ToString();
        assets.Add((mesh, new[] { abp }.Concat(linked).Where(x => x != null).ToList(), anims));
        return o;
    }

    /// <summary>The cues a frame's buffs play (db_buff f27, float64 cue ids) and each cue's effect group, component, bone and
    /// transform (db_buffeffect gameplaycue; field meanings as Cues.Parse). A cue whose id equals a buff id is listed apart
    /// (same_id_cue): here those ids belong to other frames' cue ranges, so they are probably not played.</summary>
    static JArray Effects(IFileProvider prov, List<long> buffs, List<string> groups, List<string> notes)
    {
        var list = new JArray();
        var cueIds = new Dictionary<long, (long buff, bool sameId)>();
        Cues.WithConnection(prov, Cues.BuffDb, con =>
        {
            using var cmd = con.CreateCommand();
            cmd.CommandText = "SELECT BinData FROM buff WHERE Id = $id";
            var p = cmd.Parameters.Add("$id", Microsoft.Data.Sqlite.SqliteType.Real);
            foreach (var b in buffs)
            {
                p.Value = (double)b;
                if (cmd.ExecuteScalar() is not byte[] bin || bin.Length < 8) { notes.Add($"buff {b}: no db_buff row"); continue; }
                foreach (var c in Cues.Doubles(bin, (int)Cues.U32(bin, 0), 27)) cueIds.TryAdd(c, (b, false));
                cueIds.TryAdd(b, (b, true));
            }
        });
        Cues.WithConnection(prov, Cues.BuffEffectDb, con =>
        {
            using var cmd = con.CreateCommand();
            cmd.CommandText = "SELECT BinData FROM gameplaycue WHERE Id = $id";
            var p = cmd.Parameters.Add("$id", Microsoft.Data.Sqlite.SqliteType.Real);
            foreach (var (cid, (buff, same)) in cueIds)
            {
                p.Value = (double)cid;
                if (cmd.ExecuteScalar() is not byte[] bin) continue;
                var cue = Cues.Parse(cid, bin);
                if (cue == null) continue;
                string group = cue.Group != null ? Rules.Normalize(cue.Group, out _) : null;
                if (group != null && !same) groups.Add(group);
                list.Add(new JObject
                {
                    ["buff"] = buff, ["cue"] = cid, ["same_id_cue"] = same, ["group"] = group, ["component"] = cue.Component,
                    ["bone"] = cue.Bone is { } bn && bn != "None" ? bn : null,
                    ["location"] = new JArray(cue.Location ?? new double[3]), ["rotation_pyr"] = new JArray(cue.Rotation ?? new double[3]),
                    ["scale"] = new JArray(cue.Scale ?? new double[] { 1, 1, 1 }),
                });
            }
        });
        return list;
    }

    /// <summary>The blueprint's own Niagara components: system, parent / socket, relative transform, auto-activate, and the
    /// User.* values stored on the component (OverrideParameters.ParameterData, decoded by SortedParameterOffsets).</summary>
    static JArray BlueprintNiagara(IFileProvider prov, string bp, List<string> groups)
    {
        var list = new JArray();
        if (bp == null || !prov.TryGetGameFile(bp + ".uasset", out _)) return list;
        JArray exports;
        try { exports = JArray.Parse(JsonConvert.SerializeObject(prov.LoadPackage(bp + ".uasset").GetExports())); }
        catch (Exception) { return list; }
        foreach (var e in exports.OfType<JObject>().Where(x => (string)x["Type"] == "NiagaraComponent"))
        {
            var p = e["Properties"] as JObject ?? new JObject();
            string sys = p["Asset"]?["ObjectPath"] is JValue av ? Rules.Normalize((string)av, out _) : null;
            if (sys != null) groups.Add(sys);
            var values = new JObject();
            if (p["OverrideParameters"] is JObject op && op["ParameterData"] is JArray pd)
            {
                var data = pd.Select(x => (byte)(int)x).ToArray();
                foreach (var sp in op["SortedParameterOffsets"] as JArray ?? new JArray())
                {
                    string ty = (string)sp["TypeDef"]?["ClassStructOrEnum"]?["ObjectName"] ?? "";
                    int off = (int)sp["Offset"], n = ty.Contains("LinearColor") || ty.Contains("Vector4") || ty.Contains("Quat") ? 4 : ty.Contains("Vector2") ? 2 : ty.Contains("Vector'") ? 3 : 1;
                    if (ty.Contains("NiagaraInt") || ty.Contains("NiagaraBool")) { if (off + 4 <= data.Length) values[(string)sp["Name"]] = BitConverter.ToInt32(data, off); continue; }
                    if (off + 4 * n > data.Length) continue;
                    var f = Enumerable.Range(0, n).Select(k => (double)BitConverter.ToSingle(data, off + 4 * k)).ToList();
                    values[(string)sp["Name"]] = n == 1 ? new JValue(f[0]) : new JArray(f);
                }
            }
            string name = ((string)e["Name"] ?? "").Replace("_GEN_VARIABLE", "");
            list.Add(new JObject
            {
                ["component"] = name, ["system"] = sys,
                ["parent"] = p["AttachParent"]?["ObjectName"]?.ToString(), ["socket"] = (string)p["AttachSocketName"],
                ["location"] = Vec(p["RelativeLocation"], "X", "Y", "Z", 0), ["rotation_pyr"] = Vec(p["RelativeRotation"], "Pitch", "Yaw", "Roll", 0),
                ["scale"] = Vec(p["RelativeScale3D"], "X", "Y", "Z", 1), ["auto_activate"] = (bool?)p["bAutoActivate"] ?? true,
                ["user_values"] = values,
            });
        }
        return list;
    }

    static JArray Vec(JToken t, string a, string b, string c, double def) =>
        new JArray((double?)t?[a] ?? def, (double?)t?[b] ?? def, (double?)t?[c] ?? def);

    internal static Dictionary<string, JObject> DecorationConfig(IFileProvider prov, List<string> notes)
    {
        var rows = new Dictionary<string, JObject>();
        try
        {
            var exports = JArray.Parse(JsonConvert.SerializeObject(prov.LoadPackage("Client/Content/Aki/Data/Entity/CDT_DecorationConfig.uasset").GetExports()));
            if (exports.FirstOrDefault()?["Rows"] is JObject jr)
                foreach (var p in jr.Properties()) if (p.Value is JObject o) rows[p.Name] = o;
        }
        catch (Exception x) { notes.Add($"CDT_DecorationConfig: {x.GetType().Name}: {x.Message}"); }
        return rows;
    }

    /// <summary>A DataTable row field by its name before the generated suffix (AttachTrans_17_4279... -> AttachTrans).</summary>
    internal static JToken Field(JObject row, string name) =>
        row.Properties().FirstOrDefault(p => p.Name == name || p.Name.StartsWith(name + "_", StringComparison.Ordinal))?.Value;

    internal static string Asset(JToken v)
    {
        string s = v is JObject o ? (string)o["AssetPathName"] ?? (string)o["ObjectPath"] : v?.Type == JTokenType.String ? (string)v : null;
        return string.IsNullOrEmpty(s) || s == "None" ? null : Rules.Normalize(s, out _);
    }

    internal static JObject Transform(JObject t) => new JObject
    {
        ["location"] = new JArray((double?)t["Translation"]?["X"] ?? 0, (double?)t["Translation"]?["Y"] ?? 0, (double?)t["Translation"]?["Z"] ?? 0),
        ["rotation_quat_xyzw"] = new JArray((double?)t["Rotation"]?["X"] ?? 0, (double?)t["Rotation"]?["Y"] ?? 0, (double?)t["Rotation"]?["Z"] ?? 0, (double?)t["Rotation"]?["W"] ?? 1),
        ["scale"] = new JArray((double?)t["Scale3D"]?["X"] ?? 1, (double?)t["Scale3D"]?["Y"] ?? 1, (double?)t["Scale3D"]?["Z"] ?? 1),
    };

    static readonly System.Text.RegularExpressions.Regex AnimRef =
        new("\"ObjectName\":\"AnimSequence'[^']*'\",\"ObjectPath\":\"([^\"]+)\"");
    static readonly System.Text.RegularExpressions.Regex AbpRef =
        new("\"ObjectName\":\"AnimBlueprintGeneratedClass'[^']*'\",\"ObjectPath\":\"([^\"]+)\"");

    /// <summary>The AnimSequences an anim blueprint references (package paths, from its exports' object references), also through
    /// the anim blueprints it links (linked anim graphs / layers, e.g. ABP_Acc_HYtuanzi_xinyuehu_PC -> ABP_Acc_HYtuanzi_xinyuehu);
    /// linked = those other blueprints.</summary>
    internal static List<string> AbpAnims(IFileProvider prov, string abp, List<string> linked = null)
    {
        var anims = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var todo = new Queue<string>(new[] { abp });
        while (todo.Count > 0 && seen.Count < 8)
        {
            string a = todo.Dequeue();
            if (!seen.Add(a)) continue;
            try
            {
                var text = JsonConvert.SerializeObject(prov.LoadPackage(a + ".uasset").GetExports());
                anims.AddRange(AnimRef.Matches(text).Select(m => Rules.Normalize(m.Groups[1].Value, out _)).Where(x => x != null));
                foreach (var m in AbpRef.Matches(text).Cast<System.Text.RegularExpressions.Match>())
                    if (Rules.Normalize(m.Groups[1].Value, out _) is { } other && !seen.Contains(other))
                    {
                        todo.Enqueue(other);
                        linked?.Add(other);
                    }
            }
            catch (Exception) { }
        }
        if (linked != null) { var d = linked.Distinct(StringComparer.OrdinalIgnoreCase).ToList(); linked.Clear(); linked.AddRange(d); }
        return anims.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
    static string Local(string root, string rel) => Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>Exports icons beside their package paths: textures one package at a time, sprites (SP_) cut out of their atlas.</summary>
    internal static (int ok, int failed) WriteIcons(IFileProvider prov, string exportRoot, List<string> icons, Action<string> log, CancellationToken cancel, string what)
    {
        // icons: textures one package at a time; the quality sprites (SP_) are cut out of their TexturePacker atlas
        var textures = icons.Where(i => !Leaf(i).StartsWith("SP_", StringComparison.OrdinalIgnoreCase)).ToList();
        var sprites = icons.Except(textures).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var (n1, f1) = Catalog.WriteIcons(prov, exportRoot, textures, log, cancel);
        int n2 = 0, f2 = 0;
        if (sprites.Count > 0)
        {
            var ex = new ChainExtractor(prov, new ChainOptions { OutDir = exportRoot, MaxDepth = 0, Log = log, Cancel = cancel });
            foreach (var sp in sprites)
            {
                cancel.ThrowIfCancellationRequested();
                ex.Run(sp, "<icon>");   // the sprite's JSON
                var why = SpritePng(prov, exportRoot, sp, log, cancel);
                if (why == null) n2++; else { f2++; log?.Invoke($"{what}: {Leaf(sp)}: {why}"); }
            }
        }
        log?.Invoke($"{what}: {n1 + n2} icons written or present, {f1 + f2} failed");
        return (n1 + n2, f1 + f2);
    }

    /// <summary>&lt;sprite&gt;.png beside the sprite's JSON: its rectangle cut out of the TexturePacker atlas texture (exported
    /// too, as any icon). LGUI sprite data: Importer -> LGUITexturePackerImporterData (Sprites[i], SpriteInfoMap[i]: width,
    /// height, uv0 = left / bottom, uv3 = right / top in texture UV with v down; SpriteAtlasTextureMap[i] -> SoftAtlasTextures).
    /// Null on success, else why not.</summary>
    static string SpritePng(IFileProvider prov, string exportRoot, string sprite, Action<string> log, CancellationToken cancel)
    {
        string target = Local(exportRoot, sprite + ".png");
        if (File.Exists(target)) return null;
        var spx = JArray.Parse(JsonConvert.SerializeObject(prov.LoadPackage(sprite + ".uasset").GetExports()));
        string importer = spx.SelectTokens("..Importer.ObjectPath").Select(t => (string)t).FirstOrDefault();
        if (importer == null) return "no Importer";
        string imp = Rules.Normalize(importer, out _);
        var ix = JArray.Parse(JsonConvert.SerializeObject(prov.LoadPackage(imp + ".uasset").GetExports()));
        var p = ix.OfType<JObject>().Select(o => o["Properties"] as JObject).FirstOrDefault(o => o?["Sprites"] is JArray);
        if (p == null) return "importer has no Sprites";
        var names = ((JArray)p["Sprites"]).Select(t => Rules.Normalize((string)t, out _)).ToList();
        int i = names.FindIndex(n => string.Equals(n, sprite, StringComparison.OrdinalIgnoreCase));
        if (i < 0) return "not in its importer";
        var info = (p["SpriteInfoMap"] as JArray)?.OfType<JObject>().FirstOrDefault(e => (string)e["Key"] == i.ToString())?["Value"];
        int atlasIndex = (int?)(p["SpriteAtlasTextureMap"] as JArray)?.OfType<JObject>().FirstOrDefault(e => (string)e["Key"] == i.ToString())?["Value"] ?? 0;
        string atlas = (p["SoftAtlasTextures"] as JArray)?.ElementAtOrDefault(atlasIndex)?["AssetPathName"] is JValue av ? Rules.Normalize((string)av, out _) : null;
        if (info == null || atlas == null) return "no sprite rectangle / atlas texture";
        Catalog.WriteIcons(prov, exportRoot, new[] { atlas }, log, cancel);
        string apng = Local(exportRoot, atlas + ".png");
        if (!File.Exists(apng)) return "atlas texture not exported: " + atlas;
        var (W, H, rgba) = Png.ReadRgba8(apng);
        int w = (int)info["width"], h = (int)info["height"];
        int x0 = (int)Math.Round((double)info["uv0X"] * W), y0 = (int)Math.Round((double)info["uv3Y"] * H);
        if (w <= 0 || h <= 0 || x0 < 0 || y0 < 0 || x0 + w > W || y0 + h > H) return $"rectangle {x0},{y0} {w}x{h} outside the {W}x{H} atlas";
        var cut = new byte[w * h * 4];
        for (int y = 0; y < h; y++) Buffer.BlockCopy(rgba, ((y0 + y) * W + x0) * 4, cut, y * w * 4, w * 4);
        Png.WriteRgba8(target, w, h, cut);
        return null;
    }

    /// <summary>(material instance, slot) a wrap DataAsset swaps in: the first ReplaceMaterial in its exports and the first
    /// CustomParts name (the slot); nulls when the asset has none.</summary>
    static (string mi, string slot) WrapMaterial(IFileProvider prov, string da)
    {
        try
        {
            var exports = JArray.Parse(JsonConvert.SerializeObject(prov.LoadPackage(da + ".uasset").GetExports()));
            string mi = exports.SelectTokens("..ReplaceMaterial.ObjectPath").Select(t => (string)t).FirstOrDefault(s => !string.IsNullOrEmpty(s));
            string slot = exports.SelectTokens("..CustomParts[0]").Select(t => (string)t).FirstOrDefault(s => !string.IsNullOrEmpty(s));
            return (mi != null ? Rules.Normalize(mi, out _) : null, slot);
        }
        catch (Exception) { return (null, null); }
    }
}
