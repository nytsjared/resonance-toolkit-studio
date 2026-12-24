using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;

namespace WuwaExtract;

/// <summary>Writes the files the Blender add-on reads. Shared by the CLI (Program.cs) and the FModel fork, so both write
/// exactly the same files. Layout:
///   - &lt;blueprint folder&gt;/&lt;BP&gt;.ww_attachments.json and &lt;BP&gt;.ww_cues.json, beside the blueprint's own JSON;
///   - cues of a run by cue ids / weapons: Client/Content/Aki/WW_Cues/&lt;ids&gt;.ww_cues.json;
///   - Client/Content/Aki/WW_Blueprints.json: per blueprint, its files and its body model's folder;
///   - &lt;clip folder&gt;/WW_Notifies.json (NotifiesStore);
///   - run logs: &lt;export root&gt;/WW_Logs/manifest_&lt;tag&gt;.json.
/// The old fixed names (attachments.json, cues.json, manifest.json at the export root) are still written while
/// LegacyNames is true; they hold the latest run only. MoveRootFiles moves the files of exports made before rev. 3.</summary>
public static class Outputs
{
    public const string AttachmentsPrefix = "attachments_", CuesPrefix = "cues_", ManifestPrefix = "manifest_";
    public static bool LegacyNames = false;
    /// <summary>Version of the `states` list and the cues' `buffs` in cues_*.json (absent in files written before it).</summary>
    public const int StatesVersion = 2;   // 2: state name / tag / places, cue shortName / contents

    static readonly JsonSerializerSettings Camel = new()
    {
        Formatting = Formatting.Indented,
        ContractResolver = new DefaultContractResolver { NamingStrategy = new CamelCaseNamingStrategy { ProcessDictionaryKeys = false } },
    };

    /// <summary>The name used in file names: the package's last path part ("BP_Lupa"), safe for a file name.</summary>
    public static string Tag(string package)
    {
        var p = Rules.Normalize(package, out _) ?? package.Trim('/');
        var leaf = p.Substring(p.LastIndexOf('/') + 1);
        foreach (var c in Path.GetInvalidFileNameChars()) leaf = leaf.Replace(c, '_');
        return leaf;
    }

    /// <summary>&lt;BP&gt;.ww_attachments.json beside the blueprint after RunBlueprint: the body and every mesh the BP
    /// attaches; recorded in WW_Blueprints.json.</summary>
    public static string WriteAttachments(ChainExtractor ex, string outDir, string blueprint)
    {
        string path = WriteAt(AttachmentsPath(outDir, blueprint), new
        {
            tool = "wuwa_extract", blueprint, characterMesh = ex.CharacterMesh,
            units = "UE: cm, degrees (Pitch, Yaw, Roll), left-handed Z-up", attachments = ex.Attachments,
            follow = ex.Follows,
            followFields = "follow = per component with an anim blueprint follow map (AnimGraphNode_ExtraFollowAnims, ABP class default object ExtraRibbonAnims): clips = character sequence name -> prop sequence package. While the character plays that sequence the component plays the mapped one (native; Expected: same start, time-synced). The prop sequences are in notifies.json with role \"follow\"",
            kposeEffects = ex.KposeEffects,
            kposeFields = "kposeEffects = PermanentEffects of the model's Kpose actor (Character/Kpose/*/<model>, the game's display pose): group, attach, socket (body bone), skeletalTag, location (cm) / rotation (quaternion x y z w) / scale relative to the socket; shown all the time in that pose",
        }, outDir, "attachments.json");
        RecordBlueprint(outDir, blueprint, attachmentsPath: path, bodyMesh: ex.CharacterMesh?.Mesh, gameVersion: ShaderAssets.GameVersionOf(ex.Provider));
        return path;
    }

