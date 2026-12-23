using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Animation;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>The notifies files without animation JSONs on disk: the entries are built
/// by Notifies.ReadAnimation from the packages in the paks, serialised in memory as the JSON export writes them (see
/// PakLoader), and merged into &lt;the clip's folder&gt;/WW_Notifies.json (one file per animation folder, the folder's own clips).
///   - MergeIntoFolders: entries keyed by package; a new entry replaces the old one, the folder's others are kept;
///     written to a temporary file beside it and swapped in, so a reader never sees half a file.
///   - The old root notifies.json is not written any more (the add-on reads it as a fallback).
///   - ForExported: after an export, the animations whose .ueanim it wrote.
///   - Rebuild: every .ueanim already in the export (WuWa -> Rebuild Notifies in the fork, --rebuild-notifies in the CLI).
/// Referenced packages (effect groups for timing, a montage's segment sequences) are read from the paks too, never from
/// disk, so an entry does not depend on what else was exported. No console I/O.</summary>
public static class NotifiesStore
{
    public const string SequenceFolder = "Client/Content/Aki/Sequence/";

    // ------------------------------------------------------------------ loading

    /// <summary>package -> its export array from the paks (null when not there). Non-animation packages (effect groups,
    /// read by many clips) are cached; animations are not (each is read about once).
    /// An animation export (AnimSequence / AnimMontage / AnimComposite) is written with Type, Name and Properties only,
    /// as UObject.WriteJson writes them; what it leaves out (CompressedCurveData, CompressedDataStructure, Flags, Class,
    /// Outer...) is not read by Notifies.ReadAnimation, and CompressedCurveData alone is up to 43 MB per clip. Every other
    /// export (the notify objects) is serialised whole, as the JSON export does.</summary>
    public sealed class PakLoader
    {
        readonly IFileProvider prov;
        readonly ConcurrentDictionary<string, JArray> cache = new(StringComparer.OrdinalIgnoreCase);
        public PakLoader(IFileProvider prov) => this.prov = prov;
        /// <summary>package -> why it gave null: "not in the paks" or the load / serialisation error.</summary>
        public readonly ConcurrentDictionary<string, string> Errors = new(StringComparer.OrdinalIgnoreCase);

