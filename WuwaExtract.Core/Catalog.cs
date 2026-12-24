using System.Text;
using CUE4Parse.FileProvider;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>The picker's catalog as a file for the Blender add-on: Client/Content/Aki/WW_Catalog.json,
/// one object per RoleEntry (Roles.Catalog, names in English: the FModel menus always pass "en") with its group and display name, the prop owners, and for
/// NPC looks the setup DataAsset's content. With it: the icons (the game's head / weapon icon textures, written as PNG + texture
/// JSON at their own package path) of every entry whose model is in the export, and WW_Exports.json, the record of which model
/// was exported under which game version.</summary>
public static class Catalog
{
    public const string CatalogFile = "Client/Content/Aki/WW_Catalog.json";
    public const string ExportsFile = "Client/Content/Aki/WW_Exports.json";

    public record Result(int Entries, int Looks, int UnnamedLooks, int OwnedProps, int ExportedEntries, int Icons, int IconsFailed, string Path);

    static string Local(string exportRoot, string rel) => Path.Combine(exportRoot, rel.Replace('/', Path.DirectorySeparatorChar));

    static readonly string[] MeshExtensions = { ".uemodel", ".psk", ".pskx", ".gltf", ".glb", ".fbx", ".obj" };

    /// <summary>Is this mesh package exported as a model: its package JSON and a mesh file (.uemodel, .psk, .gltf ...) beside it.
    /// A JSON alone (a folder exported as properties) is not a model the add-on can import.</summary>
    public static bool MeshExported(string exportRoot, string pkg)
    {
        string stem = Local(exportRoot, pkg);
        return File.Exists(stem + ".json") && MeshExtensions.Any(x => File.Exists(stem + x));
    }

    /// <summary>Is this entry's model in the export? A blueprint: any of its component meshes exported (else any mesh file in its
    /// folder's Model folder); a skin / weapon / prop: any of its Model packages exported as a mesh; a look: every mesh its
    /// model needs (not the body_low stand-in).</summary>
    public static bool IsExported(string exportRoot, RoleEntry e)
    {
        bool Mesh(string pkg) => MeshExported(exportRoot, pkg);
        switch (e.Type)
        {
            case EntryType.NpcLook:
                return e.Meshes.Count > 0 && e.Meshes.All(Mesh);
            case EntryType.Blueprint:
                if (e.Meshes.Any(Mesh)) return true;
                var model = Local(exportRoot, e.Folder + "/Model");
                return e.Meshes.Count == 0 && Directory.Exists(model) && MeshExtensions.Any(x => Directory.EnumerateFiles(model, "*" + x).Any());
            default:
                return e.Meshes.Any(Mesh);
        }
    }