    /// <summary>&lt;BP&gt;.ww_cues.json beside the blueprint after RunCues / RunBlueprint with AutoCues (recorded in
    /// WW_Blueprints.json); without a blueprint Client/Content/Aki/WW_Cues/&lt;id prefixes&gt;.ww_cues.json ("1211.ww_cues.json").</summary>
    public static string WriteCues(ChainExtractor ex, string outDir, string blueprint, IEnumerable<string> idPrefixes,
                                   IEnumerable<string> groupFolders, string idSource, IEnumerable<string> weaponNames = null)
    {
        var prefixes = idPrefixes.ToList(); var folders = groupFolders.ToList(); var weaponList = (weaponNames ?? Array.Empty<string>()).ToList();
        string owner = blueprint != null ? Tag(blueprint) : string.Join("_", prefixes.Concat(folders).Concat(weaponList));
        string path = WriteAt(CuesPath(outDir, blueprint, owner), new
        {
            tool = "wuwa_extract", blueprint, idPrefixes = prefixes, idSource, groupFolders = folders, weaponNames = weaponList,
            weapons = ex.Weapons,
            weaponsFields = "weapons = the WeaponCase0 / WeaponCase1 cues' weapons (--weapon, --weapon-meshes): folder = weapon folder + model suffix, family = kind folder under Character/Weapon, " +
                            "mesh / scabbardMesh = package paths derived from the folder name by the game's naming (meshFound / scabbardFound = exists in the paks; found ones are walked: JSON, .uemodel, materials, textures), " +
                            "bones = the bone each cue component uses (WeaponCase0 = the weapon, WeaponCase1 = the scabbard; a cue with bone None follows the component origin), cues = cue ids",
            fields = "inferred from values: group f1, component f4 (Mesh = body), bone f5, location f6 (UE cm), rotation f7 (assumed Pitch, Yaw, Roll), scale f8; null = absent; buffs = the states (db_buff rows) that play the cue, empty = none found; " +
                     "shortName = the group name without DA / NS / Fx / Group / skill code / character prefix; contents = what the cue places, read from the exported JSONs: " +
                     "places (meshes > sprites > material > nothing), meshes (one per mesh object: mesh DataAsset or Niagara mesh renderer), renderer counts, materialControllers, other (types placing nothing), notOnDisk",
            statesVersion = StatesVersion,
            statesFields = "states = db_buff.db table buff rows that play cues of this file (field meanings inferred from values): " +
                           "buff = row id; name = short names of its cues that place something (all its cues when none does), from the group names; " +
                           "tag = first tag without a hashed part (raw) or null; places = kinds its cues place (empty = nothing to show); cues = its f27 cue ids (float64 vector) that are in this file, then the cue whose id equals the buff id; " +
                           "f27 = the f27 ids in this file; f27Elsewhere = f27 ids not in this file; sameIdCue = a cue with the buff's id is in this file; " +
                           "label = last path part of that cue's group (invented, db_buff has no name); match = why the buff was taken " +
                           "(id prefix / cue id / f27); tags = gameplay tag string lists by slot f28..f38 (slot meanings unknown, character tags partly hashed)",
            states = ex.States,
            cues = ex.CueList,
        }, outDir, "cues.json");
        if (blueprint != null) RecordBlueprint(outDir, blueprint, cuesPath: path, gameVersion: ShaderAssets.GameVersionOf(ex.Provider));
        return path;
    }

