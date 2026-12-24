using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Animation;
using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse.UE4.Assets.Exports.SkeletalMesh;
using CUE4Parse.UE4.Assets.Exports.StaticMesh;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse.UE4.Objects.Core.Math;
using CUE4Parse.UE4.Objects.UObject;
using CUE4Parse.UE4.VirtualFileSystem;
using CUE4Parse_Conversion.Dto;
using CUE4Parse_Conversion.Options;
using CUE4Parse_Conversion.Textures;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>Flat thumbnails for the addon's asset library: one 256 x 256 PNG per catalog entry,
/// base colour only (unlit, the texture's sRGB bytes as they are), drawn by a CPU rasterizer (no GPU, so the CLI and FModel
/// share it; FModel's browsing previews use RenderMeshFlat). Files at Client/Content/Aki/UI/Thumbnails/&lt;key&gt;.png (key = the
/// entry's package path, lower case), an index WW_Thumbnails.json, and the catalog's thumbnail fields (Annotate).
/// Space: UE (cm, Z up); a mesh's forward is +Y (characters face +Y in mesh space; a blueprint is drawn in its CharacterMesh0's
/// space, so the same holds).</summary>
public static class Thumbnails
{
    public const string Folder = "Client/Content/Aki/UI/Thumbnails/";
    public const string IndexFile = Folder + "WW_Thumbnails.json";
    const string Aki = "client/content/aki/";
    public const int Size = 256, Supersample = 4, TextureSize = 512;
    /// <summary>Part of every picture's sig: raised when the drawing changes, so "only missing or changed" draws again.</summary>
    public const int RendererVersion = 16;   // 16: see-through effect layers left out of solid meshes, plain ice colour; 15: _Seq faces keep their own materials; 14: NPC looks drawn with their own materials and hair / body dye colours; 13: monster expression sheets baked over the body; 12: face expression sheets (UseFaceAniMap) show their first face; 11: character, monster, weapon and prop masters never cut out (no blending in the viewer); 7-10: opacity rules by master, dropped; 3: head shots; 4: figure test on the body mesh only; 5: no alpha cut-out on character materials, BaseCol, two-iris eyes, empty-slot swap; 6: two-colour eyes through UV2
    /// <summary>The head shot: straight on, frame width 0.55 x the head scale
    /// (Bip001Head's height above Bip001Pelvis), centred 0.08 x that above the head bone, pitch 3 degrees.</summary>
    const float HeadYaw = 0, HeadPitch = 3, HeadZoom = 0.55f, HeadLift = 0.08f;
    const float Margin = 0.06f;

    public static readonly (string Key, string Label)[] Groups =
    {
        ("characters", "Characters"), ("monsters", "Monsters"), ("npcs", "NPCs"), ("weapons", "Weapons"),
        ("character_props", "Character props"), ("other_props", "Other props"), ("misc", "Miscellaneous"),
    };

    /// <summary>One picture to make. Kind: "single" (Meshes[0]), "look" (NPC setup), "blueprint". Figure: drawn as a figure
    /// (upper body + full body) when the skeleton allows; Aliases: other keys that show the same picture (a Role blueprint).</summary>
    public record Job(string Group, string Key, string Label, string Kind, string Source, bool FigureType, bool HasIcon, string FirstMesh,
                      List<string> Aliases);

    public record Options(HashSet<string> Groups, bool OnlyChanged = true, bool WithGameIcons = false, int Limit = 0, string Only = null, bool OnlyExported = false);
    public record GroupResult(string Group, int Planned, int Rendered, int Unchanged, int IconSkipped, int Failed, double Seconds, long Bytes,
                              Dictionary<string, int> Reasons, string Example);
    public record Result(List<GroupResult> Groups, string Index, double Seconds, bool Cancelled);

    // ------------------------------------------------------------------ plan

    /// <summary>Packages of an entry's Model folder that are not its model (materials, textures, physics, skeleton, anim
    /// blueprints and animations, morph-target assets).</summary>
    static readonly Regex NotAModel = new(@"^MI_|_PhysicsAsset$|_Skeleton$|^T_|^ABP_|^AM_|_Anim$|MorphTargets$", RegexOptions.IgnoreCase);
    public static bool IsModel(string p) => p != null && !NotAModel.IsMatch(Leaf(p))
        && !p.Contains("/CommonAnim/", StringComparison.OrdinalIgnoreCase) && !p.Contains("/MorphTargetAsset/", StringComparison.OrdinalIgnoreCase);
    static string Leaf(string p) => p.Substring(p.LastIndexOf('/') + 1);
    /// <summary>The packages of a Model folder that look like models, the likeliest first: named after the folder, SK_ / SM_, one
    /// with its own skeleton or physics asset beside it, then the rest in their order.</summary>
    public static List<string> Models(IReadOnlyCollection<string> packages, string folderName)
    {
        if (packages == null) return new List<string>();
        var all = packages.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return packages.Where(IsModel).OrderBy(p =>
            Leaf(p).StartsWith("SK_", StringComparison.OrdinalIgnoreCase) || Leaf(p).StartsWith("SM_", StringComparison.OrdinalIgnoreCase) ? 0
            : Leaf(p).Equals(folderName, StringComparison.OrdinalIgnoreCase) ? 1
            : all.Contains(p + "_Skeleton") || all.Contains(p + "_PhysicsAsset") ? 2 : 3).ToList();
    }
    public static string KeyOf(string package) => package?.ToLowerInvariant();
    public static string FirstMesh(JToken meshes) => (meshes as JArray)?.Select(t => (string)t).FirstOrDefault(IsModel);

    /// <summary>The library kind of a catalog entry (the addon picker's split: importer/catalog.py weapons_and_props).</summary>
    public static string GroupOf(JObject e)
    {
        string kind = (string)e["kind"];
        switch (kind)
        {
            case "Role": return "characters";
            case "Monster": return "monsters";
            case "NPC": return "npcs";
            case "Weapon": case "Prop":
                var below = ((string)e["folder"] ?? "").Split('/').SkipWhile(s => !s.Equals("Character", StringComparison.OrdinalIgnoreCase)).Skip(1).ToArray();
                if (below.Length > 1 && below[0] == "Weapon" && below[1] != "Prop") return "weapons";
                var rest = below.Length > 0 && below[0] == "Weapon" ? below.Skip(2).ToArray() : below.Skip(1).ToArray();
                if (rest.Length == 0) return "other_props";
                if (rest[0] == "Hulu") return "weapons";
                return rest[0] is "Role" or "RoleProp" or "Shipin" ? "character_props" : "other_props";
            default: return "misc";
        }
    }

    /// <summary>The thumbnail key of a catalog entry: NpcLook its setup, Blueprint its blueprint, else its first mesh package;
    /// lower case.</summary>
    public static string EntryKey(JObject e) => KeyOf((string)e["type"] switch
    {
        "NpcLook" => (string)e["setup"],
        "Blueprint" => (string)e["blueprint"],
        _ => FirstMesh(e["meshes"]),
    });

    static string RoleModel(JObject e) =>
        (e["components"] as JArray)?.OfType<JObject>().FirstOrDefault(c => (string)c["component"] == "CharacterMesh0")?["mesh"]?.ToString()
        ?? FirstMesh(e["meshes"]);

    /// <summary>The roles list: one row per Role model package (the Role blueprints' CharacterMesh0 meshes, then the skins).</summary>
    public static JArray RoleRows(JArray entries)
    {
        var rows = new JArray(); var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var roleBps = entries.OfType<JObject>().Where(e => (string)e["type"] == "Blueprint" && (string)e["kind"] == "Role").ToList();
        foreach (var e in roleBps)
            if (RoleModel(e) is { } m && seen.Add(m))
                rows.Add(new JObject { ["model"] = m, ["character"] = e["display_name"] ?? e["name"], ["skin_name"] = null, ["icon"] = e["icon"], ["blueprint"] = e["blueprint"] });
        foreach (var e in entries.OfType<JObject>().Where(e => (string)e["type"] == "Skin"))
        {
            if (FirstMesh(e["meshes"]) is not { } m || !seen.Add(m)) continue;
            string parent = ((string)e["folder"] ?? "");
            parent = parent.Contains('/') ? parent.Substring(0, parent.LastIndexOf('/')) : parent;
            var owner = roleBps.FirstOrDefault(r => string.Equals((string)r["folder"], parent, StringComparison.OrdinalIgnoreCase));
            rows.Add(new JObject { ["model"] = m, ["character"] = owner?["display_name"] ?? owner?["name"], ["skin_name"] = e["display_name"] ?? e["name"], ["icon"] = e["icon"], ["blueprint"] = null });
        }
        foreach (var r in rows.OfType<JObject>()) r["thumbnail_key"] = KeyOf((string)r["model"]);
        return rows;
    }

    /// <summary>The library kind of a model by its folder (the same split as GroupOf; Vision, ControlMonster, Vehicle, Item and the rest:
    /// misc).</summary>
    static string GroupOfPath(string package)
    {
        var below = package.Split('/').SkipWhile(x => !x.Equals("Character", StringComparison.OrdinalIgnoreCase)).Skip(1).ToArray();
        string kind = below.Length > 0 ? below[0] : "";
        if (kind.Equals("Weapon", StringComparison.OrdinalIgnoreCase) || kind.Equals("Prop", StringComparison.OrdinalIgnoreCase))
            return GroupOf(new JObject { ["kind"] = kind.Equals("Weapon", StringComparison.OrdinalIgnoreCase) ? "Weapon" : "Prop", ["folder"] = package });
        return kind.ToLowerInvariant() switch { "role" => "characters", "monster" => "monsters", "npc" => "npcs", _ => "misc" };
    }

    /// <summary>Every job of the catalog (all groups; Run filters), then every model exported below Character/ that no catalog job
    /// draws (NPC parts, cube models, one-file NPCs and props the addon's Find Model lists by their first file): its own picture,
    /// keyed by its package path (exportRoot null = catalog only). onlyExported leaves out the entries whose model is not in the
    /// export: the ones the addon's library does not show.</summary>
    public static List<Job> Plan(JObject catalog, string exportRoot = null, bool onlyExported = false)
    {
        var onDisk = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);   // looks share most of their parts
        bool There(string package)
        {
            if (package == null) return false;
            if (!onDisk.TryGetValue(package, out bool there))
                onDisk[package] = there = File.Exists(Path.Combine(exportRoot, package.Replace('/', Path.DirectorySeparatorChar) + ".uemodel"));
            return there;
        }
        // a look is made of several models and needs them all
        bool Exported(JObject e) => (string)e["type"] == "NpcLook"
            ? e["meshes"] is JArray { Count: > 0 } parts && parts.All(m => There((string)m))
            : There(FirstMesh(e["meshes"]));
        onlyExported &= exportRoot != null;
        var entries = catalog["entries"] as JArray ?? new JArray();
        var jobs = new List<Job>(); var seen = new HashSet<string>();
        var roleAliases = new Dictionary<string, List<string>>();
        foreach (var e in entries.OfType<JObject>().Where(e => (string)e["type"] == "Blueprint" && (string)e["kind"] == "Role"))
            if (RoleModel(e) is { } m && EntryKey(e) is { } bk)
                (roleAliases.TryGetValue(KeyOf(m), out var l) ? l : roleAliases[KeyOf(m)] = new List<string>()).Add(bk);
        foreach (var r in RoleRows(entries).OfType<JObject>())
        {
            string key = (string)r["thumbnail_key"];
            if (key == null || onlyExported && !There((string)r["model"]) || !seen.Add(key)) continue;
            jobs.Add(new Job("characters", key, (string)r["skin_name"] ?? (string)r["character"] ?? Leaf(key), "single", (string)r["model"], true,
                             r["icon"]?.Type == JTokenType.String, key, roleAliases.GetValueOrDefault(key) ?? new List<string>()));
        }
        foreach (var e in entries.OfType<JObject>())
        {
            string type = (string)e["type"];
            if (type == "Skin" || type == "Blueprint" && (string)e["kind"] == "Role") continue;   // the roles list covers them
            string key = EntryKey(e);
            if (key == null || onlyExported && !Exported(e) || !seen.Add(key)) continue;
            string kind = type switch { "NpcLook" => "look", "Blueprint" => "blueprint", _ => "single" };
            string source = type switch { "NpcLook" => (string)e["setup"], "Blueprint" => (string)e["blueprint"], _ => FirstMesh(e["meshes"]) };
            bool figure = type == "NpcLook";   // Blueprints decide from their skeleton and box
            string first = KeyOf(type == "NpcLook" ? (string)(e["meshes"] as JArray)?.FirstOrDefault() : FirstMesh(e["meshes"]));
            jobs.Add(new Job(GroupOf(e), key, (string)e["display_name"] ?? (string)e["label"] ?? Leaf(key), kind, source, figure,
                             e["icon"]?.Type == JTokenType.String, first, new List<string>()));
        }
        if (exportRoot != null)
        {
            string chr = Path.Combine(exportRoot, "Client", "Content", "Aki", "Character");
            var covered = new HashSet<string>(jobs.Select(j => j.Key).Concat(jobs.Select(j => j.FirstMesh)).Concat(jobs.SelectMany(j => j.Aliases)).Where(k => k != null));
            if (Directory.Exists(chr))
                foreach (var f in Directory.EnumerateFiles(chr, "*.uemodel", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    string pkg = Path.GetRelativePath(exportRoot, f).Replace(Path.DirectorySeparatorChar, '/');
                    pkg = pkg.Substring(0, pkg.Length - ".uemodel".Length);
                    string key = KeyOf(pkg);
                    if (covered.Contains(key) || !seen.Add(key)) continue;
                    bool figure = pkg.Contains("/Character/Role/", StringComparison.OrdinalIgnoreCase);   // Role models: drawn as figures
                    jobs.Add(new Job(GroupOfPath(pkg), key, Leaf(pkg), "single", pkg, figure, false, key, new List<string>()));
                }
        }
        return jobs;
    }