        public JArray Load(string pkg)
        {
            if (string.IsNullOrEmpty(pkg)) return null;
            if (cache.TryGetValue(pkg, out var hit)) return hit;
            JArray a; bool anim = false;
            try
            {
                if (!prov.TryGetGameFile(pkg, out var gf) && !prov.TryGetGameFile(pkg + ".uasset", out gf)) { a = null; Errors[pkg] = "not in the paks"; }
                else
                {
                    var exports = prov.LoadPackage(gf).GetExports().ToList();
                    anim = exports.Any(e => e is UAnimSequenceBase);
                    a = JArray.Parse(Serialize(exports));
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception x) { a = null; Errors[pkg] = x.GetType().Name + ": " + x.Message; }
            if (!anim) cache[pkg] = a;
            return a;
        }

        /// <summary>The same from an exported package JSON, without the animation's packed curve data.</summary>
        public static JArray ReadExport(string path)
        {
            using var sr = new StreamReader(path, Encoding.UTF8);
            using var jr = new JsonTextReader(sr);
            var all = new JArray();
            if (!jr.Read() || jr.TokenType != JsonToken.StartArray) throw new JsonReaderException("not a list of exports: " + path);
            while (jr.Read() && jr.TokenType != JsonToken.EndArray)
            {
                if (jr.TokenType != JsonToken.StartObject) { all.Add(JToken.ReadFrom(jr)); continue; }
                var o = new JObject();
                while (jr.Read() && jr.TokenType == JsonToken.PropertyName)
                {
                    string name = (string)jr.Value;
                    jr.Read();
                    if (name is "CompressedCurveData" or "CompressedDataStructure") jr.Skip();
                    else o[name] = JToken.ReadFrom(jr);
                }
                all.Add(o);
            }
            return all;
        }

        static string Serialize(List<UObject> exports)
        {
            var ser = JsonSerializer.CreateDefault();
            var sb = new StringBuilder();
            using (var sw = new StringWriter(sb, System.Globalization.CultureInfo.InvariantCulture))
            using (var w = new JsonTextWriter(sw))
            {
                w.WriteStartArray();
                foreach (var e in exports)
                {
                    if (e is not UAnimSequenceBase) { ser.Serialize(w, e); continue; }
                    w.WriteStartObject();
                    w.WritePropertyName("Type"); w.WriteValue(e.ExportType);
                    w.WritePropertyName("Name"); w.WriteValue(e.Name);
                    if (e.Properties.Count > 0)
                    {
                        w.WritePropertyName("Properties");
                        w.WriteStartObject();
                        foreach (var property in e.Properties)
                        {
                            w.WritePropertyName(property.ArrayIndex > 0 ? $"{property.Name.Text}[{property.ArrayIndex}]" : property.Name.Text);
                            ser.Serialize(w, property.Tag);
                        }
                        w.WriteEndObject();
                    }
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }
            return sb.ToString();
        }
    }

    /// <summary>One animation's entry (from / role first, as Notifies.Build writes it), or null when the package is not
    /// in the paks or is not an animation.</summary>
    public static JObject Entry(string pkg, Func<string, JArray> load, string from = "<root>", string role = "root")
    {
        var exports = load(pkg);
        if (exports == null || !exports.OfType<JObject>().Any(o => Notifies.IsAnimation((string)o["Type"]))) return null;
        var e = Notifies.ReadAnimation(pkg, exports, load);
        e.AddFirst(new JProperty("role", role));
        e.AddFirst(new JProperty("from", from));
        return e;
    }

    // ------------------------------------------------------------------ the file

    public static string PathIn(string exportRoot) => Path.Combine(exportRoot, Notifies.FileName);

    /// <summary>Merges entries into the file at path (replace by package in place, keep the rest, append the new ones) and
    /// writes it atomically. The old file is streamed, not loaded. keepRole: an entry that is already in the file keeps its
    /// from / role (a montage segment or follow clip stays one when the catch-up rebuilds it as a plain clip).
    /// Returns the number of animations in the file.</summary>
    public static int Merge(string path, IEnumerable<KeyValuePair<string, JObject>> entries, string gameVersion, string tool, bool keepRole = false)
    {
        var map = new Dictionary<string, Func<JObject>>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        foreach (var (pkg, e) in entries)
        {
            if (e == null) continue;
            if (!map.ContainsKey(pkg)) order.Add(pkg);
            var v = e; map[pkg] = () => v;
        }
        return MergeLazy(path, map, order, gameVersion, tool, keepRole);
    }

    /// <summary>Every merge in this process takes it (catch-up, the export hook, the chain export): read, merge, write is one step.</summary>
    static readonly object MergeLock = new();

    static int MergeLazy(string path, Dictionary<string, Func<JObject>> map, List<string> order, string gameVersion, string tool, bool keepRole)
    {
        lock (MergeLock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
            string tmp = path + ".tmp";
            int count = 0;
            var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            using (var sw = new StreamWriter(fs, new UTF8Encoding(false)))
            using (var jw = new JsonTextWriter(sw) { Formatting = Formatting.Indented })
            {
                jw.WriteStartObject();
                void Prop(string k, object v) { jw.WritePropertyName(k); jw.WriteValue(v); }
                Prop("format", Notifies.Format); Prop("version", Notifies.Version); Prop("tool", tool);
                Prop("game_version", gameVersion);
                Prop("generated", DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
                Prop("units", Notifies.Units);
                jw.WritePropertyName("animations");
                jw.WriteStartObject();
                void Put(string pkg, JObject old)
                {
                    var e = map[pkg]();
                    if (keepRole && old != null)
                    {
                        e["from"] = old["from"]?.DeepClone() ?? e["from"];
                        e["role"] = old["role"]?.DeepClone() ?? e["role"];
                    }
                    jw.WritePropertyName(pkg);
                    e.WriteTo(jw);
                    written.Add(pkg); count++;
                }
                // the old file, streamed: kept entries copied, replaced ones written in their place
                if (File.Exists(path))
                {
                    try
                    {
                        using var sr = new StreamReader(path, Encoding.UTF8);
                        using var jr = new JsonTextReader(sr) { DateParseHandling = DateParseHandling.None, FloatParseHandling = FloatParseHandling.Double };
                        if (SeekAnimations(jr))
                        {
                            while (jr.Read() && jr.TokenType == JsonToken.PropertyName)
                            {
                                string pkg = (string)jr.Value;
                                jr.Read();
                                if (written.Contains(pkg)) { jr.Skip(); continue; }
                                if (map.ContainsKey(pkg))
                                {
                                    JObject old = null;
                                    if (keepRole) old = JObject.Load(jr); else jr.Skip();
                                    Put(pkg, old);
                                }
                                else { jw.WritePropertyName(pkg); jw.WriteToken(jr); written.Add(pkg); count++; }
                            }
                        }
                    }
                    catch (JsonException) { /* unreadable or cut short: what was copied stays, the rest is written below */ }
                    catch (IOException) { }
                }
                foreach (var pkg in order)
                    if (!written.Contains(pkg)) Put(pkg, null);
                jw.WriteEndObject();
                jw.WriteEndObject();
            }
            for (int attempt = 0; ; attempt++)
            {
                try { File.Move(tmp, path, true); break; }
                catch (Exception e) when ((e is IOException || e is UnauthorizedAccessException) && attempt < 50) { Thread.Sleep(200); }
            }
            return count;
        }
    }

    /// <summary>Reads the header up to the start of "animations"; false when the file is another format / version.</summary>
    static bool SeekAnimations(JsonTextReader jr)
    {
        if (!jr.Read() || jr.TokenType != JsonToken.StartObject) return false;
        string format = null; long? version = null;
        while (jr.Read() && jr.TokenType == JsonToken.PropertyName)
        {
            string k = (string)jr.Value;
            jr.Read();
            if (k == "animations")
                return format == Notifies.Format && version == Notifies.Version && jr.TokenType == JsonToken.StartObject;
            if (k == "format") format = jr.Value as string;
            else if (k == "version") version = jr.Value is long l ? l : null;
            else jr.Skip();
        }
        return false;
    }

    // ------------------------------------------------------------------ .ueanim files -> packages

    static readonly Regex SeqSuffix = new(@"_SEQ\d+$", RegexOptions.IgnoreCase);

    /// <summary>The animation packages of .ueanim files under exportRoot: the path without extension, with a montage's
    /// "&lt;AM&gt;_SEQn" segment files folded onto &lt;AM&gt; when &lt;AM&gt;.ueanim is beside them. Distinct, in file order.</summary>
    public static List<string> PackagesOf(string exportRoot, IEnumerable<string> ueanimFiles)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        string root = Path.GetFullPath(exportRoot);
        foreach (var f in ueanimFiles)
        {
            string full = Path.GetFullPath(f);
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
            string noExt = full.Substring(0, full.Length - Path.GetExtension(full).Length);
            if (SeqSuffix.IsMatch(noExt))
            {
                string baseFile = SeqSuffix.Replace(noExt, "");
                if (File.Exists(baseFile + ".ueanim")) noExt = baseFile;
            }
            string pkg = Path.GetRelativePath(root, noExt).Replace(Path.DirectorySeparatorChar, '/');
            if (!pkg.StartsWith("Client/", StringComparison.OrdinalIgnoreCase) && !pkg.StartsWith("Engine/", StringComparison.OrdinalIgnoreCase)) continue;
            if (seen.Add(pkg)) list.Add(pkg);
        }
        return list;
    }

    /// <summary>package -> (from, role) of the old root notifies.json, streamed (empty when there is none).</summary>
    static Dictionary<string, (string from, string role)> RolesOfRootFile(string path)
    {
        var d = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path)) return d;
        try
        {
            using var sr = new StreamReader(path, Encoding.UTF8);
            using var jr = new JsonTextReader(sr) { DateParseHandling = DateParseHandling.None };
            if (!SeekAnimations(jr)) return d;
            while (jr.Read() && jr.TokenType == JsonToken.PropertyName)
            {
                string pkg = (string)jr.Value;
                jr.Read();
                string from = null, role = null;
                int depth = jr.Depth;
                while (jr.Read() && jr.Depth > depth)
                {
                    if (jr.TokenType != JsonToken.PropertyName || jr.Depth != depth + 1) continue;
                    string k = (string)jr.Value;
                    if (k == "from") from = jr.ReadAsString();
                    else if (k == "role") role = jr.ReadAsString();
                    else { jr.Read(); jr.Skip(); }
                }
                if (from != null && role != null) d[pkg] = (from, role);
            }
        }
        catch (JsonException) { }
        catch (IOException) { }
        return d;
    }