    /// <summary>This run's animations into their folders' WW_Notifies.json (same package = replaced with this run's
    /// from / role, the folder's others kept), so exports of several characters add up. Returns the files written.</summary>
    public static List<string> MergeNotifies(ChainExtractor ex, string outDir, string gameVersion = null)
    {
        if (ex.Animations.Count == 0) return new List<string>();
        var anims = ((JObject)ex.NotifiesDocument(left => ex.Report("Reading animation events", left, 0.9 + 0.1 * (ex.Animations.Count - left) / ex.Animations.Count))["animations"]).Properties().Select(p => new KeyValuePair<string, JObject>(p.Name, (JObject)p.Value)).ToList();
        NotifiesStore.MergeIntoFolders(outDir, anims, gameVersion, "wuwa_extract");
        return anims.Select(a => NotifiesStore.FileFor(outDir, a.Key)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>manifest_&lt;tag&gt;.json: what this run exported, missed, skipped. tag = the first root's name.</summary>
    public static string WriteManifest(ChainExtractor ex, string outDir, string mode, IEnumerable<string> roots)
    {
        var list = roots.ToList();
        string tag = list.Count > 0 ? Tag(list[0]) : mode ?? "run", root = string.Join(";", list), path = ManifestPath(outDir, tag);
        var record = File.Exists(path) ? ExportRecord.Read(path) : null;
        if (record?.Root != null && !record.Root.Equals(root, StringComparison.OrdinalIgnoreCase))
        {   // another model whose file has the same name keeps its manifest
            path = ManifestPath(outDir, tag + "_" + Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(root.ToLowerInvariant())), 0, 4));
            record = File.Exists(path) ? ExportRecord.Read(path) : null;
        }
        record ??= new ExportRecord();
        record.Add(ex.Exported);
        foreach (var (package, wrote) in ex.ReadOnly) { record.Used.Add(package); if (wrote) record.Written.Add(package); }
        return WriteAt(path, new
        {
            tool = "wuwa_extract", mode, root, outDir,
            packages = record.ToJson(),   // of every run of this root: what it wrote, and what was there before (ExportRemoval)
            counts = new { exported = ex.Exported.Count, missing = ex.Missing.Count, skipped = ex.Skipped.Count, errors = ex.Errors.Count, warnings = ex.Warnings.Count },
            exported = ex.Exported, missing = ex.Missing, skipped = ex.Skipped, errors = ex.Errors, warnings = ex.Warnings,
            bullets = ex.BulletList,   // the bullets the notifies spawn and the groups their rows bring (RunBullets)
            not_followed_summary = ex.NotFollowed,
        }, outDir, "manifest.json");
    }
    // ------------------------------------------------------------------ where the files go

    public const string AttachmentsSuffix = ".ww_attachments.json", CuesSuffix = ".ww_cues.json";
    /// <summary>Cues files with no blueprint (a run by cue ids / weapons), below the export root.</summary>
    public const string CueFolder = "Client/Content/Aki/WW_Cues";
    /// <summary>Run logs (manifests), outside Client so no asset path can collide.</summary>
    public const string LogsFolder = "WW_Logs";
    /// <summary>Per blueprint: its attachments / cues files and its body model's folder.</summary>
    public const string BlueprintIndex = "Client/Content/Aki/WW_Blueprints.json";

    static string Local(string exportRoot, string rel) => Path.Combine(exportRoot, rel.Replace('/', Path.DirectorySeparatorChar));
    static string Rel(string exportRoot, string path) => Path.GetRelativePath(exportRoot, path).Replace(Path.DirectorySeparatorChar, '/');
    static string BlueprintPackage(string blueprint) => Rules.Normalize(blueprint, out _) ?? blueprint.Trim('/');

    /// <summary>&lt;blueprint folder&gt;/&lt;BP&gt;.ww_attachments.json</summary>
    public static string AttachmentsPath(string exportRoot, string blueprint) => Local(exportRoot, BlueprintPackage(blueprint) + AttachmentsSuffix);

    /// <summary>&lt;blueprint folder&gt;/&lt;BP&gt;.ww_cues.json, or Client/Content/Aki/WW_Cues/&lt;owner&gt;.ww_cues.json without a blueprint.</summary>
    public static string CuesPath(string exportRoot, string blueprint, string owner) =>
        blueprint != null ? Local(exportRoot, BlueprintPackage(blueprint) + CuesSuffix) : Local(exportRoot, CueFolder + "/" + owner + CuesSuffix);

    public static string ManifestPath(string exportRoot, string tag) => Path.Combine(exportRoot, LogsFolder, ManifestPrefix + tag + ".json");