    public static JObject ReadCatalog(string exportRoot)
    {
        string p = Path.Combine(exportRoot, Catalog.CatalogFile.Replace('/', Path.DirectorySeparatorChar));
        return File.Exists(p) ? JObject.Parse(File.ReadAllText(p, Encoding.UTF8)) : null;
    }

    // ------------------------------------------------------------------ files, index, catalog

    static string Rel(string key) => key.StartsWith(Aki) ? key.Substring(Aki.Length) : key;
    public static string FileRelS(string key, string suffix) => Aki + "ui/thumbnails/" + Rel(key) + suffix + ".png";
    static string DiskS(string exportRoot, string key, string suffix) =>
        Path.Combine(exportRoot, (Folder + Rel(key) + suffix + ".png").Replace('/', Path.DirectorySeparatorChar));
    public static string FileRel(string key, bool full) => (Aki + "ui/thumbnails/" + Rel(key) + (full ? "_full" : "") + ".png");
    static string Disk(string exportRoot, string key, bool full) =>
        Path.Combine(exportRoot, (Folder + Rel(key) + (full ? "_full" : "") + ".png").Replace('/', Path.DirectorySeparatorChar));

    public static JObject ReadIndex(string exportRoot)
    {
        string p = Path.Combine(exportRoot, IndexFile.Replace('/', Path.DirectorySeparatorChar));
        try { if (File.Exists(p)) return JObject.Parse(File.ReadAllText(p, Encoding.UTF8)); } catch (JsonException) { }
        return new JObject { ["format"] = "wuwa.thumbnails", ["version"] = 1, ["groups_done"] = new JArray(), ["entries"] = new JObject() };
    }