    /// <summary>Tags the add-on hides by: "sp1" (an SP1 variant blueprint: BP_SB1WenHuoChiSP1), "helper" (a _Code / _Helper /
    /// _Heple blueprint beside a boss, named "(Code)" / "(Helper)").</summary>
    public static List<string> Tags(RoleEntry e)
    {
        var tags = new List<string>();
        if (e.Type != EntryType.Blueprint) return tags;
        string leaf = e.BlueprintName;
        if (System.Text.RegularExpressions.Regex.IsMatch(leaf, @"SP\d+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) tags.Add("sp1");
        if (System.Text.RegularExpressions.Regex.IsMatch(leaf, @"_(Code|Helper|Heple)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            || e.Name.EndsWith("(Code)", StringComparison.Ordinal) || e.Name.EndsWith("(Helper)", StringComparison.Ordinal)) tags.Add("helper");
        return tags;
    }

    public static JObject EntryJson(RoleEntry e, NpcLooks.Look look = null)
    {
        var o = new JObject
        {
            // no game text: no name (the add-on shows nothing rather than a developer label); label = the file / folder name
            ["type"] = e.Type.ToString(), ["id"] = e.Id, ["name"] = e.Unnamed ? null : e.Name, ["label"] = e.Unnamed ? e.Name : null, ["variant"] = e.Variant, ["kind"] = e.Kind, ["category"] = e.Category,
            ["blueprint"] = e.Blueprint, ["folder"] = e.Folder, ["icon"] = e.Icon, ["meshes"] = new JArray(e.Meshes),
            ["group"] = Roles.GroupOf(e.Kind), ["display_name"] = e.Unnamed ? null : e.DisplayName,
        };
        if (e.Type == EntryType.Prop)
            o["owner"] = e.Owners == null ? null : new JArray(e.Owners.Select(w => new JObject { ["id"] = w.Id, ["name"] = w.Name }));
        if (e.Type == EntryType.Blueprint)
        {
            o["components"] = e.Components == null ? null : new JArray(e.Components.Select(c => new JObject
            {
                ["component"] = c.Component, ["class"] = c.Class, ["mesh"] = c.Mesh, ["visible"] = c.Visible, ["parent"] = c.Parent, ["socket"] = c.Socket,
            }));
            o["tags"] = new JArray(Tags(e));
        }
        o["named"] = !e.Unnamed;              // false: no game text names it; name is then the file / folder / blueprint label
        o["name_source"] = e.Unnamed ? null : e.Source;
        if (e.Type == EntryType.NpcLook)
        {
            o["setup"] = e.Setup;
            if (look != null) o["look"] = NpcLooks.ToJson(look);
        }
        return o;
    }

    /// <summary>Writes WW_Catalog.json and the icons of the entries whose model is in the export.</summary>
    public static Result Write(IFileProvider prov, string exportRoot, string language, string gameVersion, Action<string> log, CancellationToken cancel = default)
    {
        var looks = new Dictionary<string, NpcLooks.Look>(StringComparer.OrdinalIgnoreCase);
        var entries = Roles.Catalog(prov, language ?? "en", s => log?.Invoke("catalog: " + s), looks);
        var exported = new List<RoleEntry>();
        var arr = new JArray();
        foreach (var e in entries)
        {
            bool isExported = IsExported(exportRoot, e);
            if (isExported) exported.Add(e);
            var o = EntryJson(e, e.Setup != null ? looks.GetValueOrDefault(e.Setup) : null);
            o["exported"] = isExported;
            arr.Add(o);
        }
        var doc = new JObject
        {
            ["format"] = "wuwa.catalog", ["version"] = 1, ["game_version"] = gameVersion, ["language"] = language ?? "en",
            ["generated"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
            ["notes"] = new JArray(
                "entries: Roles.Catalog of the FModel fork's character picker, in English; package paths Client/Content/Aki/... without extension",
                "named false: no game text names the entry; name and display_name are then null and label holds the file / folder / blueprint name; name_source: where the name came from (roleinfo, animalhandbook, placed entity, template, roleskin, weaponconf, weaponskin, flyskinconfig, drinksornament, template (model id), placed entity (model id), sibling blueprint / folder <x>, weapon part of <x>, character folder)",
                "group / display_name: the picker's own; owner: the characters a prop belongs to (null = none); exported: the entry's model (package JSON + mesh file) was in the Exports folder when this was written",
                "Blueprint: components = the blueprint's mesh components in order (CharacterMesh0 first; component, class, mesh, visible, parent, socket), meshes = their distinct meshes; tags: sp1 (SP1 variant), helper (_Code / _Helper blueprint)",
                "NpcLook: a PD_NpcSetupData DataAsset (setup), named by the templates of db_template.templateconfig whose ModelComponent.ModelType.NpcModel.Da is it (BaseInfoComponent.TidName), else by the placed entities (db_level_entity) using it; named false = no table names it, name is the file name",
                "look.meshes: the setup's meshes with their role (body, face, hair, body_up, body_down, part; body_low = a Skel_Main *_Low stand-in, not part of the model and not in meshes), DataAsset property and materials (main, then extras); one mesh named by two properties is listed once; look.outline_materials; look.properties: the setup's other properties as exported, object references as package paths",
                "icons: written as <icon>.png + <icon>.json (texture JSON) for every entry whose model is in the export, by Export Model Names and by each model export"),
            ["entries"] = arr,
        };
        Thumbnails.Annotate(doc, exportRoot);   // version 2: thumbnail fields from UI/Thumbnails/WW_Thumbnails.json + the roles list
        string path = Local(exportRoot, CatalogFile);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllText(path, doc.ToString(Formatting.Indented) + "\n", new UTF8Encoding(false));
        int looksN = entries.Count(e => e.Type == EntryType.NpcLook), unnamed = entries.Count(e => e.Type == EntryType.NpcLook && e.Unnamed);
        int owned = entries.Count(e => e.Type == EntryType.Prop && e.Owners != null);
        log?.Invoke($"catalog: {entries.Count} entries ({looksN} NPC looks, {unnamed} unnamed; {owned} props with an owner), {exported.Count} with their model in the export -> {path}");
        var (icons, failed) = WriteIcons(prov, exportRoot, exported.Select(e => e.Icon), log, cancel);
        return new Result(entries.Count, looksN, unnamed, owned, exported.Count, icons, failed, path);
    }

    /// <summary>Writes these icon textures (package paths; nulls and repeats ignored) as PNG + texture JSON at their package path,
    /// like any texture export; ones already there are left alone. Returns (written or present, failed).</summary>
    public static (int icons, int failed) WriteIcons(IFileProvider prov, string exportRoot, IEnumerable<string> icons, Action<string> log, CancellationToken cancel = default)
    {
        var todo = icons.Where(i => i != null).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (todo.Count == 0) return (0, 0);
        var ex = new ChainExtractor(prov, new ChainOptions { OutDir = exportRoot, MaxDepth = 0, Log = log, Cancel = cancel });
        int present = 0, failed = 0, written = 0;
        foreach (var icon in todo)
        {
            cancel.ThrowIfCancellationRequested();
            string png = Local(exportRoot, icon + ".png");
            if (File.Exists(png) && File.Exists(Local(exportRoot, icon + ".json"))) { present++; continue; }
            ex.Run(icon, "<icon>");
            if (File.Exists(png)) written++; else failed++;
        }
        foreach (var m in ex.Missing) log?.Invoke($"icon missing: {m.Reference}: {m.Reason}");
        foreach (var e in ex.Errors) log?.Invoke($"icon error: {e.Package}: {e.Error}");
        if (written + failed > 0) log?.Invoke($"icons: {written} written, {present} already there, {failed} failed");
        return (present + written, failed);
    }

    /// <summary>Records a model export in WW_Exports.json: {model package: {game_version, exported}}, the entry replaced when the
    /// model is exported again. FModel and the command-line exporter may both write it, so writers take turns (a named lock),
    /// the file is replaced whole (never left half written), and a file that does not read is kept aside as .bad, not wiped.</summary>
    public static string RecordExport(string exportRoot, string modelPackage, string gameVersion) => RecordExports(exportRoot, new[] { modelPackage }, gameVersion);

    /// <summary>Collects the packages of a run and records them once, when it ends (also when it is stopped).</summary>
    public sealed class ExportBatch(string exportRoot, string gameVersion) : IDisposable
    {
        readonly List<string> packages = new();
        public void Add(string package) => packages.Add(package);
        public void Dispose() { if (packages.Count > 0) RecordExports(exportRoot, packages, gameVersion); }
    }

    /// <summary>Takes models out of WW_Exports.json (their files were removed).</summary>
    public static void ForgetExports(string exportRoot, IReadOnlyList<string> modelPackages)
    {
        if (File.Exists(Local(exportRoot, ExportsFile))) RecordExports(exportRoot, modelPackages, null, true);
    }

    static string RecordExports(string exportRoot, IReadOnlyList<string> modelPackages, string gameVersion, bool forget = false)
    {
        string path = Local(exportRoot, ExportsFile);
        using var turn = new System.Threading.Mutex(false, @"Local\WuwaExtract.WW_Exports." + Convert.ToHexString(
            System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToLowerInvariant()))));
        bool held = false;
        try { held = turn.WaitOne(TimeSpan.FromSeconds(30)); } catch (System.Threading.AbandonedMutexException) { held = true; }
        try { return Record(path, modelPackages, gameVersion, forget); }
        finally { if (held) turn.ReleaseMutex(); }
    }

    static string Record(string path, IReadOnlyList<string> modelPackages, string gameVersion, bool forget)
    {
        JObject doc = null;
        try { if (File.Exists(path)) doc = JObject.Parse(File.ReadAllText(path, Encoding.UTF8)); }
        catch (JsonException)
        {
            try { File.Copy(path, path + ".bad", true); } catch (IOException) { }
            doc = null;
        }
        doc ??= new JObject { ["format"] = "wuwa.exports", ["version"] = 1, ["exports"] = new JObject() };
        if (doc["exports"] is not JObject exports) doc["exports"] = exports = new JObject();
        string now = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        if (forget)
            foreach (var row in exports.Properties().Where(r => modelPackages.Contains(r.Name, StringComparer.OrdinalIgnoreCase)).ToList()) row.Remove();
        else foreach (var package in modelPackages) exports[package] = new JObject { ["game_version"] = gameVersion, ["exported"] = now };
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        AtomicFile.WriteAllText(path, doc.ToString(Formatting.Indented) + "\n", new UTF8Encoding(false));
        return path;
    }
}
