using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>What an export brought, kept in its manifest (WW_Logs/manifest_&lt;tag&gt;.json, "packages"): used = every package it
/// lists, written = the ones that were not in the export folder before. Runs of the same root add up. A manifest without the
/// field is read from its "exported" list.</summary>
public sealed class ExportRecord
{
    public string Path, Root, Mode;
    public readonly HashSet<string> Used = new(StringComparer.OrdinalIgnoreCase), Written = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>True when the manifest has the "packages" field: then it lists every run of this root, not only the last one.</summary>
    public bool Complete;

    const string Present = "(already present)";

    public void Add(IEnumerable<ExportedItem> items)
    {
        foreach (var i in items) Add(i.Package, i.Files);
    }

    public void Add(string package, IEnumerable<string> files)
    {
        if (string.IsNullOrEmpty(package)) return;
        Used.Add(package);
        if (files.Any(f => !f.EndsWith(Present, StringComparison.Ordinal))) Written.Add(package);
    }

    public JObject ToJson() => new()
    {
        ["written"] = new JArray(Written.OrderBy(p => p, StringComparer.OrdinalIgnoreCase)),
        ["already_there"] = new JArray(Used.Where(p => !Written.Contains(p)).OrderBy(p => p, StringComparer.OrdinalIgnoreCase)),
    };

    public static ExportRecord Read(string path)
    {
        JObject doc;
        try { doc = JObject.Parse(File.ReadAllText(path, Encoding.UTF8)); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }
        var r = new ExportRecord { Path = path, Root = (string)doc["root"], Mode = (string)doc["mode"] };
        if (doc["packages"] is JObject p)
        {
            r.Complete = true;
            foreach (var t in p["written"] as JArray ?? new JArray()) { r.Used.Add((string)t); r.Written.Add((string)t); }
            foreach (var t in p["already_there"] as JArray ?? new JArray()) r.Used.Add((string)t);
        }
        else
            foreach (var e in (doc["exported"] as JArray ?? new JArray()).OfType<JObject>())
            {
                r.Add((string)e["package"], (e["files"] as JArray ?? new JArray()).Select(f => (string)f));
                // the anim blueprints an older run read were written too, and only named here
                if ((string)e["from"] is { } from && from.StartsWith("Client/Content/", StringComparison.OrdinalIgnoreCase) && r.Used.Add(from)) r.Written.Add(from);
            }
        return r;
    }

    public static List<ExportRecord> ReadAll(string exportRoot)
    {
        string dir = System.IO.Path.Combine(exportRoot, Outputs.LogsFolder);
        return !Directory.Exists(dir) ? new List<ExportRecord>()
            : Directory.EnumerateFiles(dir, "manifest_*.json").AsParallel().WithDegreeOfParallelism(4).Select(Read).Where(r => r != null).ToList();
    }

    /// <summary>Writes only the packages of a record that has its file already.</summary>
    public void Save()
    {
        var doc = JObject.Parse(File.ReadAllText(Path, Encoding.UTF8));
        doc["packages"] = ToJson();
        AtomicFile.WriteAllText(Path, doc.ToString(Formatting.None));
    }

    /// <summary>The files every model needs (shader assets, bikes, mechs, accessories) have no entry of their own: their runs add to
    /// one record each, so removing a character leaves what they use.</summary>
    public static void AddShared(string exportRoot, string name, IEnumerable<ExportedItem> items, IEnumerable<string> packages = null)
    {
        string path = Outputs.ManifestPath(exportRoot, "shared_" + name);
        var r = File.Exists(path) ? Read(path) : null;
        r ??= new ExportRecord { Path = path };
        r.Add(items);
        foreach (var p in packages ?? Array.Empty<string>()) r.Used.Add(p);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        AtomicFile.WriteAllText(path, new JObject { ["tool"] = "wuwa_extract", ["mode"] = "shared", ["root"] = name, ["packages"] = r.ToJson() }.ToString(Formatting.None));
    }
}

/// <summary>Removes exported models with the files only they need. A file goes when the removed exports wrote it (or it lies in
/// their own folder) and nothing that stays needs it: no other export's record, no shared table or list, and no reference in
/// a file that stays. Pictures of the interface (UI/) and the library's thumbnails stay.</summary>
public static class ExportRemoval
{
    /// <param name="Key">The package WW_Exports.json records.</param>
    /// <param name="Folder">The model's own folder, or null when it shares its folders with others (an NPC look).</param>
    /// <param name="Packages">Its own packages: meshes, blueprint, setup.</param>
    public record Target(string Key, string Folder, IReadOnlyList<string> Packages, string Weapon = null);