    internal static void WriteIndex(string exportRoot, JObject index)
    {
        string p = Path.Combine(exportRoot, IndexFile.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(p));
        index["generated"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        index["note"] = "entries: {thumbnail_key: {group, file, full, mtime, mesh, sig}}; file / full = paths below the export root " +
                        "(lower case); full = the full-body picture of a figure, else null; mesh = the entry's first mesh package; a " +
                        "Role blueprint's key is an alias of its model's picture; sig = what the picture was drawn from (packages and " +
                        "their archives), a run with 'only missing or changed' skips an entry whose sig and file are unchanged";
        File.WriteAllText(p, index.ToString(Formatting.Indented) + "\n", new UTF8Encoding(false));
    }

    /// <summary>Catalog version 2: on each entry thumbnail_key, thumbnail, thumbnail_full (package paths without extension, or
    /// null), icon_source (game / generated / none); a top-level roles list. Called by Catalog.Write and after each run.</summary>
    public static void Annotate(JObject catalog, string exportRoot)
    {
        var index = ReadIndex(exportRoot)["entries"] as JObject ?? new JObject();
        (string thumb, string full, string upper) Pic(string key)
        {
            if (key == null || index[key] is not JObject ie) return (null, null, null);
            string f = (string)ie["file"], g = (string)ie["full"], u = (string)ie["upper"];
            bool has(string rel) => rel != null && File.Exists(Path.Combine(exportRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
            string cut(string rel) => has(rel) ? rel.Substring(0, rel.Length - 4) : null;
            return (cut(f), cut(g), cut(u));
        }
        var entries = catalog["entries"] as JArray ?? new JArray();
        foreach (var e in entries.OfType<JObject>())
        {
            string key = EntryKey(e);
            var (t, f, u) = Pic(key);
            if (t == null && (string)e["type"] == "Skin") (t, f, u) = Pic(KeyOf(FirstMesh(e["meshes"])));
            e["thumbnail_key"] = key; e["thumbnail"] = t; e["thumbnail_full"] = f; e["thumbnail_upper"] = u;
            e["icon_source"] = e["icon"]?.Type == JTokenType.String ? "game" : t != null ? "generated" : "none";
        }
        var roles = RoleRows(entries);
        foreach (var r in roles.OfType<JObject>())
        {
            var (t, f, u) = Pic((string)r["thumbnail_key"]);
            r["thumbnail"] = t; r["thumbnail_full"] = f; r["thumbnail_upper"] = u;
        }
        catalog["version"] = 2;
        catalog["roles"] = roles;
        if (catalog["notes"] is JArray notes && !notes.Any(n => ((string)n).StartsWith("thumbnails:")))
            notes.Add("thumbnails: thumbnail_key = the entry's library key (NpcLook setup, Blueprint blueprint, else its first mesh; lower case); " +
                      "thumbnail / thumbnail_full = its flat picture(s) below UI/Thumbnails (FModel: WuWa -> Export Thumbnails), null when not made; " +
                      "icon_source game / generated / none; roles = one row per Role model package (skins included)");
    }

    static void RewriteCatalog(string exportRoot)
    {
        var cat = ReadCatalog(exportRoot);
        if (cat == null) return;
        Annotate(cat, exportRoot);
        string p = Path.Combine(exportRoot, Catalog.CatalogFile.Replace('/', Path.DirectorySeparatorChar));
        File.WriteAllText(p, cat.ToString(Formatting.Indented) + "\n", new UTF8Encoding(false));
    }

    // ------------------------------------------------------------------ run

    /// <summary>Counts per group for the dialog: (all jobs, jobs with a game icon).</summary>
    public static Dictionary<string, (int all, int withIcon)> Counts(List<Job> jobs) =>
        Groups.ToDictionary(g => g.Key, g => (jobs.Count(j => j.Group == g.Key), jobs.Count(j => j.Group == g.Key && j.HasIcon)));

    /// <summary>Renders the chosen groups one model at a time; the index is written after each group (and on cancel), the catalog
    /// annotated at the end. progress(done, total, label).</summary>
    public static Result Run(IFileProvider prov, string exportRoot, Options opt, Action<string> log, Action<int, int, string> progress = null,
                             CancellationToken cancel = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var catalog = ReadCatalog(exportRoot);
        if (catalog == null)
        {
            log?.Invoke("thumbnails: no WW_Catalog.json in the export, writing it first (Export Model Names' catalog step)");
            Catalog.Write(prov, exportRoot, "en", null, log, cancel);
            catalog = ReadCatalog(exportRoot) ?? throw new InvalidOperationException("WW_Catalog.json could not be written");
        }
        using var imports = new ImportCache();   // packages several entries refer to are opened once
        var all = Plan(catalog, exportRoot, opt.OnlyExported);
        var todo = all.Where(j => opt.Groups.Contains(j.Group) && (opt.Only == null || j.Key.Contains(opt.Only.ToLowerInvariant()))).ToList();
        int total = todo.Count(j => opt.WithGameIcons || !j.HasIcon);
        if (opt.Limit > 0) total = Math.Min(total, opt.Limit * opt.Groups.Count);
        var index = ReadIndex(exportRoot);
        var entries = (JObject)index["entries"];
        var results = new List<GroupResult>();
        int done = 0; bool cancelled = false;
        foreach (var (gk, glabel) in Groups.Where(g => opt.Groups.Contains(g.Key)))
        {
            var gsw = System.Diagnostics.Stopwatch.StartNew();
            var jobs = todo.Where(j => j.Group == gk).ToList();
            int rendered = 0, unchanged = 0, iconSkip = 0, failed = 0, n = 0; long bytes = 0; string example = null;
            var reasons = new Dictionary<string, int>();
            foreach (var j in jobs)
            {
                if (cancel.IsCancellationRequested) { cancelled = true; break; }
                if (j.HasIcon && !opt.WithGameIcons) { iconSkip++; continue; }
                if (opt.Limit > 0 && n >= opt.Limit) break;
                n++;
                progress?.Invoke(done, total, j.Label);
                try
                {
                    using var scene = Scene.Build(prov, j);
                    if (scene.Error != null) { failed++; reasons[scene.Error] = reasons.GetValueOrDefault(scene.Error) + 1; done++; continue; }
                    string file = Disk(exportRoot, j.Key, false), fullFile = Disk(exportRoot, j.Key, true), upperFile = DiskS(exportRoot, j.Key, "_upper");
                    bool figure = scene.IsFigure(j.FigureType), head = figure && scene.HeadPos != null && scene.HeadScale() != null;   // upright models only: a four-legged head sits as low as its pelvis
                    if (Environment.GetEnvironmentVariable("WUWA_THUMB_DEBUG") != null) log?.Invoke($"thumbnails: debug {j.Key}: {scene.Describe()}, head shot {head}");
                    bool extra = figure || head;   // a full picture beside the main one
                    bool whole = head && scene.HeadGrown() == 0;   // its head cannot be told from its body: the whole model in every picture
                    string sig = scene.Signature + (head && scene.HeadGrown() != 1 ? "+wider" : "");   // drawn again only where the frame is another one now
                    if (opt.OnlyChanged && entries[j.Key] is JObject old && (string)old["sig"] == sig && File.Exists(file)
                        && (!extra || File.Exists(fullFile)) && (!(figure && head) || File.Exists(upperFile)))
                    { unchanged++; done++; continue; }
                    scene.LoadTextures();
                    Directory.CreateDirectory(Path.GetDirectoryName(file));
                    float yaw = figure || scene.Turned ? 30 : 90, pitch = figure || scene.Turned ? 5 : 15;
                    // main picture: a head shot where the model has Bip001Head (straight on, HeadZoom x the head scale), else the
                    // figure's upper body or the whole object
                    var px = head ? scene.HeadShot(Size, Supersample) : null;
                    px ??= scene.Render(Size, Supersample, 90 - yaw, pitch, figure && !whole ? scene.PelvisZ : null);
                    if (px == null) { failed++; reasons["nothing drawn"] = reasons.GetValueOrDefault("nothing drawn") + 1; done++; continue; }
                    Png.WriteRgba8(file, Size, Size, px);
                    bytes += new FileInfo(file).Length;
                    string fullRel = null, upperRel = null;
                    if (extra)
                    {
                        var pf = scene.Render(Size, Supersample, 90 - yaw, pitch, null);
                        if (pf != null) { Png.WriteRgba8(fullFile, Size, Size, pf); bytes += new FileInfo(fullFile).Length; fullRel = FileRel(j.Key, true); }
                    }
                    else if (File.Exists(fullFile)) File.Delete(fullFile);
                    if (figure && head)
                    {
                        var pu = scene.Render(Size, Supersample, 90 - yaw, pitch, whole ? null : scene.PelvisZ);
                        if (pu != null) { Png.WriteRgba8(upperFile, Size, Size, pu); bytes += new FileInfo(upperFile).Length; upperRel = FileRelS(j.Key, "_upper"); }
                    }
                    else if (File.Exists(upperFile)) File.Delete(upperFile);
                    var row = new JObject
                    {
                        ["group"] = gk, ["file"] = FileRel(j.Key, false), ["full"] = fullRel, ["upper"] = upperRel, ["head"] = head,
                        ["mtime"] = File.GetLastWriteTimeUtc(file).ToString("yyyy-MM-ddTHH:mm:ssZ"), ["mesh"] = j.FirstMesh, ["sig"] = sig,
                    };
                    entries[j.Key] = row;
                    foreach (var a in j.Aliases) entries[a] = new JObject(row) { ["alias_of"] = j.Key };
                    rendered++;
                    example ??= FileRel(j.Key, false);
                    if (scene.Notes.Count > 0) foreach (var nt in scene.Notes) reasons[nt] = reasons.GetValueOrDefault(nt) + 1;
                }
                catch (OperationCanceledException) { cancelled = true; break; }
                catch (MeshMissing) { failed++; reasons["mesh not in the paks"] = reasons.GetValueOrDefault("mesh not in the paks") + 1; }
                catch (Exception x)
                {
                    if (Environment.GetEnvironmentVariable("WUWA_DEBUG") != null) log?.Invoke($"thumbnails: {j.Key}: {x}");
                    failed++;
                    string r = x.GetType().Name + ": " + x.Message.Split('\n')[0];
                    if (r.Length > 120) r = r.Substring(0, 120);
                    reasons[r] = reasons.GetValueOrDefault(r) + 1;
                }
                done++;
            }
            var gr = new GroupResult(gk, jobs.Count, rendered, unchanged, iconSkip, failed, gsw.Elapsed.TotalSeconds, bytes, reasons, example);
            results.Add(gr);
            if (!cancelled && opt.Limit == 0 && opt.Only == null && !opt.OnlyExported && index["groups_done"] is JArray gd && !gd.Any(t => (string)t == gk)) gd.Add(gk);
            WriteIndex(exportRoot, index);
            log?.Invoke($"thumbnails: {glabel}: {rendered} rendered, {unchanged} unchanged, {iconSkip} with a game icon skipped, {failed} failed, " +
                        $"{gsw.Elapsed.TotalSeconds:F0} s, {bytes / 1024} KB" + (reasons.Count > 0 ? " (" + string.Join("; ", reasons.Select(r => $"{r.Key} x{r.Value}")) + ")" : ""));
            if (cancelled) break;
        }
        RewriteCatalog(exportRoot);
        progress?.Invoke(done, total, cancelled ? "cancelled" : "done");
        return new Result(results, Path.Combine(exportRoot, IndexFile.Replace('/', Path.DirectorySeparatorChar)), sw.Elapsed.TotalSeconds, cancelled);
    }

    /// <summary>Testing: head shots of one model at several zooms / lifts / angles into outDir (head_&lt;yaw&gt;_z&lt;zoom&gt;_l&lt;lift&gt;.png).</summary>
    public static List<string> HeadVariants(IFileProvider prov, string mesh, string outDir, float[] zooms, float[] lifts, float[] yaws, float pitch)
    {
        var files = new List<string>();
        using var scene = Scene.Build(prov, new Job("test", KeyOf(mesh), Leaf(mesh), "single", mesh, true, false, KeyOf(mesh), new List<string>()));
        if (scene.Error != null) throw new InvalidOperationException(scene.Error);
        scene.LoadTextures();
        Directory.CreateDirectory(outDir);
        Console.WriteLine($"head {scene.HeadPos}, pelvis z {scene.PelvisZ}, head scale {scene.HeadScale()}; {scene.Describe()}");
        foreach (var y in yaws) foreach (var z in zooms) foreach (var l in lifts)
        {
            var px = scene.RenderHead(Size, Supersample, 90 - y, pitch, z, l);
            if (px == null) continue;
            string f = Path.Combine(outDir, $"head_y{y:0}_z{z:0.00}_l{l:0.00}.png");
            Png.WriteRgba8(f, Size, Size, px); files.Add(f);
        }
        return files;
    }

    // ------------------------------------------------------------------ browsing previews (FModel MeshThumbnail)

    /// <summary>A browsing picture drawn like Export Thumbnails' main picture: a head shot where the model has Bip001Head and stands
    /// upright, else the figure's upper body or the whole object. kind: "single" (a mesh), "look" (an NPC setup) or "blueprint".
    /// RGBA8 rows top-down (straight alpha), or null.</summary>
    public static byte[] RenderPortrait(IFileProvider prov, string kind, string source, bool figureType, int size = Size, int supersample = Supersample)
    {
        if (source == null) return null;
        using var scene = Scene.Build(prov, new Job("browse", KeyOf(source), Leaf(source), kind, source, figureType, false, KeyOf(source), new List<string>()));
        if (scene.Error != null) return null;
        scene.LoadTextures();
        bool figure = scene.IsFigure(figureType), head = figure && scene.HeadPos != null && scene.HeadScale() != null;
        float yaw = figure || scene.Turned ? 30 : 90, pitch = figure || scene.Turned ? 5 : 15;
        bool whole = head && scene.HeadGrown() == 0;
        var px = head ? scene.HeadShot(size, supersample) : null;
        return px ?? scene.Render(size, supersample, 90 - yaw, pitch, figure && !whole ? scene.PelvisZ : null);
    }

    /// <summary>One mesh, flat look, for FModel's asset-grid previews: RGBA8 rows top-down (straight alpha), or null. azimuth =
    /// the camera's direction around Z from +X (degrees), pitch = degrees above the horizon.</summary>
    public static byte[] RenderMeshFlat(UObject mesh, int size, int supersample, float azimuthDeg, float pitchDeg, int textureSize = 256,
                                        EMeshQuality quality = EMeshQuality.Highest)
        => RenderMeshFlat(mesh, size, supersample, azimuthDeg, pitchDeg, out _, textureSize, quality);

    /// <summary>As above; picks = one line per material: which texture, tint and array slices gave its colour.</summary>
    public static byte[] RenderMeshFlat(UObject mesh, int size, int supersample, float azimuthDeg, float pitchDeg, out List<string> picks,
                                        int textureSize = 256, EMeshQuality quality = EMeshQuality.Highest)
    {
        using var scene = new Scene { Quality = quality };
        picks = scene.Picks;
        if (!scene.AddMesh(mesh, FTransform.Identity, "preview")) return null;
        scene.LoadTextures(textureSize);
        return scene.Render(size, supersample, azimuthDeg, pitchDeg, null);
    }

    /// <summary>One material part of a mesh for an interactive viewer: triangles in viewer space (Y up, right-handed:
    /// game X, Z, Y), their UVs, and the colour the flat pictures use, baked into one texture (BGRA, alpha = clip
    /// mask for masked materials, else opaque); Bgra null = one flat colour (Flat, ARGB).</summary>
    public sealed record ViewPart(float[] Positions, float[] Uvs, int TexW, int TexH, byte[] Bgra, uint Flat);

    /// <summary>A mesh ready for an interactive viewer: its parts, its bounds, and the head bone (viewer space) if it has one.</summary>
    public sealed record ViewMesh(List<ViewPart> Parts, float[] Min, float[] Max, float[] Head, int Triangles);

    /// <summary>The mesh's triangles and flat colours for an interactive viewer (same colour rules as the pictures).</summary>
    public static ViewMesh BuildViewMesh(UObject mesh, int textureSize = 1024, EMeshQuality quality = EMeshQuality.Highest)
    {
        using var scene = new Scene { Quality = quality };
        if (!scene.AddMesh(mesh, FTransform.Identity, "preview")) return null;
        scene.LoadTextures(textureSize);
        return scene.BuildView();
    }

    /// <summary>A whole NPC look (its setup DataAsset: every part with the look's own materials and dye) for an interactive viewer.</summary>
    public static ViewMesh BuildViewLook(IFileProvider prov, string setup, int textureSize = 1024)
    {
        if (setup == null) return null;
        using var scene = Scene.Build(prov, new Job("view", KeyOf(setup), Leaf(setup), "look", setup, true, false, KeyOf(setup), new List<string>()));
        if (scene.Error != null) return null;
        scene.LoadTextures(textureSize);
        return scene.BuildView();
    }

    /// <summary>A blueprint's model put together for an interactive viewer: its main mesh with the head, hair and other parts the
    /// blueprint hangs on it. main = the mesh to show in place of the blueprint's own (the model kept whole), parts = the pieces
    /// that one already holds. Null when nothing hangs on it, so that the main mesh alone is the model.</summary>
    public static ViewMesh BuildViewBlueprint(IFileProvider prov, string bp, string main, ICollection<string> parts, int textureSize = 1024)
    {
        using var scene = Scene.Of(prov);
        try { if (scene.AddBlueprint(prov, bp, main, parts, true) < 2) return null; }
        catch (MeshMissing) { return null; }
        scene.LoadTextures(textureSize);
        return scene.BuildView();
    }

    /// <summary>What to leave out when an entry's blueprint is put together for the viewer, or null when its main mesh is the
    /// whole model: only NPCs and monsters are built from several meshes. whole = the model kept whole, pieces = its parts.
    /// A playable character's model is complete, so of what an NPC version of it wears only the things on the head count (a
    /// crown, a mask), not its weapons, effects or a second outfit.</summary>
    public static HashSet<string> ViewSkips(RoleEntry e, string whole, IEnumerable<string> pieces)
    {
        if (e.Type != EntryType.Blueprint || e.Blueprint == null || e.Group is not (Roles.Npcs or Roles.Monsters)) return null;
        static bool OfRole(string mesh) => mesh != null && mesh.Contains("/Character/Role/", StringComparison.OrdinalIgnoreCase);
        var skip = new HashSet<string>(pieces, StringComparer.OrdinalIgnoreCase);
        if (OfRole(whole ?? e.Meshes.FirstOrDefault()))
            foreach (var c in e.Components ?? new List<MeshPart>())
                if (c.Mesh != null && !(c.Socket == "Bip001Head" || whole == null && OfRole(c.Mesh))) skip.Add(c.Mesh);
        return skip;
    }

    /// <summary>The mech, whole (its blueprint) or one of its part meshes, with the materials the game puts on, for an interactive
    /// viewer; null when the package is not the mech's or has nothing to show.</summary>
    public static ViewMesh BuildViewMech(IFileProvider prov, string source, int textureSize = 1024)
    {
        bool whole = MechDiy.Whole(prov, source) != null;
        if (!whole && MechDiy.MaterialsOf(prov, source) == null) return null;
        using var scene = Scene.Build(prov, new Job("view", KeyOf(source), Leaf(source), whole ? "blueprint" : "single", source, false, false, KeyOf(source), new List<string>()));
        if (scene.Error != null) return null;
        scene.LoadTextures(textureSize);
        return scene.BuildView();
    }

    // ------------------------------------------------------------------ the scene and the rasterizer

    sealed class MeshMissing : Exception { public MeshMissing() : base("mesh not in the paks") { } }

    sealed class Tex
    {
        public int W, H; public uint[] Px;   // RGBA, R in the low byte
        public UTexture Source; public bool Masked;
        public bool TwoEyes;                  // eyes of two colours: the eye texture is read through UV2
        public int FaceCells;                 // a face expression sheet (UseFaceAniMap) of n x n faces: only the first face is drawn; 0 = none
        public int FaceUv;                    // the UV set the game reads that sheet with
        public UTexture Overlay;              // a monster's expression sheet, laid over the body colour by its own alpha
        public int OverlayCells, OverlayUv;   // its faces per row and column, and the UV set it is read with
        public List<float> OverlayTris;       // per triangle 3 x (body u, body v, sheet u, sheet v), sheet UV already in the first face
        public uint[][] Layers;               // a texture array: every slice at W x H (Px = slice 0)
        public UTexture2DArray ArraySource;
        public UTexture DyeMask; public FLinearColor[] Dyes;   // painted zones: the mask's four channels each multiply the colour by one dye
        public bool HasTint; public float TintR = 1, TintG = 1, TintB = 1;   // linear multiplier on the colour
        public bool TintOnly;                 // no colour texture: the tint is the colour
        public bool Luma;                     // a grey mask in the colour slot (foliage): its red channel is the brightness
        public Tex Copy() => (Tex)MemberwiseClone();
    }

    sealed class Scene : IDisposable
    {
        // triangles in world space: 3 vertices each (x, y, z, u, v), texture slot per triangle
        readonly List<float> pos = new(); readonly List<float> uv = new(); readonly List<int> triTex = new(); readonly List<int> triSlice = new();
        public readonly List<string> Picks = new();
        readonly List<Tex> textures = new();
        readonly Dictionary<string, int> texSlot = new(StringComparer.OrdinalIgnoreCase);
        readonly SortedSet<string> sigParts = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> Notes = new();
        public string Error;
        public float? PelvisZ;
        public bool Turned;        // the mech and its body parts: whole, from the front like a figure, with no head shot
        public FVector? HeadPos;   // Bip001Head of the body, reference pose, in the drawing's space
        public EMeshQuality Quality = EMeshQuality.Highest;   // LOD 0 for the files; FModel's low preview profile takes the lowest
        bool hasHead;
        int headFrom = -1, headTo = -1;   // vertex range (pos indices) of the first mesh with Bip001Head: the body
        IFileProvider prov;
        // while one mesh of an NPC look is added: the look's materials for its slots (main, then extras) and its dye colour
        IReadOnlyList<string> lookMats; float[] lookTint;

        public void Dispose() { pos.Clear(); uv.Clear(); triTex.Clear(); triSlice.Clear(); textures.Clear(); }

        public string Signature
        {
            get
            {
                var parts = sigParts.Select(p => p + "|" + Archive(p)).Prepend("renderer " + RendererVersion);
                return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(string.Join("\n", parts)))).Substring(0, 16);
            }
        }

        string Archive(string pkg)
        {
            if (prov == null) return "";
            if (prov.Files.TryGetValue(pkg + ".uasset", out var gf) || prov.Files.TryGetValue(pkg + ".umap", out gf))
                return (gf is VfsEntry ve ? ve.Vfs.Name : "") + ":" + gf.Size;
            return "?";
        }

        /// <summary>Testing: what IsFigure(false) decides from.</summary>
        public string Describe()
        {
            if (pos.Count == 0) return "no vertices";
            var (mn, mx) = headFrom >= 0 ? Box(headFrom, headTo) : Box();
            return $"body box from {(headFrom >= 0 ? "the head mesh" : "all meshes")}; Bip001Head {(hasHead ? "yes" : "no")}, box x {mx[0] - mn[0]:F0} y {mx[1] - mn[1]:F0} z {mx[2] - mn[2]:F0}, figure by shape {IsFigure(false)}";
        }

        public bool IsFigure(bool figureType)
        {
            if (figureType) return true;
            if (!hasHead || pos.Count == 0) return false;
            // the body's own shape (the mesh with Bip001Head): a wide prop a blueprint attaches (a cart, a table, a big
            // weapon) must not turn an upright character into an object (Margherita, BP_NH_FemaleMS_001: body 55 cm deep, with its props 173)
            var (mn, mx) = headFrom >= 0 ? Box(headFrom, headTo) : Box();
            return mx[2] - mn[2] > Math.Max(mx[0] - mn[0], mx[1] - mn[1]);
        }

        (float[] mn, float[] mx) Box() => Box(0, pos.Count);

        (float[] mn, float[] mx) Box(int from, int to)
        {
            var mn = new[] { float.MaxValue, float.MaxValue, float.MaxValue }; var mx = new[] { float.MinValue, float.MinValue, float.MinValue };
            for (int i = from; i < to; i += 3)
                for (int k = 0; k < 3; k++) { mn[k] = Math.Min(mn[k], pos[i + k]); mx[k] = Math.Max(mx[k], pos[i + k]); }
            return (mn, mx);
        }

        static Dictionary<string, List<string>> byLeaf;
        static IFileProvider byLeafFor;

        /// <summary>The one package of the game named like pkg (its last part), when pkg itself is not in the paks; null when none
        /// or several.</summary>
        static string Moved(IFileProvider prov, string pkg)
        {
            lock (typeof(Scene))
            {
                if (byLeaf == null || !ReferenceEquals(byLeafFor, prov))
                {
                    byLeaf = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                    foreach (var k in prov.Files.Keys)
                        if (k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase) && k.StartsWith("Client/Content/Aki/Character/", StringComparison.OrdinalIgnoreCase))
                        {
                            string p = k.Substring(0, k.Length - 7);
                            (byLeaf.TryGetValue(Leaf(p), out var l) ? l : byLeaf[Leaf(p)] = new List<string>()).Add(p);
                        }
                    byLeafFor = prov;
                }
                return byLeaf.TryGetValue(Leaf(pkg), out var found) && found.Count == 1 ? found[0] : null;
            }
        }

        /// <summary>The dye colour an NPC look gives one of its parts (linear RGB), as the game sets it on the part's materials:
        /// hair Skel_Hair_Color, upper body Skel_BodyUp_Color, lower body Skel_BodyDown_Color; null when the look turns dye off or
        /// leaves the colour white.</summary>
        static float[] LookTint(NpcLooks.Look look, string role)
        {
            var p = look.Properties;
            if (p?["bDyeColor"] is Newtonsoft.Json.Linq.JValue on && on.Type == Newtonsoft.Json.Linq.JTokenType.Boolean && !(bool)on) return null;
            string prop = role switch { "hair" => "Skel_Hair_Color", "body_up" => "Skel_BodyUp_Color", "body_down" => "Skel_BodyDown_Color", _ => null };
            if (prop == null || p?[prop] is not Newtonsoft.Json.Linq.JObject c) return null;
            static float Lin(double b) { double x = Math.Clamp(b, 0, 255) / 255.0; return (float)(x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4)); }
            double r = (double?)c["R"] ?? 255, g = (double?)c["G"] ?? 255, b = (double?)c["B"] ?? 255;
            if (r >= 255 && g >= 255 && b >= 255) return null;
            return new[] { Lin(r), Lin(g), Lin(b) };
        }