    static string WriteAt(string path, object doc, string legacyRoot = null, string legacyName = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        string text = JsonConvert.SerializeObject(doc, Camel);
        AtomicWrite(path, text);
        if (LegacyNames && legacyName != null && legacyRoot != null) File.WriteAllText(Path.Combine(legacyRoot, legacyName), text, new UTF8Encoding(false));
        return path;
    }

    static void AtomicWrite(string path, string text)
    {
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, text, new UTF8Encoding(false));
        for (int attempt = 0; ; attempt++)
        {
            try { File.Move(tmp, path, true); return; }
            catch (Exception e) when ((e is IOException || e is UnauthorizedAccessException) && attempt < 50) { Thread.Sleep(200); }
        }
    }

    // ------------------------------------------------------------------ WW_Blueprints.json

    static readonly object IndexLock = new();

    /// <summary>Records a blueprint's files in WW_Blueprints.json (read, update the one entry, write atomically). A null
    /// argument leaves that field as it was.</summary>
    public static void RecordBlueprint(string exportRoot, string blueprint, string attachmentsPath = null, string cuesPath = null,
                                       string bodyMesh = null, string gameVersion = null)
    {
        lock (IndexLock)
        {
            string path = Local(exportRoot, BlueprintIndex);
            var doc = ReadIndex(path);
            var bps = (JObject)doc["blueprints"];
            string pkg = BlueprintPackage(blueprint);
            var e = bps[pkg] as JObject ?? new JObject();
            if (attachmentsPath != null) e["attachments"] = Rel(exportRoot, attachmentsPath);
            if (cuesPath != null) e["cues"] = Rel(exportRoot, cuesPath);
            if (bodyMesh != null) { e["body_mesh"] = bodyMesh; e["body_folder"] = NotifiesStore.FolderOf(bodyMesh); }
            e["updated"] = Now();
            bps[pkg] = e;
            doc["generated"] = Now();
            if (gameVersion != null) doc["game_version"] = gameVersion;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            AtomicWrite(path, doc.ToString(Formatting.Indented));
        }
    }

    static string Now() => DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);

    static JObject ReadIndex(string path)
    {
        try
        {
            if (File.Exists(path) && JObject.Parse(File.ReadAllText(path, Encoding.UTF8)) is { } o && (string)o["format"] == "wuwa.blueprints"
                && o["blueprints"] is JObject) return o;
        }
        catch (JsonException) { }
        return new JObject
        {
            ["format"] = "wuwa.blueprints", ["version"] = 1, ["game_version"] = null, ["generated"] = Now(),
            ["fields"] = "blueprints: blueprint package -> attachments / cues = its <BP>.ww_attachments.json / <BP>.ww_cues.json (paths below the export root), " +
                         "body_mesh = the body (CharacterMesh0) mesh package, body_folder = its folder, updated = when this entry was last written",
            ["blueprints"] = new JObject(),
        };
    }

    // ------------------------------------------------------------------ Move Outputs

    public sealed class MoveResult
    {
        public int Attachments, Cues, CueSets, Manifests, Legacy, Superseded;
        public readonly List<string> Orphaned = new();   // root file -> WW_Logs/orphaned (blueprint not in the paks)
        public readonly List<string> Errors = new();
    }

    /// <summary>One-time move of the root files written by older versions of this layout: every
    /// attachments_*.json / cues_*.json beside its blueprint, cue-id files to WW_Cues, manifest_*.json to WW_Logs, the
    /// legacy attachments.json / cues.json / manifest.json to WW_Logs/legacy, and WW_Blueprints.json written.
    /// A file whose blueprint is not in the paks goes to WW_Logs/orphaned. When the new place already has a file (a run
    /// after rev. 3), the newer one stays there and the older goes to WW_Logs/superseded. Nothing is re-extracted.</summary>
    public static MoveResult MoveRootFiles(Func<string, bool> inPaks, string exportRoot, string gameVersion = null, Action<string> log = null)
    {
        var r = new MoveResult();
        string logs = Path.Combine(exportRoot, LogsFolder);
        void Move(string from, string to, bool superseding = true)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to));
            if (File.Exists(to))
            {
                if (superseding && File.GetLastWriteTimeUtc(to) >= File.GetLastWriteTimeUtc(from))
                {   // the new place has a newer file: keep it, park the old one
                    string park = Path.Combine(logs, "superseded", Path.GetFileName(from));
                    Directory.CreateDirectory(Path.GetDirectoryName(park));
                    File.Move(from, park, true); r.Superseded++;
                    return;
                }
                string park2 = Path.Combine(logs, "superseded", Path.GetFileName(to));
                Directory.CreateDirectory(Path.GetDirectoryName(park2));
                File.Move(to, park2, true); r.Superseded++;
            }
            File.Move(from, to);
        }
        JObject Read(string f) { try { return JObject.Parse(File.ReadAllText(f, Encoding.UTF8)); } catch { return null; } }

        foreach (var f in Directory.EnumerateFiles(exportRoot, "*.json", SearchOption.TopDirectoryOnly).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList())
        {
            string name = Path.GetFileName(f);
            try
            {
                if (name is "attachments.json" or "cues.json" or "manifest.json")
                { Move(f, Path.Combine(logs, "legacy", name), false); r.Legacy++; continue; }
                if (name.StartsWith(ManifestPrefix, StringComparison.OrdinalIgnoreCase))
                { Move(f, Path.Combine(logs, name)); r.Manifests++; continue; }
                bool att = name.StartsWith(AttachmentsPrefix, StringComparison.OrdinalIgnoreCase);
                bool cue = name.StartsWith(CuesPrefix, StringComparison.OrdinalIgnoreCase);
                if (!att && !cue) continue;
                var doc = Read(f);
                string bp = (string)doc?["blueprint"];
                if (cue && bp == null)
                {   // a run by cue ids / weapons: no blueprint
                    string owner = Path.GetFileNameWithoutExtension(name).Substring(CuesPrefix.Length);
                    Move(f, CuesPath(exportRoot, null, owner)); r.CueSets++; continue;
                }
                if (bp == null || !inPaks(BlueprintPackage(bp)))
                {
                    Move(f, Path.Combine(logs, "orphaned", name), false);
                    r.Orphaned.Add(name + (bp == null ? " (no blueprint in the file)" : " (" + bp + " is not in the game files)"));
                    continue;
                }
                if (att)
                {
                    string to = AttachmentsPath(exportRoot, bp);
                    Move(f, to); r.Attachments++;
                    RecordBlueprint(exportRoot, bp, attachmentsPath: to, bodyMesh: (string)(doc["characterMesh"] as JObject)?["mesh"], gameVersion: gameVersion);
                }
                else
                {
                    string to = CuesPath(exportRoot, bp, null);
                    Move(f, to); r.Cues++;
                    RecordBlueprint(exportRoot, bp, cuesPath: to, gameVersion: gameVersion);
                }
            }
            catch (Exception e) { r.Errors.Add($"{name}: {e.GetType().Name}: {e.Message}"); }
        }
        log?.Invoke($"move outputs: {r.Attachments} attachments and {r.Cues} cues files beside their blueprints, {r.CueSets} cue-id files to {CueFolder}, " +
                    $"{r.Manifests} manifests to {LogsFolder}, {r.Legacy} legacy files to {LogsFolder}/legacy, {r.Superseded} superseded, " +
                    $"{r.Orphaned.Count} orphaned, {r.Errors.Count} errors; index {BlueprintIndex}");
        foreach (var o in r.Orphaned) log?.Invoke("move outputs: orphaned " + o);
        foreach (var e in r.Errors) log?.Invoke("move outputs: ERROR " + e);
        return r;
    }

    /// <summary>The blueprint check of MoveRootFiles: the package is in the provider's files.</summary>
    public static Func<string, bool> InPaks(CUE4Parse.FileProvider.IFileProvider prov) =>
        pkg => prov.TryGetGameFile(pkg + ".uasset", out _) || prov.TryGetGameFile(pkg, out _);
}