    public sealed class Plan
    {
        public string Root;
        public List<Target> Targets;
        public List<string> Files = new();              // full paths
        public long Bytes;
        public int Kept;                                // their files that stay
        /// <summary>For each of their packages that stays: the record, list or file that needs it.</summary>
        public Dictionary<string, string> KeptFor;
        public HashSet<string> Packages = new(StringComparer.OrdinalIgnoreCase);
        internal List<ExportRecord> Records = new(), Others = new();
        internal Dictionary<string, HashSet<string>> Heirs = new(StringComparer.OrdinalIgnoreCase);   // a kept package they wrote -> the records that need it
    }

    public record Result(bool Done, int Left);

    const string Aki = "Client/Content/Aki/";

    // tables that list every model of the game, or what was exported: naming a package there does not mean needing its files
    static readonly HashSet<string> Lists = new(StringComparer.OrdinalIgnoreCase)
    {
        "WW_Catalog.json", "WW_Blueprints.json", "WW_Exports.json", "WW_ModelNames.json", "WW_MonsterNames.json", "WW_Weapons.json", "WW_Physics.json",
        "WW_Thumbnails.json", "WW_PackageExport_report.json", "WW_PackageExport_slim_report.json",
    };

    static readonly Regex Variant = new(@"(?:_max\d+|_MIP\d+|_LAYER\d+|_lods|_SEQ\d+)$", RegexOptions.CultureInvariant);

    static string Disk(string root, string rel) => Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
    static string DirOf(string package) => package.Substring(0, package.LastIndexOf('/'));

    /// <summary>The package a file is written from, by its name up to the first dot.</summary>
    static string PackageOf(string dir, string file)
    {
        int dot = file.IndexOf('.');
        return dir + "/" + (dot < 0 ? file : file.Substring(0, dot));
    }