        static UObject LoadMain(IFileProvider prov, string pkg)
        {
            if (!prov.TryGetGameFile(pkg + ".uasset", out _)) throw new MeshMissing();
            var exports = prov.LoadPackage(pkg + ".uasset").GetExports().ToList();
            string leaf = Leaf(pkg);
            return exports.FirstOrDefault(o => (o is USkeletalMesh || o is UStaticMesh) && o.Name.Equals(leaf, StringComparison.OrdinalIgnoreCase))
                   ?? exports.FirstOrDefault(o => o is USkeletalMesh || o is UStaticMesh);
        }

        public static Scene Of(IFileProvider prov) => new() { prov = prov };

        public static Scene Build(IFileProvider prov, Job j)
        {
            var s = new Scene { prov = prov };
            switch (j.Kind)
            {
                case "single":
                    if (j.Source == null) { s.Error = "no mesh"; break; }
                    string src = j.Source;
                    if (!prov.TryGetGameFile(src + ".uasset", out _) && Moved(prov, src) is { } moved)
                    {   // an exported model at a path the game no longer has (an older export): drawn from the package of that name
                        s.Notes.Add("drawn from the model's current path (the export's file is at an older one)");
                        src = moved;
                    }
                    var m = LoadMain(prov, src);
                    s.lookMats = MechDiy.MaterialsOf(prov, src);   // a mech part holds empty materials: the ones the game puts on
                    // its body parts share the whole skeleton (head and pelvis bones): framed by their own shape instead
                    bool mechPart = s.lookMats != null;
                    s.Turned = mechPart && m is USkeletalMesh ms && ComponentBones(ms).ContainsKey("Bip001Pelvis");
                    try { if (m == null || !s.AddMesh(m, FTransform.Identity, j.Source, !mechPart)) s.Error = "no mesh"; }
                    finally { s.lookMats = null; }
                    break;
                case "look":
                    var look = NpcLooks.Read(prov, j.Source);
                    var parts = look?.Meshes.Where(x => x.Role != "body_low" && x.Mesh != null).Select(x => (x.Role, x.Mesh)).ToList() ?? new();
                    if (parts.Count == 0) { s.Error = "no mesh"; break; }
                    int drawn = 0;
                    foreach (var (role, mesh) in parts.DistinctBy(p => p.Mesh, StringComparer.OrdinalIgnoreCase))
                    {
                        string use = mesh;
                        if (role == "face" && prov.TryGetGameFile(mesh + "_Seq.uasset", out _)) use = mesh + "_Seq";   // the full face, as the picker imports it
                        var lm = LoadMain(prov, use);
                        var part = look.Meshes.First(x => x.Mesh.Equals(mesh, StringComparison.OrdinalIgnoreCase));
                        // the full _Seq face: each material the look names moves to its _Seq twin (MI_X -> MI_X_Seq); one without a twin
                        // leaves that slot to the face's own material (the look's plain face material is an expression sheet)
                        s.lookMats = use == mesh ? part.Materials
                            : part.Materials.Select(m => m != null && prov.TryGetGameFile(m + "_Seq.uasset", out _) ? m + "_Seq" : null).ToList();
                        s.lookTint = LookTint(look, role);
                        try { if (lm != null && s.AddMesh(lm, FTransform.Identity, use, role == "body")) drawn++; }
                        finally { s.lookMats = null; s.lookTint = null; }
                    }
                    if (drawn == 0) s.Error = "no mesh";
                    break;
                case "blueprint":
                    if (!s.AddMech(prov, j.Source)) s.AddBlueprint(prov, j.Source);
                    if (s.pos.Count == 0) s.Error ??= "no mesh";
                    break;
            }
            return s;
        }

        /// <summary>The mech with its default parts and their materials; its body mesh is a stand-in and only gives the bones.</summary>
        bool AddMech(IFileProvider prov, string bp)
        {
            if (MechDiy.Whole(prov, bp) is not { } mech) return false;
            Turned = true;
            UObject body = null;
            try { body = LoadMain(prov, mech.Body); } catch (MeshMissing) { }
            foreach (var p in mech.Meshes)
            {
                UObject mesh;
                try { mesh = LoadMain(prov, p.Mesh); } catch (MeshMissing) { continue; }
                if (mesh == null) continue;
                lookMats = p.Materials;
                try { AddMesh(mesh, p.Bone != null && body != null && SocketTransform(body, p.Bone) is { } at ? at : FTransform.Identity, p.Mesh, false); }
                finally { lookMats = null; }
            }
            return pos.Count > 0;
        }

        /// <summary>The blueprint's visible meshes at their places. placedOnly leaves out what the game puts in its place only while
        /// playing (a weapon without a socket would lie at the feet). Returns how many meshes were added.</summary>
        public int AddBlueprint(IFileProvider prov, string bp, string main = null, ICollection<string> skip = null, bool placedOnly = false)
        {
            if (!prov.TryGetGameFile(bp + ".uasset", out _)) throw new MeshMissing();
            var exports = Roles.ComponentExports(prov.LoadPackage(bp + ".uasset"));
            var root = Blueprint.ReadCharacterMesh(exports) ?? Roles.Body(prov, bp);
            var list = new List<Attachment>();
            if (root != null) list.Add(root);
            list.AddRange(Blueprint.ReadAttachments(exports).Where(a => a.Component != "CharacterMesh0"));
            if (list.Count == 0) { Error = "no mesh components"; return 0; }
            if (root != null && main != null) list[0] = root = root with { Mesh = main };
            var byName = list.GroupBy(a => a.Component).ToDictionary(g => g.Key, g => g.First());
            var world = new Dictionary<string, FTransform>(); var meshes = new Dictionary<string, UObject>();
            UObject MeshOf(Attachment a)
            {
                if (a.Mesh == null) return null;
                if (!meshes.TryGetValue(a.Component, out var o)) meshes[a.Component] = o = LoadMain(prov, a.Mesh);
                return o;
            }
            FTransform World(Attachment a, int depth)
            {
                if (world.TryGetValue(a.Component, out var w)) return w;
                double[] L = a.Location ?? new double[3], R = a.Rotation ?? new double[3], Sc = a.Scale ?? new double[] { 1, 1, 1 };
                var local = new FTransform(new FRotator(R[0], R[1], R[2]).Quaternion(), new FVector((float)L[0], (float)L[1], (float)L[2]),
                                           new FVector((float)Sc[0], (float)Sc[1], (float)Sc[2]));
                var parentW = FTransform.Identity;
                if (a.Parent != null && byName.TryGetValue(a.Parent, out var p) && depth < 8)
                {
                    parentW = World(p, depth + 1);
                    if (a.Bone != null && MeshOf(p) is { } pm && SocketTransform(pm, a.Bone) is { } st) parentW = st * parentW;
                }
                return world[a.Component] = local * parentW;
            }
            // the blueprint in its CharacterMesh0's space (mesh forward +Y)
            var toMesh = root != null ? World(root, 0).Inverse() : FTransform.Identity;
            int added = 0;
            foreach (var a in list)
            {
                if (!a.Visible || a != root && skip != null && skip.Contains(a.Mesh)) continue;
                var mesh = MeshOf(a);
                if (mesh == null || placedOnly && a != root && !Placed(a, mesh)) continue;
                int from = pos.Count / 9;
                if (!AddMesh(mesh, World(a, 0) * toMesh, a.Mesh, a == root)) continue;
                if (placedOnly && a != root && root != null && from > 0 && Dwarfs(from)) { Cut(from); continue; }
                added++;
            }
            return added;

            // a part that would make the model small in the view: a boss's giant weapon, a ring of debris, a sheet of smoke
            bool Dwarfs(int from)
            {
                var (mn, mx) = Box(0, from * 9); var (pn, px) = Box(from * 9, pos.Count);
                float size = 0, part = 0, beyond = 0;
                for (int i = 0; i < 3; i++)
                {
                    size = Math.Max(size, mx[i] - mn[i]); part = Math.Max(part, px[i] - pn[i]);
                    beyond = Math.Max(beyond, Math.Max(mn[i] - pn[i], px[i] - mx[i]));
                }
                bool plain = Enumerable.Range(from, triTex.Count - from).All(t => triTex[t] is var s && (s < 0 || s >= textures.Count || textures[s] is { Source: null, ArraySource: null, Px: null }));
                return beyond > 0.5f * size || plain && part > 0.15f * size;
            }

            void Cut(int from)
            {
                pos.RemoveRange(from * 9, pos.Count - from * 9); uv.RemoveRange(from * 6, uv.Count - from * 6);
                triTex.RemoveRange(from, triTex.Count - from); triSlice.RemoveRange(from, triSlice.Count - from);
            }

            // it has a place of its own: a socket, an offset, or the bones of the mesh it follows
            bool Placed(Attachment a, UObject mesh)
            {
                if (a.Location is { } l && l.Any(x => Math.Abs(x) > 0.01) || mesh is not USkeletalMesh part) return true;
                if (a.Parent == null || !byName.TryGetValue(a.Parent, out var p) || MeshOf(p) is not { } pm) return false;
                if (a.Bone != null) return SocketTransform(pm, a.Bone) != null;
                if (pm is not USkeletalMesh body) return false;
                var own = ComponentBones(part); var theirs = ComponentBones(body);
                return own.Count > 1 && own.Keys.Count(theirs.ContainsKey) >= 0.6 * own.Count;
            }
        }

        /// <summary>Component space transform of a socket (mesh or skeleton socket, else a bone of that name) on a mesh.</summary>
        static FTransform? SocketTransform(UObject mesh, string name)
        {
            try
            {
                if (mesh is UStaticMesh sm && sm.Sockets != null)
                    foreach (var si in sm.Sockets)
                        if (si.TryLoad<UStaticMeshSocket>(out var s) && s.SocketName.Text.Equals(name, StringComparison.OrdinalIgnoreCase))
                            return new FTransform(s.RelativeRotation.Quaternion(), s.RelativeLocation, s.RelativeScale);
                if (mesh is not USkeletalMesh skm) return null;
                var bones = ComponentBones(skm);
                var socks = new List<FPackageIndex>(skm.Sockets ?? Array.Empty<FPackageIndex>());
                if (skm.Skeleton != null && skm.Skeleton.TryLoad<USkeleton>(out var skel)) socks.AddRange(skel.Sockets);
                foreach (var si in socks)
                    if (si.TryLoad<USkeletalMeshSocket>(out var s) && s.SocketName.Text.Equals(name, StringComparison.OrdinalIgnoreCase))
                    {
                        var local = new FTransform(s.RelativeRotation.Quaternion(), s.RelativeLocation, s.RelativeScale);
                        return bones.TryGetValue(s.BoneName.Text, out var b) ? local * b : local;
                    }
                return bones.TryGetValue(name, out var bone) ? bone : null;
            }
            catch (Exception) { return null; }
        }