    static JObject Parse(string json)
    {
        using var jr = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None, FloatParseHandling = FloatParseHandling.Double };
        return JObject.Load(jr);
    }

    // ------------------------------------------------------------------ per-folder files

    /// <summary>The notifies file of one animation folder: the entries of the clips
    /// in that folder only, not its subfolders.</summary>
    public const string FolderFile = "WW_Notifies.json";

    /// <summary>"Client/Content/Aki/.../CommonAnim/AM_X" -> "Client/Content/Aki/.../CommonAnim"</summary>
    public static string FolderOf(string pkg) { int k = pkg.LastIndexOf('/'); return k < 0 ? "" : pkg.Substring(0, k); }

    public static string FileFor(string exportRoot, string pkg) =>
        Path.Combine(exportRoot, FolderOf(pkg).Replace('/', Path.DirectorySeparatorChar), FolderFile);

    public sealed class WriteStats
    {
        public int Files, Entries;
        public long Bytes, LargestBytes;
        public string LargestPath;
    }

    /// <summary>Merges entries into their folders' WW_Notifies.json (replace by package, keep the folder's other
    /// entries; each file written to a temporary file and swapped in). get is called once per entry, when its folder is
    /// written. keepRole: an entry already in its file keeps from / role.</summary>
    public static WriteStats MergeIntoFolders(string exportRoot, IReadOnlyList<string> order, Func<string, JObject> get, string gameVersion, string tool,
                                             bool keepRole = false, Action<int, int, string> progress = null)
    {
        var st = new WriteStats();
        var folders = order.GroupBy(FolderOf, StringComparer.OrdinalIgnoreCase).ToList();
        int i = 0;
        foreach (var g in folders)
        {
            var list = g.ToList();
            var map = list.ToDictionary(p => p, p => (Func<JObject>)(() => get(p)), StringComparer.OrdinalIgnoreCase);
            string path = FileFor(exportRoot, list[0]);
            st.Entries += MergeLazy(path, map, list, gameVersion, tool, keepRole);
            long len = new FileInfo(path).Length;
            st.Files++; st.Bytes += len;
            if (len > st.LargestBytes) { st.LargestBytes = len; st.LargestPath = path; }
            progress?.Invoke(++i, folders.Count, "writing " + Path.GetRelativePath(exportRoot, path));
        }
        return st;
    }

    /// <summary>Entries already built (the chain export's NotifiesDocument) into their folders' files.</summary>
    public static WriteStats MergeIntoFolders(string exportRoot, IEnumerable<KeyValuePair<string, JObject>> entries, string gameVersion, string tool, bool keepRole = false)
    {
        var d = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        foreach (var (k, v) in entries) { if (v == null) continue; if (!d.ContainsKey(k)) order.Add(k); d[k] = v; }
        return MergeIntoFolders(exportRoot, order, k => d[k], gameVersion, tool, keepRole);
    }

    // ------------------------------------------------------------------ runs

    /// <summary>TargetRoot: write the folder files under this root instead of the export root (testing).</summary>
    public sealed record Options(bool IncludeSequences = true, int Limit = 0, string Only = null, int Threads = 0, string TargetRoot = null);

    public sealed class Result
    {
        public int Found, Built, NotAnimation, Failed, SkippedSequences;
        public bool Cancelled;
        public double Seconds;
        public WriteStats Written = new();
        public readonly List<string> Failures = new();
        /// <summary>.ueanim files whose package is not in the paks (any more) at that path: exported from an older game
        /// version (moved or removed by a patch), or in an archive this provider cannot open. Their old entries are kept.</summary>
        public readonly List<string> NotInPaks = new();
    }

    /// <summary>After an export: the entries of the animations whose .ueanim files it wrote, merged into their folders'
    /// files. Their from / role are kept when the file has them.</summary>
    public static Result ForExported(IFileProvider prov, string exportRoot, IEnumerable<string> ueanimFiles, string gameVersion, string tool,
                                     Action<string> log = null, CancellationToken cancel = default)
    {
        var pkgs = PackagesOf(exportRoot, ueanimFiles);
        return BuildAndMerge(prov, exportRoot, pkgs, new Options(), gameVersion, tool, log, null, cancel);
    }

    /// <summary>The catch-up: every .ueanim under exportRoot (cinematic Sequence clips only with IncludeSequences).</summary>
    public static Result Rebuild(IFileProvider prov, string exportRoot, Options opt, string gameVersion, string tool,
                                 Action<string> log = null, Action<int, int, string> progress = null, CancellationToken cancel = default)
    {
        var files = new List<string>();
        foreach (var top in new[] { "Client", "Engine" })
        {
            string dir = Path.Combine(exportRoot, top);
            if (Directory.Exists(dir)) files.AddRange(Directory.EnumerateFiles(dir, "*.ueanim", SearchOption.AllDirectories));
        }
        var pkgs = PackagesOf(exportRoot, files);
        int seqs = 0;
        if (!opt.IncludeSequences)
        {
            int before = pkgs.Count;
            pkgs = pkgs.Where(p => !p.StartsWith(SequenceFolder, StringComparison.OrdinalIgnoreCase)).ToList();
            seqs = before - pkgs.Count;
        }
        if (opt.Only != null) pkgs = pkgs.Where(p => p.Contains(opt.Only, StringComparison.OrdinalIgnoreCase)).ToList();
        if (opt.Limit > 0) pkgs = pkgs.Take(opt.Limit).ToList();
        log?.Invoke($"notifies: {files.Count:N0} .ueanim files, {pkgs.Count:N0} animations to read" + (seqs > 0 ? $" ({seqs:N0} cinematic Sequence clips left out)" : ""));
        var r = BuildAndMerge(prov, exportRoot, pkgs, opt, gameVersion, tool, log, progress, cancel);
        r.SkippedSequences = seqs;
        return r;
    }

    static Result BuildAndMerge(IFileProvider prov, string exportRoot, List<string> pkgs, Options opt, string gameVersion, string tool,
                                Action<string> log, Action<int, int, string> progress, CancellationToken cancel)
    {
        var sw = Stopwatch.StartNew();
        var r = new Result { Found = pkgs.Count };
        if (pkgs.Count == 0) return r;
        var loader = new PakLoader(prov);
        var built = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // compact JSON: far less memory than a JObject
        var failures = new ConcurrentQueue<string>();
        var gone = new ConcurrentQueue<string>();   // exported from an older game version: no package at that path any more
        int done = 0, notAnim = 0;
        int threads = opt.Threads > 0 ? opt.Threads : Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
        try
        {
            Parallel.ForEach(pkgs, new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = cancel }, pkg =>
            {
                try
                {
                    var e = Entry(pkg, loader.Load);
                    if (e != null) built[pkg] = e.ToString(Formatting.None);
                    else if (loader.Errors.TryGetValue(pkg, out var why))
                    {
                        if (why == "not in the paks") gone.Enqueue(pkg); else failures.Enqueue($"{pkg}: {why}");
                    }
                    else Interlocked.Increment(ref notAnim);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception x) { failures.Enqueue($"{pkg}: {x.GetType().Name}: {x.Message}"); }
                int d = Interlocked.Increment(ref done);
                progress?.Invoke(d, pkgs.Count, pkg);
            });
        }
        catch (OperationCanceledException) { r.Cancelled = true; }
        r.NotAnimation = notAnim;
        r.Failures.AddRange(failures);
        r.Failed = r.Failures.Count;
        r.NotInPaks.AddRange(gone.OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
        // keep the walk order (Parallel finishes out of order)
        var order = pkgs.Where(built.ContainsKey).ToList();
        r.Built = order.Count;
        if (order.Count > 0)
        {
            // from / role: the folder file's (keepRole) wins; else the old root notifies.json's (chain exports wrote
            // montageSegment / follow / referenced there); else "root"
            var seed = RolesOfRootFile(PathIn(exportRoot));
            r.Written = MergeIntoFolders(opt.TargetRoot ?? exportRoot, order, p =>
            {
                var e = Parse(built[p]); built.TryRemove(p, out _);
                if (seed.TryGetValue(p, out var fr)) { e["from"] = fr.from; e["role"] = fr.role; }
                return e;
            }, gameVersion, tool, keepRole: true, progress);
        }
        r.Seconds = sw.Elapsed.TotalSeconds;
        var w = r.Written;
        log?.Invoke($"notifies: {r.Built:N0} entries built, {r.NotInPaks.Count:N0} not in the game files at that path (exported from an older version, or a locked archive), " +
                    $"{r.NotAnimation:N0} not an animation, {r.Failed:N0} failed" +
                    (r.Cancelled ? " (cancelled; the entries built so far were written)" : "") +
                    (r.Built > 0 ? $"; {w.Files:N0} {FolderFile} files ({w.Entries:N0} entries, {w.Bytes / 1048576.0:F0} MB, largest {w.LargestBytes / 1048576.0:F1} MB)" : "") +
                    $", {r.Seconds:F0} s");
        foreach (var f in r.Failures.Take(20)) log?.Invoke("notifies: FAILED " + f);
        foreach (var f in r.NotInPaks.Take(5)) log?.Invoke("notifies: not in the game files: " + f);
        if (r.NotInPaks.Count > 5) log?.Invoke($"notifies: ... and {r.NotInPaks.Count - 5:N0} more not in the game files");
        return r;
    }
}