    /// <param name="otherFolders">The folders of the exported models that stay.</param>
    /// <param name="lists">Shader asset lists (the add-on's, the Studio's own).</param>
    public static Plan Find(string exportRoot, IReadOnlyList<Target> targets, IEnumerable<string> otherFolders, IEnumerable<string> lists, CancellationToken cancel = default)
    {
        exportRoot = Path.GetFullPath(exportRoot).TrimEnd(Path.DirectorySeparatorChar);
        var plan = new Plan { Root = exportRoot, Targets = targets.ToList() };
        var keys = targets.Select(t => t.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var r in ExportRecord.ReadAll(exportRoot)) (r.Root != null && keys.Contains(r.Root) ? plan.Records : plan.Others).Add(r);

        // ---- what is theirs: the packages they list, and the ones they wrote or own
        var theirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var owned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in plan.Records) { theirs.UnionWith(r.Used); owned.UnionWith(r.Written); }
        foreach (var t in targets)
        {
            foreach (var p in t.Packages.Where(p => p != null).Append(t.Key)) { theirs.Add(p); owned.Add(p); }
            if (t.Weapon != null) { theirs.Add(Outputs.CueFolder + "/" + t.Weapon); owned.Add(Outputs.CueFolder + "/" + t.Weapon); }
        }
        var stay = otherFolders.Where(f => !string.IsNullOrEmpty(f)).Select(f => f.Trim('/') + "/").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var folder in targets.Select(t => t.Folder?.Trim('/')).Where(f => f != null).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            // Client/Content/Aki/Character/<kind>/... : never a folder that holds a whole kind
            if (!folder.StartsWith(Aki, StringComparison.OrdinalIgnoreCase) || folder.Count(c => c == '/') < 5 || !Directory.Exists(Disk(exportRoot, folder))) continue;
            // folders of other exported models inside it are theirs, not this one's
            var inside = stay.Where(s => s.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)).ToList();
            if (inside.Any(s => s.Length == folder.Length + 1)) continue;   // two models share the folder: only the listed files
            foreach (var f in Directory.EnumerateFiles(Disk(exportRoot, folder), "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(exportRoot, f).Replace(Path.DirectorySeparatorChar, '/');
                if (Path.GetFileName(f).StartsWith("WW_", StringComparison.OrdinalIgnoreCase) || inside.Any(s => rel.StartsWith(s, StringComparison.OrdinalIgnoreCase))) continue;
                string p = PackageOf(DirOf(rel), Path.GetFileName(f));
                theirs.Add(p); owned.Add(p);
            }
        }
        theirs.RemoveWhere(p => !p.StartsWith(Aki, StringComparison.OrdinalIgnoreCase) || p.StartsWith(Aki + "UI/", StringComparison.OrdinalIgnoreCase));

        // ---- their files on disk
        var files = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var fileSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in theirs.Select(DirOf).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancel.ThrowIfCancellationRequested();
            if (!Directory.Exists(Disk(exportRoot, dir))) continue;
            foreach (var f in Directory.EnumerateFiles(Disk(exportRoot, dir)))
            {
                string name = Path.GetFileName(f), p = PackageOf(dir, name);
                if (name.StartsWith("WW_", StringComparison.OrdinalIgnoreCase)) continue;
                for (string t; !theirs.Contains(p) && (t = Variant.Replace(p, "")) != p && !t.EndsWith('/'); ) p = t;
                if (!theirs.Contains(p)) continue;
                (files.TryGetValue(p, out var l) ? l : files[p] = new List<string>()).Add(f);
                fileSet.Add(f);
            }
        }

        // ---- what stays, and what that needs in turn
        var kept = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var queue = new ConcurrentQueue<string>();
        void Keep(string p, string by) { if (files.ContainsKey(p) && kept.TryAdd(p, by)) queue.Enqueue(p); }
        void Needs(string text, string by) { foreach (var p in References(text)) Keep(p, by); }

        foreach (var r in plan.Others)
            foreach (var p in r.Used)
            {
                Keep(p, Path.GetFileName(r.Path));
                if (owned.Contains(p) && files.ContainsKey(p) && r.Mode != "shared")
                    (plan.Heirs.TryGetValue(p, out var h) ? h : plan.Heirs[p] = new HashSet<string>()).Add(r.Path);
            }
        foreach (var p in files.Keys) if (!owned.Contains(p)) Keep(p, "there before");   // there before them and not recorded: whose it is cannot be told
        foreach (var list in lists.Where(l => l != null && File.Exists(l)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            JToken doc;
            try { doc = JToken.Parse(File.ReadAllText(list, Encoding.UTF8)); } catch (Exception e) when (e is JsonException or IOException) { continue; }
            var named = Strings(doc).Select(s => s.Trim('/')).Where(s => s.StartsWith(Aki, StringComparison.OrdinalIgnoreCase)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var p in files.Keys)
                if (named.Contains(p)) Keep(p, Path.GetFileName(list));
                else
                    for (string d = DirOf(p); d.Length > Aki.Length; d = DirOf(d))   // a folder the list exports whole
                        if (named.Contains(d)) { Keep(p, Path.GetFileName(list)); break; }
        }

        // the references of every file that is not theirs; an export with a complete record has them in it already
        var recorded = plan.Others.Where(r => r.Complete).SelectMany(r => r.Used).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var notifies = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // their animations' events, needed only while they stay
        string aki = Disk(exportRoot, Aki.TrimEnd('/'));
        if (files.Count > 0 && Directory.Exists(aki))
            Directory.EnumerateFiles(aki, "*.json", SearchOption.AllDirectories).AsParallel()
                .WithDegreeOfParallelism(Math.Clamp(Environment.ProcessorCount / 2, 1, 8)).WithCancellation(cancel).ForAll(f =>
                {
                    string name = Path.GetFileName(f);
                    if (fileSet.Contains(f) || Lists.Contains(name)) return;
                    if (name.Equals(NotifiesStore.FolderFile, StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (var (package, text) in Animations(f))
                            if (files.ContainsKey(package)) notifies[package] = text; else Needs(text, package);
                        return;
                    }
                    string dir = Path.GetRelativePath(exportRoot, Path.GetDirectoryName(f)!).Replace(Path.DirectorySeparatorChar, '/');
                    if (recorded.Contains(PackageOf(dir, name))) return;
                    foreach (var part in Parts(f)) Needs(part, dir + "/" + name);
                });
        while (queue.TryDequeue(out var p))
        {
            cancel.ThrowIfCancellationRequested();
            foreach (var f in files[p].Where(f => f.EndsWith(".json", StringComparison.OrdinalIgnoreCase))) Needs(Text(f), p);
            if (notifies.TryGetValue(p, out var text)) Needs(text, p);
        }

        foreach (var (p, l) in files)
        {
            if (kept.ContainsKey(p)) { plan.Kept += l.Count; continue; }
            plan.Packages.Add(p);
            foreach (var f in l) { plan.Files.Add(f); try { plan.Bytes += new FileInfo(f).Length; } catch (IOException) { } }
        }
        plan.KeptFor = new(kept, StringComparer.OrdinalIgnoreCase);
        foreach (var gone in plan.Heirs.Keys.Where(plan.Packages.Contains).ToList()) plan.Heirs.Remove(gone);
        return plan;
    }

    /// <summary>Removes the plan's files with `remove` (a list of files and of folders that go whole), then their rows in the
    /// indexes. When files are left (one is open in another program, or the user stopped it), the model stays recorded as
    /// exported, so it can be removed again.</summary>
    public static Result Apply(Plan plan, Action<IReadOnlyList<string>> remove, Action<string> log = null)
    {
        string root = plan.Root, aki = Disk(root, Aki.TrimEnd('/'));
        // animation event files that lose every entry go with the animations
        var emptied = new List<string>(); var trimmed = new List<(string File, List<string> Gone)>();
        foreach (var dir in plan.Packages.Select(DirOf).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string f = Path.Combine(Disk(root, dir), NotifiesStore.FolderFile);
            if (!File.Exists(f)) continue;
            var all = Animations(f).Select(a => a.Package).ToList();
            var gone = all.Where(plan.Packages.Contains).ToList();
            if (gone.Count == 0) continue;
            if (gone.Count == all.Count) emptied.Add(f); else trimmed.Add((f, gone));
        }
        var files = plan.Files.Concat(emptied).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (files.Count > 0) remove(Whole(files, aki));
        int left = files.Count(File.Exists);
        log?.Invoke($"remove: {string.Join(", ", plan.Targets.Select(t => t.Key))}: {files.Count - left} files removed, {plan.Kept} stay" + (left > 0 ? $", {left} could not be removed" : ""));
        foreach (var dir in files.Select(Path.GetDirectoryName).Distinct(StringComparer.OrdinalIgnoreCase)) DropEmpty(dir, aki);
        foreach (var (f, gone) in trimmed) Drop(f, "animations", gone.Where(p => !File.Exists(Disk(root, p) + ".ueanim")));
        if (left > 0) return new Result(false, left);

        // what they wrote and another export needs is that export's now
        foreach (var r in plan.Others)
        {
            var more = plan.Heirs.Where(h => h.Value.Contains(r.Path)).Select(h => h.Key).Where(p => !r.Written.Contains(p)).ToList();
            if (more.Count == 0) continue;
            r.Written.UnionWith(more);
            // an older manifest lists only its last run: it keeps saying so
            if (r.Complete) r.Save(); else SaveOlder(r, more);
        }
        Drop(Disk(root, Outputs.BlueprintIndex), "blueprints", plan.Packages);
        Catalog.ForgetExports(root, plan.Targets.Select(t => t.Key).ToList());
        ChainPhysics.Forget(root, plan.Packages);
        var records = plan.Records.Select(r => r.Path).Where(File.Exists).ToList();
        if (records.Count > 0) remove(records);
        return new Result(true, 0);
    }

    /// <summary>In a manifest without the "packages" field, the files these packages came with count as written by it.</summary>
    static void SaveOlder(ExportRecord r, List<string> packages)
    {
        var doc = JObject.Parse(File.ReadAllText(r.Path, Encoding.UTF8));
        var more = packages.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var e in (doc["exported"] as JArray ?? new JArray()).OfType<JObject>().Where(e => more.Contains((string)e["package"] ?? "")))
            e["files"] = new JArray((e["files"] as JArray ?? new JArray()).Select(f => ((string)f).Replace(" (already present)", "")));
        AtomicFile.WriteAllText(r.Path, doc.ToString(Formatting.None));
    }

    /// <summary>The files, with every folder that goes whole in place of its files: the Recycle Bin then shows a few items.</summary>
    static List<string> Whole(HashSet<string> files, string top)
    {
        var whole = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool All(string dir) => whole.TryGetValue(dir, out var w) ? w
            : whole[dir] = Directory.EnumerateFiles(dir).All(files.Contains) && Directory.EnumerateDirectories(dir).All(All);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files)
        {
            string path = f;
            for (string d = Path.GetDirectoryName(f); d.Length > top.Length && All(d); d = Path.GetDirectoryName(d)) path = d;
            paths.Add(path);
        }
        return paths.ToList();
    }

    static void DropEmpty(string dir, string top)
    {
        try
        {
            for (; dir != null && dir.Length > top.Length; dir = Path.GetDirectoryName(dir))
                if (Directory.Exists(dir))
                {
                    if (Directory.EnumerateFileSystemEntries(dir).Any()) return;
                    Directory.Delete(dir);
                }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Takes rows out of one of the indexes.</summary>
    static void Drop(string path, string field, IEnumerable<string> rows)
    {
        if (!File.Exists(path)) return;
        JObject doc;
        try { doc = JObject.Parse(File.ReadAllText(path, Encoding.UTF8)); } catch (JsonException) { return; }
        if (doc[field] is not JObject list) return;
        var gone = rows.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var found = list.Properties().Where(p => gone.Contains(p.Name)).ToList();
        if (found.Count == 0) return;
        foreach (var p in found) p.Remove();
        AtomicFile.WriteAllText(path, doc.ToString(Formatting.Indented));
    }

    static List<(string Package, string Text)> Animations(string file)
    {
        try
        {
            return JObject.Parse(File.ReadAllText(file, Encoding.UTF8))["animations"] is JObject a
                ? a.Properties().Select(p => (p.Name, p.Value.ToString(Formatting.None))).ToList() : new();
        }
        catch (Exception e) when (e is IOException or JsonException) { return new(); }
    }

    /// <summary>A file's text; a large one (a map) in pieces, cut between two names.</summary>
    static IEnumerable<string> Parts(string file)
    {
        const int size = 8 << 20;
        if (new FileInfo(file).Length <= size) { yield return Text(file); yield break; }
        using var reader = new StreamReader(file, Encoding.UTF8);
        var buffer = new char[size];
        int kept = 0;
        for (int n; (n = reader.ReadBlock(buffer, kept, size - kept)) > 0; )
        {
            int length = kept + n, cut = length;
            if (length == size)
            {
                while (cut > 0 && buffer[cut - 1] != '"') cut--;
                if (cut == 0) cut = length;
            }
            yield return new string(buffer, 0, cut);
            kept = length - cut;
            Array.Copy(buffer, cut, buffer, 0, kept);
        }
        if (kept > 0) yield return new string(buffer, 0, kept);
    }

    static string Text(string file)
    {
        try { return File.ReadAllText(file, Encoding.UTF8); } catch (IOException) { return ""; }
    }

    static IEnumerable<string> Strings(JToken t) => t switch
    {
        JObject o => o.Properties().SelectMany(p => Strings(p.Value).Prepend(p.Name)),
        JArray a => a.SelectMany(Strings),
        JValue { Type: JTokenType.String } v => new[] { (string)v },
        _ => Array.Empty<string>(),
    };

    /// <summary>The packages a file names: /Game/Aki/..., Client/Content/Aki/... or Aki/... up to the object's dot.</summary>
    static IEnumerable<string> References(string text)
    {
        for (int i = 0; (i = text.IndexOf("Aki/", i, StringComparison.Ordinal)) >= 0; )
        {
            int start = i + 4, end = start;
            while (end < text.Length && text[end] is not ('.' or '"' or '\'' or '\\' or ',' or ':' or ')' or ' ' or '\n' or '\r')) end++;
            i = end;
            if (end > start) yield return Aki + text.Substring(start, end - start);
        }
    }

    // ---------------------------------------------------------------- the Recycle Bin

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct FileOperation
    {
        public IntPtr Window;
        public uint What;
        public string From, To;
        public ushort Flags;
        [MarshalAs(UnmanagedType.Bool)] public bool Aborted;
        public IntPtr Names;
        public string Title;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BinInfo { public int Size; public long Bytes, Items; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHFileOperationW(ref FileOperation op);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHQueryRecycleBinW(string root, ref BinInfo info);

    /// <summary>Does this folder's drive have a Recycle Bin? Network drives and most memory sticks have none.</summary>
    public static bool HasRecycleBin(string folder)
    {
        try
        {
            string drive = Path.GetPathRoot(Path.GetFullPath(folder));
            var info = new BinInfo { Size = Marshal.SizeOf<BinInfo>() };
            return drive is { Length: 3 } && new DriveInfo(drive).DriveType == DriveType.Fixed && SHQueryRecycleBinW(drive, ref info) == 0;
        }
        catch (Exception) { return false; }
    }

    /// <summary>Moves files and folders into the Recycle Bin. Windows asks first when they do not fit into it.</summary>
    public static void Recycle(IReadOnlyList<string> paths)
    {
        const int longest = 259;   // the shell takes no longer path; what is left is reported
        paths = paths.Where(p => p.Length <= longest).ToList();
        if (paths.Count == 0) return;
        // the shell wants a thread of its own kind
        var t = new Thread(() =>
        {
            var op = new FileOperation
            {
                What = 3 /* delete */, From = string.Join('\0', paths) + "\0\0",
                Flags = 0x0040 /* allow undo */ | 0x0010 /* no confirmation */ | 0x0004 /* silent */ | 0x0400 /* no error window */ | 0x4000 /* warn before deleting for good */,
            };
            SHFileOperationW(ref op);
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
    }
}