        static Dictionary<string, FTransform> ComponentBones(USkeletalMesh m)
        {
            var rs = m.ReferenceSkeleton; var cs = new FTransform[rs.FinalRefBonePose.Length];
            var d = new Dictionary<string, FTransform>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < cs.Length; i++)
            {
                int p = rs.FinalRefBoneInfo[i].ParentIndex;
                cs[i] = p >= 0 && p < i ? rs.FinalRefBonePose[i] * cs[p] : rs.FinalRefBonePose[i];
                d.TryAdd(rs.FinalRefBoneInfo[i].Name.Text, cs[i]);
            }
            return d;
        }

        public bool AddMesh(UObject mesh, FTransform world, string pkg, bool body = true)
        {
            if (pkg != null) sigParts.Add(pkg);
            switch (mesh)
            {
                case UStaticMesh sm:
                {
                    var dto = new StaticMeshDto(sm, Quality);
                    try { return AddDto(dto, world); } finally { dto.Dispose(); }
                }
                case USkeletalMesh skm:
                {
                    if (body)
                    {
                        var bones = ComponentBones(skm);
                        if (bones.ContainsKey("Bip001Head")) hasHead = true;
                        if (PelvisZ == null && bones.TryGetValue("Bip001Pelvis", out var pelvis)) PelvisZ = world.TransformPosition(pelvis.Translation).Z;
                        if (HeadPos == null && bones.TryGetValue("Bip001Head", out var head)) HeadPos = world.TransformPosition(head.Translation);
                    }
                    var dto = new SkeletalMeshDto(skm, Quality, exportMorphTarget: false);
                    bool bodyWithHead = body && headFrom < 0 && ComponentBones(skm).ContainsKey("Bip001Head");
                    int from = pos.Count;
                    try { return AddDto(dto, world); }
                    finally { dto.Dispose(); if (bodyWithHead && pos.Count > from) { headFrom = from; headTo = pos.Count; } }
                }
            }
            return false;
        }

        bool AddDto<TVertex>(MeshDto<TVertex> dto, FTransform world) where TVertex : struct, IMeshVertex
        {
            if (dto.LODs.Count == 0) return false;
            var lod = dto.LODs[Quality == EMeshQuality.Highest ? 0 : dto.LODs.Count - 1];
            var v = lod.Vertices; var idx = lod.Indices;
            if (v.Length == 0 || idx.Length < 3) return false;
            var wp = new FVector[v.Length];
            for (int i = 0; i < v.Length; i++) wp[i] = world.TransformPosition(v[i].Position);
            // texture arrays pick their slice by vertex alpha (slice = alpha x 100)
            var vcol = lod.VertexColors is { Length: > 0 } vcs && vcs[0].Colors is { } cs && cs.Length == v.Length ? cs : null;
            // see-through effect layers (flowing glow, sheen) laid over a solid mesh: the viewer cannot blend, drawn solid they
            // cover the mesh in a plain colour, so they are left out while the mesh has a solid part of its own
            var overlay = lod.Sections.Select(s => IsOverlayMaterial(lookMats != null && s.MaterialIndex >= 0 && s.MaterialIndex < lookMats.Count && LoadMaterial(lookMats[s.MaterialIndex]) is { } lm
                ? lm : RealMaterial(dto.Materials, s.MaterialIndex).Material is { IsNull: false } mp && mp.TryLoad<UMaterialInterface>(out var um) ? um : null)).ToArray();
            bool anySolid = overlay.Any(o => !o);
            for (int si = 0; si < lod.Sections.Length; si++)
            {
                var sec = lod.Sections[si];
                if (anySolid && overlay[si]) continue;
                int slot = lookMats != null && sec.MaterialIndex >= 0 && sec.MaterialIndex < lookMats.Count && LoadMaterial(lookMats[sec.MaterialIndex]) is { } lmat
                    ? MaterialSlot(lmat) : MaterialSlot(RealMaterial(dto.Materials, sec.MaterialIndex));
                // eyes of two colours read the eye texture through the third UV set (UV2)
                var uv2 = slot >= 0 && slot < textures.Count && textures[slot].TwoEyes && lod.ExtraUvs is { Length: > 1 } ex && ex[1]?.Length == v.Length ? ex[1] : null;
                // a face expression sheet: its UV set, scaled into the first (top-left) face
                int cells = slot >= 0 && slot < textures.Count ? textures[slot].FaceCells : 0;
                if (cells > 0) { int s = textures[slot].FaceUv; uv2 = s > 0 && lod.ExtraUvs is { } fx && fx.Length >= s && fx[s - 1]?.Length == v.Length ? fx[s - 1] : null; }
                float cell = cells > 0 ? 1f / cells : 1f;
                var over = slot >= 0 && slot < textures.Count && textures[slot].OverlayTris is { } ot ? textures[slot] : null;
                CUE4Parse.UE4.Objects.Meshes.FMeshUVFloat[] overUv = null;
                if (over != null) { int s = over.OverlayUv; overUv = s == 0 ? null : lod.ExtraUvs is { } ox && ox.Length >= s && ox[s - 1]?.Length == v.Length ? ox[s - 1] : null; if (s != 0 && overUv == null) over = null; }
                float overCell = over != null ? 1f / over.OverlayCells : 1f;
                for (int t = 0; t < sec.NumFaces; t++)
                {
                    int o = sec.FirstIndex + t * 3;
                    if (o + 2 >= idx.Length) break;
                    for (int k = 0; k < 3; k++)
                    {
                        int vi = (int)idx[o + k];
                        if ((uint)vi >= (uint)v.Length) { vi = 0; }
                        pos.Add(wp[vi].X); pos.Add(wp[vi].Y); pos.Add(wp[vi].Z);
                        if (uv2 != null) { uv.Add(uv2[vi].U * cell); uv.Add(uv2[vi].V * cell); }
                        else { uv.Add(v[vi].Uv.U * cell); uv.Add(v[vi].Uv.V * cell); }
                        if (over != null)
                        {
                            var su = overUv != null ? overUv[vi] : v[vi].Uv;
                            over.OverlayTris.Add(v[vi].Uv.U); over.OverlayTris.Add(v[vi].Uv.V); over.OverlayTris.Add(su.U * overCell); over.OverlayTris.Add(su.V * overCell);
                        }
                    }
                    triTex.Add(slot);
                    triSlice.Add(vcol != null ? (int)MathF.Round(vcol[(int)Math.Min(idx[o], (uint)(v.Length - 1))].A / 255f * 100f) : 0);
                }
            }
            return true;
        }

        /// <summary>Some meshes point their sections at an empty placeholder material and keep the real one in another slot,
        /// which the game puts on at runtime (Kernel Puppet: slot 0 MI_Empty, slot 1 the textured body). The placeholder is
        /// swapped for the first other slot that is neither a placeholder nor an outline material.</summary>
        static MeshMaterialDto RealMaterial(MeshMaterialDto[] mats, int i)
        {
            var md = i >= 0 && i < mats.Length ? mats[i] : default;
            if (md.Material is not { IsNull: false } m || !m.Name.Equals("MI_Empty", StringComparison.OrdinalIgnoreCase)) return md;
            foreach (var o in mats)
                if (o.Material is { IsNull: false } om && !om.Name.Equals("MI_Empty", StringComparison.OrdinalIgnoreCase)
                    && !om.Name.EndsWith("_OL", StringComparison.OrdinalIgnoreCase) && !om.Name.StartsWith("OL_", StringComparison.OrdinalIgnoreCase))
                    return o;
            return md;
        }

        static readonly string[] BaseNames = { "MainTex", "BaseCol", "BaseColor", "Base Color", "BaseColorTex", "BaseColor_Tex", "D", "Diffuse", "Albedo" };
        static readonly Regex DiffuseName = new(CMaterialParams2.RegexDiffuse, RegexOptions.IgnoreCase);

        /// <summary>The texture slot of a material (its base colour, resolved through the instance chain to the master's
        /// defaults); -1 = none (grey).</summary>
        int MaterialSlot(MeshMaterialDto md)
        {
            try
            {
                if (md.Material == null || !md.Material.TryLoad<UMaterialInterface>(out var mat)) return -1;
                return MaterialSlot(mat);
            }
            catch (Exception) { return -1; }
        }

        UMaterialInterface LoadMaterial(string pkg)
        {
            try { return pkg == null ? null : prov.LoadPackageObject(pkg + "." + pkg.Substring(pkg.LastIndexOf('/') + 1)) as UMaterialInterface; }
            catch (Exception) { return null; }
        }

        /// <summary>A material's slot; while an NPC look's mesh is added with a dye colour, a dyed material (UseIDColor) gets its
        /// own copy of the slot with that colour multiplied in (the game tints the dye region; the whole part here).</summary>
        int MaterialSlot(UMaterialInterface mat)
        {
            int s = MaterialSlotPlain(mat);
            if (s < 0 || lookTint == null) return s;
            string key = mat.GetPathName() + $"|dye {lookTint[0]:0.####} {lookTint[1]:0.####} {lookTint[2]:0.####}";
            if (texSlot.TryGetValue(key, out var ts)) return ts;
            var prm = new CMaterialParams2();
            mat.GetParams(prm, EMaterialDepth.AllLayersNoRef);
            if (!prm.TryGetSwitch(out var dyed, "UseIDColor") || !dyed) return texSlot[key] = s;
            var t = textures[s].Copy();
            t.HasTint = true; t.TintR *= lookTint[0]; t.TintG *= lookTint[1]; t.TintB *= lookTint[2];
            sigParts.Add(key);
            Picks.Add($"{mat.Name}: look dye ({lookTint[0]:0.###},{lookTint[1]:0.###},{lookTint[2]:0.###})");
            textures.Add(t);
            return texSlot[key] = textures.Count - 1;
        }

        /// <summary>A translucent, additive or modulating material: an effect layer over the mesh, not its surface.</summary>
        static bool IsOverlayMaterial(UMaterialInterface mat)
        {
            if (mat == null) return false;
            try
            {
                var prm = new CMaterialParams2();
                mat.GetParams(prm, EMaterialDepth.AllLayersNoRef);
                return prm.BlendMode is EBlendMode.BLEND_Translucent or EBlendMode.BLEND_Additive or EBlendMode.BLEND_Modulate;
            }
            catch { return false; }
        }

        int MaterialSlotPlain(UMaterialInterface mat)
        {
            try
            {
                string mkey = mat.GetPathName();
                if (texSlot.TryGetValue(mkey, out var slot)) return slot;
                var prm = new CMaterialParams2();
                mat.GetParams(prm, EMaterialDepth.AllLayersNoRef);   // the instance chain's parameters, then the master's
                for (var m = mat; m != null;)
                {
                    sigParts.Add(m.Owner?.Name ?? m.GetPathName());
                    m = m is UMaterialInstance mi && mi.Parent != null && mi.Parent.TryLoad<UMaterialInterface>(out var par) ? par : null;
                }
                if (!mkey.StartsWith("Client/Content/Aki/Character/", StringComparison.OrdinalIgnoreCase) && SceneColour(mat, prm, mkey) is { } sceneTex)
                {
                    if (sceneTex.Masked && IsCharacterMaterial(mat)) sceneTex.Masked = false;   // a character master outside the character folders
                    textures.Add(sceneTex);
                    return texSlot[mkey] = textures.Count - 1;
                }
                UTexture tex = null;
                // a character or NPC face with an expression sheet: the sheet is the face colour (MainTex is often left unset);
                // a monster master lays its sheet over the body colour instead, so the body texture stays
                if (prm.TryGetSwitch(out var faceOn, "UseFaceAniMap") && faceOn && !IsMonsterMaster(mat)) prm.TryGetTexture2d(out tex, "FaceAniMap");
                if (tex == null && !prm.TryGetTexture2d(out tex, BaseNames) && !prm.TryGetTexture2d(out tex, CMaterialParams2.Diffuse[0]))
                {   // nothing named: the master's referenced textures (its defaults), by name
                    var all = new CMaterialParams2();
                    mat.GetParams(all, EMaterialDepth.AllLayers);
                    if (!all.TryGetTexture2d(out tex, BaseNames) && !all.TryGetTexture2d(out tex, CMaterialParams2.Diffuse[0]))
                        tex = prm.GetTexturesByRegex(DiffuseName).Concat(all.GetTexturesByRegex(DiffuseName))
                                 .FirstOrDefault(t => !Regex.IsMatch(t.Name, CMaterialParams2.RegexNormals, RegexOptions.IgnoreCase));
                }
                if (tex == null) { texSlot[mkey] = -1; return -1; }
                sigParts.Add(tex.Owner?.Name ?? tex.GetPathName());
                // character, monster, weapon and prop materials: drawn solid (no cut-out); their colour alpha holds other data
                // and the viewer cannot blend. Scene materials keep their masked cut-out.
                bool masked = prm.BlendMode == EBlendMode.BLEND_Masked && !mkey.StartsWith("Client/Content/Aki/Character/", StringComparison.OrdinalIgnoreCase);
                if (masked && IsCharacterMaterial(mat)) masked = false;
                bool twoEyes = prm.TryGetSwitch(out var diff, "UseDifferentColorEyes") && diff;
                var (faceCells, faceUv) = (0, 0);
                try { (faceCells, faceUv) = FaceSheet(mat, prm, tex); } catch { }
                var entry = new Tex { Source = tex, Masked = masked, TwoEyes = twoEyes, FaceCells = faceCells, FaceUv = faceUv };
                try
                {   // a monster master: the expression sheet is a layer over the body colour, baked in once the textures decode
                    if (faceCells == 0 && prm.TryGetSwitch(out var ov, "UseFaceAniMap") && ov && IsMonsterMaster(mat)
                        && prm.TryGetTexture2d(out var sheet, "FaceAniMap"))
                    {
                        var (c, u) = FaceSheet(mat, prm, sheet);
                        if (c > 0) { entry.Overlay = sheet; entry.OverlayCells = c; entry.OverlayUv = u; entry.OverlayTris = new List<float>(); sigParts.Add(sheet.Owner?.Name ?? sheet.GetPathName()); }
                    }
                }
                catch { }
                try
                {   // a mech: four paint zones, one per channel of its mask
                    if (prm.TryGetTexture2d(out var zones, "DyeIDMask") && !IsPlaceholder(zones))
                    {
                        var dyes = new FLinearColor[4]; bool any = false;
                        for (int i = 0; i < 4; i++) { dyes[i] = new FLinearColor(1, 1, 1, 1); if (prm.TryGetLinearColor(out var c, i + "_DyeColor")) { dyes[i] = c; any = true; } }
                        if (any) { entry.DyeMask = zones; entry.Dyes = dyes; sigParts.Add(zones.Owner?.Name ?? zones.GetPathName()); }
                    }
                }
                catch { }
                textures.Add(entry);
                return texSlot[mkey] = textures.Count - 1;
            }
            catch (Exception) { return -1; }
        }

        /// <summary>A face expression sheet: with UseFaceAniMap on and the drawn colour texture being the FaceAniMap sheet,
        /// (faces per row and column from AniSwitch_Face_Int, the UV set the material instance's streaming data gives that
        /// texture); (0, 0) otherwise. The first face (top left) is the resting one.</summary>
        static bool IsMonsterMaster(UMaterialInterface mat)
        {
            for (var m = mat; m != null;)
            {
                if ((m.Name ?? "").Contains("Monster", StringComparison.OrdinalIgnoreCase)) return true;
                m = m is UMaterialInstance mi && mi.Parent != null && mi.Parent.TryLoad<UMaterialInterface>(out var par) ? par : null;
            }
            return false;
        }

        static (int Cells, int Uv) FaceSheet(UMaterialInterface mat, CMaterialParams2 prm, UTexture colour)
        {
            if (!(prm.TryGetSwitch(out var on, "UseFaceAniMap") && on) || !prm.TryGetTexture2d(out var sheet, "FaceAniMap")
                || !string.Equals(sheet.Name, colour.Name, StringComparison.OrdinalIgnoreCase)) return (0, 0);
            int cells = prm.TryGetScalar(out var n, "AniSwitch_Face_Int") ? (int)MathF.Round(n) : 5;
            if (cells < 2) return (0, 0);
            int uvSet = -1;
            try
            {
                for (var m = mat; m != null && uvSet < 0;)
                {
                    foreach (var t in m.TextureStreamingData ?? Array.Empty<FMaterialTextureInfo>())
                    {
                        string name; try { name = t.TextureName.Text; } catch { continue; }
                        if (string.Equals(name, sheet.Name, StringComparison.OrdinalIgnoreCase)) { uvSet = t.UVChannelIndex; break; }
                    }
                    m = m is UMaterialInstance mi && mi.Parent != null && mi.Parent.TryLoad<UMaterialInterface>(out var par) ? par : null;
                }
            }
            catch { }
            return (Math.Min(cells, 16), Math.Clamp(uvSet < 0 ? 0 : uvSet, 0, 3));
        }

        // ---- colour rules for scene (non-character) materials
        // Colour slots by parameter name, best first; the game's own spelling mistakes included.
        static readonly string[] SceneColourNames = { "BaseDiffTex", "BaseDiffTexture", "Base Color Map", "BaseColorMap", "BaseColor", "Base Color",
            "BaseColorTex", "BaseColor_Tex", "BaseColorTexture", "DiffuseTex", "DiffuseTexture", "Diffuse", "MainTex", "Albedo", "Overall_Diff",
            "BaseTex", "BaseTexture", "Base Texture", "BaseMap", "MainTexture", "D" };
        static readonly Regex ColourParam = new(@"Diff|Albedo|Base_?\s?Colou?r|^Base_?\s?Tex(?:ture)?$", RegexOptions.IgnoreCase);
        // parameters that are never the base colour, whatever else their name says
        static readonly Regex NotColourParam = new(@"Mask|Normal|Nrm|Noise|Height|Rough|Metal|Spec|AO\b|Emiss|Detail|Blend|Flow|Ripple|Wet|Snow|Top|Mid|Bake|Fire|Burnt|Pattern|Crack|Dirt|Fresnel|Rim|Fog|Light|Cube|Ref|Grass|Moss|Edge|Wind", RegexOptions.IgnoreCase);
        // textures that hold packed non-colour data (normal / masks) or are the engine's placeholders
        static readonly Regex PackedTexture = new(@"(?:_N|_NB|_DNB|_NRM|_MA|_M|_MRA|_ORM|_RMA|_H|_AO|_Mask|_Noise)(?:_Array)?$|Normal|Noise", RegexOptions.IgnoreCase);
        static readonly Regex PlaceholderTexture = new(@"^(?:T_DefaultColor|DefaultTexture|WorldGrid|T_Default_|DefaultDiffuse|BlackDefault|WhiteDefault)", RegexOptions.IgnoreCase);
        static readonly Regex TintParam = new(@"^(?:Base_?Colou?r_?Bri?g?ht|Bas(?:e)?_?\s?Colou?r_?\s?Tint|Base_?Tint|ColorTint|Colou?r_?Tint|Tint|Tint_?Colou?r|Base\s?Colou?r|BaseColor|Main_?Colou?r)$", RegexOptions.IgnoreCase);

        // masters of characters, monsters, weapons and props (underscores removed): M_Char_*, M_CharV2_*, M_CharMonster*, M_Weapon*, M_Motor_Com ...
        static readonly Regex CharacterMaster = new(@"^(?:M|MI)Char|^MWeapon|^MMotor|^MGPUCharMonster|^MTitanMonster|^MMonsPlatform", RegexOptions.IgnoreCase);
        static readonly Regex FoliageMaster = new(@"Foliage|Bush|Leaf|Grass|Flower|Tree|Shrub|Veg|SpeedTree", RegexOptions.IgnoreCase);
        static readonly Regex IceMaster = new(@"Standar?d?Ice|(?:^|_)Ice(?:_|$)", RegexOptions.IgnoreCase);
        static readonly Regex MaskTexture = new(@"_M(?:_Array)?$", RegexOptions.IgnoreCase);
        bool noClip;   // set when the opacity clip would erase the whole mesh (alpha holds something else there)

        /// <summary>The material chain reaches a character, monster, weapon or prop master.</summary>
        static bool IsCharacterMaterial(UMaterialInterface mat)
        {
            for (var m = mat; m != null;)
            {
                if (CharacterMaster.IsMatch(m.Name.Replace("_", ""))) return true;
                m = m is UMaterialInstance mi && mi.Parent != null && mi.Parent.TryLoad<UMaterialInterface>(out var par) ? par : null;
            }
            return false;
        }

        static bool IsPlaceholder(UTexture t) => t == null || PlaceholderTexture.IsMatch(t.Name);


        /// <summary>The colour of a scene material: the colour slot by name (a texture array when the 2D slot is a placeholder),
        /// never a packed normal / mask map, times its base tint. Null: no rule matched, the older rules decide.</summary>
        Tex SceneColour(UMaterialInterface mat, CMaterialParams2 prm, string mkey)
        {
            var all = new CMaterialParams2();
            mat.GetParams(all, EMaterialDepth.AllLayers);
            UTexture Get(string name)
            {
                foreach (var src in new[] { prm, all })
                    if (src.Textures.TryGetValue(name, out var lo) && lo != null && lo.TryLoad<UTexture>(out var t)) return t;
                return null;
            }
            var names = prm.Textures.Keys.Concat(all.Textures.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var ordered = SceneColourNames.Where(n => names.Contains(n, StringComparer.OrdinalIgnoreCase))
                .Concat(names.Where(n => ColourParam.IsMatch(n) && !NotColourParam.IsMatch(n) && !n.StartsWith("PM_", StringComparison.OrdinalIgnoreCase)
                                         && !n.EndsWith("Array", StringComparison.OrdinalIgnoreCase)))
                .Distinct(StringComparer.OrdinalIgnoreCase);

            string pickName = null; UTexture tex = null; UTexture2DArray arr = null;
            foreach (var n in ordered)
            {
                var t = Get(n);
                if ((t == null || IsPlaceholder(t)) && Get(n + "VT") is { } vt && vt is not UTexture2DArray && !IsPlaceholder(vt) && !PackedTexture.IsMatch(vt.Name)) { pickName = n + "VT"; tex = vt; break; }
                if (Get(n + "Array") is UTexture2DArray a && !IsPlaceholder(a) && !PackedTexture.IsMatch(a.Name) && (t == null || IsPlaceholder(t))) { pickName = n + "Array"; arr = a; break; }
                if (t is UTexture2DArray ta) { if (!IsPlaceholder(ta) && !PackedTexture.IsMatch(ta.Name)) { pickName = n; arr = ta; break; } continue; }
                if (t == null || PackedTexture.IsMatch(t.Name)) continue;
                pickName = n; tex = t;
                if (!IsPlaceholder(t)) break;   // a placeholder is kept only until something better turns up
            }

            // foliage whose colour slot holds a grey mask (the colour comes from the master: a colour table or the world colour
            // map): the mask's brightness times a plain foliage green
            if ((tex == null || IsPlaceholder(tex)) && arr == null)
            {
                bool foliage = false;
                for (UMaterialInterface m = mat; m != null; m = m is UMaterialInstance mi2 && mi2.Parent != null && mi2.Parent.TryLoad<UMaterialInterface>(out var par2) ? par2 : null)
                    if (FoliageMaster.IsMatch(m.Name)) { foliage = true; break; }
                if (foliage)
                    foreach (var n in ordered)
                        if (Get(n) is { } mt and not UTexture2DArray && !IsPlaceholder(mt) && MaskTexture.IsMatch(mt.Name))
                        {
                            Picks.Add($"{mat.Name}: {n}={mt.Name} (grey mask) x plain foliage green");
                            sigParts.Add(mt.Owner?.Name ?? mt.GetPathName());
                            return new Tex { Source = mt, Luma = true, HasTint = true, TintR = 0.16f, TintG = 0.30f, TintB = 0.07f,
                                             Masked = prm.BlendMode == EBlendMode.BLEND_Masked };
                        }
            }

            // the base tint
            bool hasTint = false; FLinearColor tint = default; string tintName = null;
            foreach (var src in new[] { prm, all })
            {
                foreach (var kv in src.Colors)
                    if (TintParam.IsMatch(kv.Key)) { tint = kv.Value; tintName = kv.Key; hasTint = true; break; }
                if (hasTint) break;
            }
            bool white = hasTint && tint.R > 0.98f && tint.G > 0.98f && tint.B > 0.98f;
            // water draws its colour from depth and the sky: a plain water colour stands in for it
            bool water = false;
            for (UMaterialInterface m = mat; m != null; m = m is UMaterialInstance mi && mi.Parent != null && mi.Parent.TryLoad<UMaterialInterface>(out var par) ? par : null)
                if (m.Name.Contains("Water", StringComparison.OrdinalIgnoreCase) || m.Name.Contains("Ocean", StringComparison.OrdinalIgnoreCase)) { water = true; break; }
            if (water && (tex == null || IsPlaceholder(tex)) && arr == null)
            {
                Picks.Add($"{mat.Name}: water, plain water colour");
                return new Tex { TintOnly = true, HasTint = true, TintR = 0.05f, TintG = 0.18f, TintB = 0.25f };
            }
            bool ice = false;
            for (UMaterialInterface m = mat; m != null; m = m is UMaterialInstance mi && mi.Parent != null && mi.Parent.TryLoad<UMaterialInterface>(out var par) ? par : null)
                if (IceMaster.IsMatch(m.Name)) { ice = true; break; }
            if (ice && (tex == null || IsPlaceholder(tex)) && arr == null && (!hasTint || white))
            {   // the ice masters draw their colour from inner layers and reflections, not a colour texture
                Picks.Add($"{mat.Name}: ice, plain ice colour");
                return new Tex { TintOnly = true, HasTint = true, TintR = 0.42f, TintG = 0.55f, TintB = 0.68f };
            }
            if (tex == null && arr == null && !hasTint) return null;

            var o = new Tex { Masked = prm.BlendMode == EBlendMode.BLEND_Masked };
            if (arr != null) { o.ArraySource = arr; sigParts.Add(arr.Owner?.Name ?? arr.GetPathName()); }
            else if (tex != null && !IsPlaceholder(tex)) { o.Source = tex; sigParts.Add(tex.Owner?.Name ?? tex.GetPathName()); }
            else o.TintOnly = true;
            if (hasTint && !white) { o.HasTint = true; o.TintR = Math.Max(0, tint.R); o.TintG = Math.Max(0, tint.G); o.TintB = Math.Max(0, tint.B); }
            if (o.TintOnly && !o.HasTint) { o.TintR = o.TintG = o.TintB = 1; o.HasTint = true; }   // placeholder white, no tint: white, as in game
            Picks.Add($"{mat.Name}: {(arr != null ? $"{pickName}={arr.Name} (array)" : o.Source != null ? $"{pickName}={tex.Name}" : "no colour texture")}"
                      + (o.HasTint && tintName != null ? $", tint {tintName}=({tint.R:0.###},{tint.G:0.###},{tint.B:0.###})" : ""));
            return o;
        }

        static readonly float[] ToLinear = Enumerable.Range(0, 256).Select(i => { float c = i / 255f; return c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f); }).ToArray();
        static byte ToSrgb(float l) { l = Math.Clamp(l, 0, 1); float c = l <= 0.0031308f ? l * 12.92f : 1.055f * MathF.Pow(l, 1 / 2.4f) - 0.055f; return (byte)Math.Clamp((int)(c * 255 + 0.5f), 0, 255); }

        static uint ApplyTint(uint c, Tex t) =>
            (c & 0xFF000000u) | ToSrgb(ToLinear[c & 0xFF] * t.TintR) | (uint)ToSrgb(ToLinear[c >> 8 & 0xFF] * t.TintG) << 8 | (uint)ToSrgb(ToLinear[c >> 16 & 0xFF] * t.TintB) << 16;

        static uint[] ToPx(CTexture img, out bool ok)
        {
            ok = true;
            int n = img.Width * img.Height, bpp = n > 0 ? img.Data.Length / n : 0;
            var px = new uint[n];
            switch (img.PixelFormat)
            {
                case EPixelFormat.PF_B8G8R8A8 when bpp >= 4:
                    for (int i = 0; i < n; i++) px[i] = (uint)(img.Data[i * 4 + 2] | img.Data[i * 4 + 1] << 8 | img.Data[i * 4] << 16 | img.Data[i * 4 + 3] << 24);
                    break;
                case EPixelFormat.PF_R8G8B8A8 when bpp >= 4:
                    for (int i = 0; i < n; i++) px[i] = BitConverter.ToUInt32(img.Data, i * 4);
                    break;
                default:
                    if (bpp == 1) { for (int i = 0; i < n; i++) { uint g = img.Data[i]; px[i] = g | g << 8 | g << 16 | 0xFF000000u; } }
                    else ok = false;
                    break;
            }
            return px;
        }

        /// <summary>Decodes the scene's textures (mip at most texSize), RGBA.</summary>
        public void LoadTextures(int texSize = TextureSize)
        {
            foreach (var t in textures)
            {
                if (t.ArraySource != null && t.Layers == null)
                {
                    try
                    {
                        var slices = t.ArraySource.DecodeTextureArray(t.ArraySource.GetMipIndexByMaxSize(texSize));
                        if (slices is { Length: > 0 })
                        {
                            var layers = new List<uint[]>();
                            foreach (var sl in slices)
                            {
                                if (sl == null || sl.Width != slices[0].Width || sl.Height != slices[0].Height) { layers.Add(null); continue; }
                                var lp = ToPx(sl, out var ok);
                                layers.Add(ok ? lp : null);
                            }
                            if (layers.Count > 0 && layers[0] != null) { t.W = slices[0].Width; t.H = slices[0].Height; t.Layers = layers.ToArray(); t.Px = layers[0]; }
                            else Notes.Add("a texture array did not decode (drawn grey)");
                        }
                    }
                    catch (Exception) { Notes.Add("a texture array did not decode (drawn grey)"); }
                    finally { t.ArraySource = null; }
                    continue;
                }
                if (t.Px != null || t.Source == null) continue;
                try
                {
                    if (DecodePlain(t.Source, texSize, out t.W, out t.H, out string note) is not { } px) { Notes.Add(note); continue; }
                    t.Px = px;
                    if (t.DyeMask != null)
                        try { if (DecodePlain(t.DyeMask, texSize, out int dw, out int dh, out _) is { } dpx) BakeDyes(t, dpx, dw, dh); }
                        catch (Exception) { Notes.Add("a paint mask did not decode (left out)"); }
                    if (t.Overlay != null && t.OverlayTris is { Count: > 0 })
                        try { if (DecodePlain(t.Overlay, texSize, out int ow, out int oh, out _) is { } opx) BakeOverlay(t, opx, ow, oh); }
                        catch (Exception) { Notes.Add("a face expression sheet did not decode (left out)"); }
                }
                catch (Exception) { Notes.Add("a texture did not decode (drawn grey)"); }
                finally { t.Source = null; t.DyeMask = null; t.Overlay = null; t.OverlayTris = null; }
            }
        }

        /// <summary>Paints a texture's zones: colour x (1 + (dye - 1) x mask), channel by channel, in linear values.</summary>
        static void BakeDyes(Tex t, uint[] mask, int mw, int mh)
        {
            var px = (uint[])t.Px.Clone();
            for (int y = 0; y < t.H; y++)
                for (int x = 0; x < t.W; x++)
                {
                    uint m = mask[Math.Min(mh - 1, y * mh / t.H) * mw + Math.Min(mw - 1, x * mw / t.W)], c = px[y * t.W + x];
                    float r = ToLinear[c & 0xFF], g = ToLinear[c >> 8 & 0xFF], b = ToLinear[c >> 16 & 0xFF];
                    for (int k = 0; k < 4; k++)
                    {
                        float a = (m >> (8 * k) & 0xFF) / 255f; var d = t.Dyes[k];
                        r *= 1 + (d.R - 1) * a; g *= 1 + (d.G - 1) * a; b *= 1 + (d.B - 1) * a;
                    }
                    px[y * t.W + x] = (c & 0xFF000000u) | ToSrgb(r) | (uint)ToSrgb(g) << 8 | (uint)ToSrgb(b) << 16;
                }
            t.Px = px;
        }

        /// <summary>Lays a monster's expression sheet over its body texture, as the master mixes them (by the sheet's alpha):
        /// every face triangle is drawn in the body texture's space and sampled from the sheet's first face.</summary>
        static void BakeOverlay(Tex t, uint[] sheet, int sw, int sh)
        {
            var tris = t.OverlayTris; int W = t.W, H = t.H; var px = (uint[])t.Px.Clone();
            static float Frac(float x) => x - MathF.Floor(x);
            for (int i = 0; i + 11 < tris.Count; i += 12)
            {
                // body UV of the three corners, kept together across the 0..1 wrap
                float bu0 = tris[i], bv0 = tris[i + 1], bu1 = tris[i + 4], bv1 = tris[i + 5], bu2 = tris[i + 8], bv2 = tris[i + 9];
                float ou = MathF.Floor(Math.Min(bu0, Math.Min(bu1, bu2))), ovv = MathF.Floor(Math.Min(bv0, Math.Min(bv1, bv2)));
                float x0 = (bu0 - ou) * W, y0 = (bv0 - ovv) * H, x1 = (bu1 - ou) * W, y1 = (bv1 - ovv) * H, x2 = (bu2 - ou) * W, y2 = (bv2 - ovv) * H;
                float area = (x1 - x0) * (y2 - y0) - (x2 - x0) * (y1 - y0);
                if (MathF.Abs(area) < 1e-6f) continue;
                int minX = Math.Max(0, (int)MathF.Floor(Math.Min(x0, Math.Min(x1, x2)))), maxX = Math.Min(W - 1, (int)MathF.Ceiling(Math.Max(x0, Math.Max(x1, x2))));
                int minY = Math.Max(0, (int)MathF.Floor(Math.Min(y0, Math.Min(y1, y2)))), maxY = Math.Min(H - 1, (int)MathF.Ceiling(Math.Max(y0, Math.Max(y1, y2))));
                if ((long)(maxX - minX + 1) * (maxY - minY + 1) > 4L * W * H) continue;
                for (int y = minY; y <= maxY; y++)
                    for (int x = minX; x <= maxX; x++)
                    {
                        float qx = x + 0.5f, qy = y + 0.5f;
                        float w0 = ((x1 - qx) * (y2 - qy) - (x2 - qx) * (y1 - qy)) / area;
                        float w1 = ((x2 - qx) * (y0 - qy) - (x0 - qx) * (y2 - qy)) / area;
                        float w2 = 1 - w0 - w1;
                        if (w0 < -1e-3f || w1 < -1e-3f || w2 < -1e-3f) continue;
                        float su = w0 * tris[i + 2] + w1 * tris[i + 6] + w2 * tris[i + 10], sv = w0 * tris[i + 3] + w1 * tris[i + 7] + w2 * tris[i + 11];
                        int sx = Math.Clamp((int)(Frac(su) * sw), 0, sw - 1), sy = Math.Clamp((int)(Frac(sv) * sh), 0, sh - 1);
                        uint s = sheet[sy * sw + sx]; float a = (s >> 24) / 255f;
                        if (a <= 0) continue;
                        uint b = px[y * W + x];
                        uint Mix(int sh8) => (uint)Math.Clamp((int)MathF.Round(((b >> sh8) & 0xFF) * (1 - a) + ((s >> sh8) & 0xFF) * a), 0, 255) << sh8;
                        px[y * W + x] = Mix(0) | Mix(8) | Mix(16) | (b & 0xFF000000u);
                    }
            }
            t.Px = px;
        }

        /// <summary>One 2D texture as RGBA (R in the low byte), or null with a note.</summary>
        static uint[] DecodePlain(UTexture source, int texSize, out int w, out int h, out string note)
        {
            w = h = 0; note = null;
            {
                {
                    var img = source.Decode(texSize);
                    if (img == null) { note = "a texture did not decode (drawn grey)"; return null; }
                    int n = img.Width * img.Height, bpp = n > 0 ? img.Data.Length / n : 0;   // the data may run past one image (slices, padding)
                    var px = new uint[n];
                    switch (img.PixelFormat)
                    {
                        case EPixelFormat.PF_B8G8R8A8 when bpp >= 4:
                            for (int i = 0; i < n; i++) px[i] = (uint)(img.Data[i * 4 + 2] | img.Data[i * 4 + 1] << 8 | img.Data[i * 4] << 16 | img.Data[i * 4 + 3] << 24);
                            break;
                        case EPixelFormat.PF_R8G8B8A8 when bpp >= 4:
                            for (int i = 0; i < n; i++) px[i] = BitConverter.ToUInt32(img.Data, i * 4);
                            break;
                        case EPixelFormat.PF_FloatRGBA when bpp >= 8:   // half floats: clamped, as stored
                            for (int i = 0; i < n; i++)
                            {
                                uint q = 0;
                                for (int k = 0; k < 4; k++) q |= (uint)Math.Clamp((int)((float)BitConverter.ToHalf(img.Data, i * 8 + k * 2) * 255f + 0.5f), 0, 255) << (8 * k);
                                px[i] = q;
                            }
                            break;
                        default:
                            if (bpp == 1) { for (int i = 0; i < n; i++) { uint g = img.Data[i]; px[i] = g | g << 8 | g << 16 | 0xFF000000u; } }
                            else { note = $"texture format {img.PixelFormat} not handled (drawn grey)"; return null; }
                            break;
                    }
                    w = img.Width; h = img.Height;
                    return px;
                }
            }
        }

        /// <summary>Orthographic, unlit render: RGBA8 (straight alpha) size x size, drawn at size*ss and box-filtered. Camera
        /// direction: azimuth around Z from +X, pitch above the horizon. fitMinZ: fit the frame to the geometry above that Z only
        /// (the upper body); the rest is drawn and cut by the frame. Null when nothing is drawn.</summary>
        public byte[] Render(int size, int ss, float azimuthDeg, float pitchDeg, float? fitMinZ) => Render(size, ss, azimuthDeg, pitchDeg, fitMinZ, null, 0, 0);

        /// <summary>The head scale of a figure: Bip001Head's height above Bip001Pelvis (about 60 cm on an adult), else a
        /// sixth of the drawn height. Null without a head bone.</summary>
        public float? HeadScale()
        {
            if (HeadPos is not { } h) return null;
            if (PelvisZ is { } p && h.Z - p > 1) return h.Z - p;
            var (mn, mx) = Box();
            return (mx[2] - mn[2]) / 6f;
        }

        /// <summary>How full a head shot may be: above this share of covered picture it shows a piece of the model, not its head.
        /// It then grows until no more than Roomy is covered.</summary>
        internal static float FullPicture = 0.85f, Roomy = 0.62f;
        const float FrameStep = 1.2f;

        bool measured; float grown = 1;

        /// <summary>How much wider than usual the head shot has to be: 1 for people. The distance from hips to head does not say how
        /// large the head of an animal, a machine or a masked giant is; the frame then grows until the model's outline shows in it.
        /// 0 = not before the whole model fits: it is drawn whole.</summary>
        public float HeadGrown()
        {
            if (measured) return grown;
            measured = true;
            if (HeadPos is null || HeadScale() is not { } hs) return grown = 1;
            var (mn, mx) = Box();
            float whole = Math.Max(mx[2] - mn[2], Math.Max(mx[0] - mn[0], mx[1] - mn[1]));
            for (grown = 1; grown * HeadZoom * hs < whole; grown *= FrameStep)
                if (Covered(Render(48, 1, 90 - HeadYaw, HeadPitch, null, HeadFocus(HeadLift, grown), grown * HeadZoom * hs, 0)) <= (grown == 1 ? FullPicture : Roomy)) return grown;
            return grown = 0;
        }

        static float Covered(byte[] rgba)
        {
            if (rgba == null) return 0;
            int n = 0;
            for (int i = 3; i < rgba.Length; i += 4) if (rgba[i] > 0) n++;
            return n * 4f / rgba.Length;
        }

        /// <summary>What the head shot looks at. A wider one moves up, as far as the model goes on above it: hats, ears and horns.</summary>
        FVector HeadFocus(float lift, float wider)
        {
            var h = HeadPos.Value;
            float hs = HeadScale() ?? 0, z = h.Z + lift * hs;
            if (wider > 1)
            {
                float frame = wider * HeadZoom * hs, above = Box().mx[2] - (z + frame / 2);
                if (above > 0) z += Math.Min(above, 0.1f * frame);
            }
            return new FVector(h.X, h.Y, z);
        }

        /// <summary>The main picture of a figure with a head bone: its head shot, or null when the whole model has to be shown.</summary>
        public byte[] HeadShot(int size, int ss)
            => HeadGrown() is > 0 and var g && HeadScale() is { } hs ? Render(size, ss, 90 - HeadYaw, HeadPitch, null, HeadFocus(HeadLift, g), g * HeadZoom * hs, 0) : null;

        /// <summary>A head shot: the frame centred on Bip001Head raised by lift x the head scale, the frame's width = zoom x the
        /// head scale. Null without a head bone.</summary>
        public byte[] RenderHead(int size, int ss, float azimuthDeg, float pitchDeg, float zoom, float lift)
        {
            if (HeadPos is not { } h || HeadScale() is not { } hs) return null;
            return Render(size, ss, azimuthDeg, pitchDeg, null, new FVector(h.X, h.Y, h.Z + lift * hs), zoom * hs, 0);
        }

        byte[] Render(int size, int ss, float azimuthDeg, float pitchDeg, float? fitMinZ, FVector? focus, float frame, int _)
        {
            int n = triTex.Count;
            if (n == 0) return null;
            float az = azimuthDeg * MathF.PI / 180f, pt = pitchDeg * MathF.PI / 180f;
            float dx = MathF.Cos(pt) * MathF.Cos(az), dy = MathF.Cos(pt) * MathF.Sin(az), dz = MathF.Sin(pt);
            float fx = -dx, fy = -dy, fz = -dz;
            var (rx, ry, rz) = Norm(-fy, fx, 0);                         // Z x view
            var (ux, uy, uz) = (fy * rz - fz * ry, fz * rx - fx * rz, fx * ry - fy * rx);   // view x right
            int S = size * ss, vc = n * 3;
            var sx = new float[vc]; var sy = new float[vc]; var sz = new float[vc];
            float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
            for (int i = 0; i < vc; i++)
            {
                float x = pos[i * 3], y = pos[i * 3 + 1], z = pos[i * 3 + 2];
                sx[i] = x * rx + y * ry + z * rz; sy[i] = x * ux + y * uy + z * uz; sz[i] = x * fx + y * fy + z * fz;
                if (fitMinZ is { } mz && z < mz) continue;
                minX = Math.Min(minX, sx[i]); maxX = Math.Max(maxX, sx[i]); minY = Math.Min(minY, sy[i]); maxY = Math.Max(maxY, sy[i]);
            }
            if (minX > maxX) return fitMinZ != null ? Render(size, ss, azimuthDeg, pitchDeg, null) : null;
            float extent = Math.Max(maxX - minX, maxY - minY);
            if (extent <= 1e-6f) return null;
            float scale = S * (1 - 2 * Margin) / extent, midX = (minX + maxX) / 2, midY = (minY + maxY) / 2;
            if (focus is { } fc && frame > 0)
            {   // head shot: a fixed frame around the focus point, no margin
                scale = S / frame;
                midX = fc.X * rx + fc.Y * ry + fc.Z * rz; midY = fc.X * ux + fc.Y * uy + fc.Z * uz;
            }
            for (int i = 0; i < vc; i++) { sx[i] = S / 2f + (sx[i] - midX) * scale; sy[i] = S / 2f - (sy[i] - midY) * scale; }
            var color = new uint[S * S]; var depth = new float[S * S];
            Array.Fill(depth, float.MaxValue);
            for (int t = 0; t < n; t++)
            {
                int a = t * 3, b = a + 1, c = a + 2, slot = triTex[t];
                var info = slot >= 0 && slot < textures.Count ? textures[slot] : null;
                var tex = info?.Px != null ? info : null;
                uint[] px = tex?.Px;
                if (tex?.Layers != null)
                {
                    int sl = Math.Clamp(triSlice[t], 0, tex.Layers.Length - 1);
                    px = tex.Layers[sl] ?? tex.Px;
                }
                uint flat = 0xFF808080u;   // no base colour: mid grey
                if (info is { TintOnly: true }) flat = ApplyTint(0xFFFFFFFFu, info);
                Tri(color, depth, S, sx[a], sy[a], sz[a], sx[b], sy[b], sz[b], sx[c], sy[c], sz[c],
                    uv[a * 2], uv[a * 2 + 1], uv[b * 2], uv[b * 2 + 1], uv[c * 2], uv[c * 2 + 1], tex, px, flat, noClip);
            }
            // box filter ss x ss, premultiplied average (coverage -> alpha)
            if (!noClip && Array.TrueForAll(color, p => p == 0) && textures.Any(x => x.Masked))
            {   // everything clipped: the base texture's alpha is not an opacity mask here; draw it opaque
                noClip = true;
                try { return Render(size, ss, azimuthDeg, pitchDeg, fitMinZ, focus, frame, 0); } finally { noClip = false; }
            }
            var outPx = new byte[size * size * 4];
            int k2 = ss * ss;
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    long r = 0, g = 0, bl = 0, al = 0;
                    for (int j = 0; j < ss; j++)
                        for (int i = 0; i < ss; i++)
                        {
                            uint p = color[(y * ss + j) * S + x * ss + i];
                            uint pa = p >> 24;
                            r += (p & 0xFF) * pa; g += (p >> 8 & 0xFF) * pa; bl += (p >> 16 & 0xFF) * pa; al += pa;
                        }
                    int o = (y * size + x) * 4;
                    if (al == 0) continue;
                    outPx[o] = (byte)(r / al); outPx[o + 1] = (byte)(g / al); outPx[o + 2] = (byte)(bl / al); outPx[o + 3] = (byte)(al / k2);
                }
            return outPx;
        }

        public ViewMesh BuildView()
        {
            int n = triTex.Count;
            if (n == 0) return null;
            var groups = new Dictionary<(int slot, int slice), List<int>>();
            for (int t = 0; t < n; t++)
            {
                int slot = triTex[t];
                var info = slot >= 0 && slot < textures.Count ? textures[slot] : null;
                int slice = info?.Layers != null ? Math.Clamp(triSlice[t], 0, info.Layers.Length - 1) : 0;
                var key = (slot, slice);
                if (!groups.TryGetValue(key, out var l)) groups[key] = l = new List<int>();
                l.Add(t);
            }
            var parts = new List<ViewPart>();
            float[] mn = { float.MaxValue, float.MaxValue, float.MaxValue }, mx = { float.MinValue, float.MinValue, float.MinValue };
            foreach (var ((slot, slice), tris) in groups)
            {
                var p = new float[tris.Count * 9]; var u = new float[tris.Count * 6];
                for (int i = 0; i < tris.Count; i++)
                    for (int k = 0; k < 3; k++)
                    {
                        int vi = tris[i] * 3 + k, o = (i * 3 + k) * 3;
                        float x = pos[vi * 3], y = pos[vi * 3 + 1], z = pos[vi * 3 + 2];
                        p[o] = x; p[o + 1] = z; p[o + 2] = y;   // game Z up, left-handed -> Y up, right-handed
                        u[(i * 3 + k) * 2] = uv[vi * 2]; u[(i * 3 + k) * 2 + 1] = uv[vi * 2 + 1];
                        for (int a = 0; a < 3; a++) { mn[a] = Math.Min(mn[a], p[o + a]); mx[a] = Math.Max(mx[a], p[o + a]); }
                    }
                var info = slot >= 0 && slot < textures.Count ? textures[slot] : null;
                uint flat = info is { TintOnly: true } ? ApplyTint(0xFFFFFFFFu, info) : 0xFF808080u;
                byte[] bgra = null; int w = 0, h = 0;
                if (info?.Px != null)
                {
                    var src = info.Layers != null ? info.Layers[slice] ?? info.Px : info.Px;
                    w = info.W; h = info.H; bgra = new byte[w * h * 4];
                    for (int i = 0; i < src.Length && i < w * h; i++)
                    {
                        uint c = src[i];
                        byte alpha = info.Masked ? (byte)((c >> 24) < 85 ? 0 : 255) : (byte)255;
                        if (info.Luma) { uint r = c & 0xFF; c = (c & 0xFF000000u) | r | r << 8 | r << 16; }
                        if (info.HasTint) c = ApplyTint(c, info);
                        bgra[i * 4] = (byte)(c >> 16); bgra[i * 4 + 1] = (byte)(c >> 8); bgra[i * 4 + 2] = (byte)c; bgra[i * 4 + 3] = alpha;
                    }
                }
                parts.Add(new ViewPart(p, u, w, h, bgra, flat));
            }
            // a masked texture whose alpha is not a mask clips everything: draw those opaque, as the pictures do
            foreach (var part in parts)
                if (part.Bgra is { } b)
                {
                    bool any = false;
                    for (int i = 3; i < b.Length && !any; i += 4) any = b[i] != 0;
                    if (!any) for (int i = 3; i < b.Length; i += 4) b[i] = 255;
                }
            float[] head = HeadPos is { } hp ? new[] { hp.X, hp.Z, hp.Y } : null;
            return new ViewMesh(parts, mn, mx, head, n);
        }

        static (float, float, float) Norm(float x, float y, float z)
        {
            float l = MathF.Sqrt(x * x + y * y + z * z);
            return l < 1e-12f ? (1, 0, 0) : (x / l, y / l, z / l);
        }

        static void Tri(uint[] color, float[] depth, int S, float x0, float y0, float z0, float x1, float y1, float z1, float x2, float y2, float z2,
                        float u0, float v0, float u1, float v1, float u2, float v2, Tex tex, uint[] texPx, uint flat, bool noClip)
        {
            float area = (x1 - x0) * (y2 - y0) - (x2 - x0) * (y1 - y0);
            if (MathF.Abs(area) < 1e-8f) return;
            int minX = Math.Max(0, (int)MathF.Floor(MathF.Min(x0, MathF.Min(x1, x2)))), maxX = Math.Min(S - 1, (int)MathF.Ceiling(MathF.Max(x0, MathF.Max(x1, x2))));
            int minY = Math.Max(0, (int)MathF.Floor(MathF.Min(y0, MathF.Min(y1, y2)))), maxY = Math.Min(S - 1, (int)MathF.Ceiling(MathF.Max(y0, MathF.Max(y1, y2))));
            if (minX > maxX || minY > maxY) return;
            float inv = 1f / area;
            for (int y = minY; y <= maxY; y++)
            {
                float py = y + 0.5f;
                for (int x = minX; x <= maxX; x++)
                {
                    float px = x + 0.5f;
                    float w0 = ((x1 - px) * (y2 - py) - (x2 - px) * (y1 - py)) * inv;
                    float w1 = ((x2 - px) * (y0 - py) - (x0 - px) * (y2 - py)) * inv;
                    float w2 = 1 - w0 - w1;
                    if (w0 < -1e-5f || w1 < -1e-5f || w2 < -1e-5f) continue;
                    float z = w0 * z0 + w1 * z1 + w2 * z2;
                    int i = y * S + x;
                    if (z >= depth[i]) continue;
                    uint c = flat;
                    if (tex != null)
                    {
                        c = Sample(tex, texPx, w0 * u0 + w1 * u1 + w2 * u2, w0 * v0 + w1 * v1 + w2 * v2);
                        if (tex.Masked && !noClip && (c >> 24) < 85) continue;   // opacity mask (clip 1/3), alpha = the base texture's
                        if (tex.Luma) { uint r = c & 0xFF; c = (c & 0xFF000000u) | r | r << 8 | r << 16; }
                        if (tex.HasTint) c = ApplyTint(c, tex);
                    }
                    depth[i] = z;
                    color[i] = c | 0xFF000000u;   // translucent and masked drawn opaque
                }
            }
        }

        /// <summary>Bilinear, wrapping (Repeat).</summary>
        static uint Sample(Tex t, uint[] px, float u, float v)
        {
            float fx = (u - MathF.Floor(u)) * t.W - 0.5f, fy = (v - MathF.Floor(v)) * t.H - 0.5f;
            int x0 = (int)MathF.Floor(fx), y0 = (int)MathF.Floor(fy);
            float ax = fx - x0, ay = fy - y0;
            int X0 = ((x0 % t.W) + t.W) % t.W, X1 = (X0 + 1) % t.W, Y0 = ((y0 % t.H) + t.H) % t.H, Y1 = (Y0 + 1) % t.H;
            uint p00 = px[Y0 * t.W + X0], p10 = px[Y0 * t.W + X1], p01 = px[Y1 * t.W + X0], p11 = px[Y1 * t.W + X1];
            uint r = 0;
            for (int sh = 0; sh < 32; sh += 8)
            {
                float a = (p00 >> sh & 0xFF) * (1 - ax) + (p10 >> sh & 0xFF) * ax, b = (p01 >> sh & 0xFF) * (1 - ax) + (p11 >> sh & 0xFF) * ax;
                r |= (uint)Math.Clamp((int)(a * (1 - ay) + b * ay + 0.5f), 0, 255) << sh;
            }
            return r;
        }
    }
}
