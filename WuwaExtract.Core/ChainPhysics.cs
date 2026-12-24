using System.Text;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Objects.UObject;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>Chain physics (hair, tails, cloth, ribbons) of the models that are not playable characters: monsters, NPCs, weapons, props.
/// Their settings are the KawaiiPhysics nodes of an anim blueprint, and that blueprint is often not beside the model: a shared one of
/// the weapon kind, the playable character's for its copy as a monster. What ties the two together is the skeleton, so every anim
/// blueprint of the game with such a node is looked up once and kept by the skeleton it is made for.
/// Client/Content/Aki/WW_Physics.json says for each exported model which blueprints it uses; an empty list = the game has none.</summary>
public static class ChainPhysics
{
    public const string FileName = "Client/Content/Aki/WW_Physics.json";

    const string Node = "AnimGraphNode_KawaiiPhysics";
    static readonly byte[] NodeName = Encoding.ASCII.GetBytes("KawaiiPhysics");

    // the role screen's, a cutscene's and a sequence's blueprints hold other values than the ones used in play
    static readonly string[] NotInPlay = { "ABP_Team_", "ABP_Performance_", "ABP_Seq_" };

    static readonly object TableLock = new();
    static (IFileProvider prov, Dictionary<string, List<string>> bySkeleton) table;

    /// <summary>The models this is for. A playable character's own files are found beside its model (ChainExtractor.RunPhysics).</summary>
    public static bool IsFor(string mesh) => !mesh.Contains("/Character/Role/", StringComparison.OrdinalIgnoreCase);

    /// <summary>The anim blueprints that hold a model's chain physics, the best first: beside the model, then a character's as an NPC,
    /// then as played, then the others.</summary>
    public static List<string> Blueprints(IFileProvider prov, string mesh, string skeleton, CancellationToken cancel = default)
    {
        if (skeleton == null || !BySkeleton(prov, cancel).TryGetValue(skeleton, out var found)) return new List<string>();
        int model = mesh.IndexOf("/Model/", StringComparison.OrdinalIgnoreCase);
        string own = model < 0 ? FolderOf(mesh) : mesh.Substring(0, model);
        int Place(string abp) =>
            FolderOf(abp).Equals(own, StringComparison.OrdinalIgnoreCase) ? 0
            : abp.EndsWith("_NPC", StringComparison.OrdinalIgnoreCase) && abp.Contains("/NPC/RoleNPC/", StringComparison.OrdinalIgnoreCase) ? 1
            : abp.EndsWith("_PC", StringComparison.OrdinalIgnoreCase) ? 2 : 3;
        return found.OrderBy(Place).ThenBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The curves the physics nodes of an anim blueprint name.</summary>
    public static List<string> Curves(JArray exports) =>
        exports.OfType<JObject>().Select(o => o["Properties"]).OfType<JObject>().SelectMany(p => p.Properties())
            .Where(p => p.Name.StartsWith(Node, StringComparison.Ordinal) && p.Value is JObject)
            .SelectMany(p => ((JObject)p.Value).Descendants().OfType<JObject>())
            .Where(r => ((string)(r["ObjectName"] as JValue) ?? "").StartsWith("CurveFloat'", StringComparison.Ordinal))
            .Select(r => Rules.Normalize((string)r["ObjectPath"] ?? "", out _)).Where(c => c != null)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    static string FolderOf(string package) => package.Substring(0, package.LastIndexOf('/'));

    /// <summary>Skeleton package -> the anim blueprints made for it that have a physics node. Read once per opened game.</summary>
    public static IReadOnlyDictionary<string, List<string>> BySkeleton(IFileProvider prov, CancellationToken cancel = default)
    {
        lock (TableLock)
        {
            if (ReferenceEquals(table.prov, prov)) return table.bySkeleton;
            var files = prov.Files.Keys.Where(k => k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase)
                && k.AsSpan(k.LastIndexOf('/') + 1).StartsWith("ABP_", StringComparison.OrdinalIgnoreCase)
                && !NotInPlay.Any(n => k.AsSpan(k.LastIndexOf('/') + 1).StartsWith(n, StringComparison.OrdinalIgnoreCase)))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();   // a file can be in several archives
            var found = new System.Collections.Concurrent.ConcurrentBag<(string skeleton, string abp)>();
            Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = ChainExtractor.BatchThreads, CancellationToken = cancel }, f =>
            {
                try
                {
                    // the names a package uses stand in its first file: most blueprints are ruled out without being opened
                    if (!prov.TryGetGameFile(f, out var gf) || gf.Read().AsSpan().IndexOf(NodeName) < 0) return;
                    var package = prov.LoadPackage(gf);
                    string abp = f.Substring(0, f.Length - ".uasset".Length), name = abp.Substring(abp.LastIndexOf('/') + 1) + "_C";
                    var defaults = package.GetExportOrNull("Default__" + name, StringComparison.OrdinalIgnoreCase);
                    if (defaults == null || !defaults.Properties.Any(p => p.Name.Text.StartsWith(Node, StringComparison.Ordinal))) return;
                    var skeleton = package.GetExportOrNull(name, StringComparison.OrdinalIgnoreCase)?.GetOrDefault<FPackageIndex>("TargetSkeleton")?.ResolvedObject?.GetPathName();
                    if (skeleton != null && Rules.Normalize(skeleton, out _) is { } s) found.Add((s, abp));
                }
                catch (Exception e) when (e is not OperationCanceledException) { }   // a blueprint that does not read has no physics to give
            });
            table = (prov, found.GroupBy(x => x.skeleton, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Select(x => x.abp).ToList(), StringComparer.OrdinalIgnoreCase));
            return table.bySkeleton;
        }
    }

    /// <summary>Adds models to WW_Physics.json (a model exported again replaces its row; the others stay).</summary>
    public static void Record(string exportRoot, IReadOnlyDictionary<string, List<string>> models) => Change(exportRoot, rows =>
    {
        bool changed = false;
        foreach (var (mesh, abps) in models)
        {
            var row = new JArray(abps);
            if (rows[mesh] is { } before && JToken.DeepEquals(before, row)) continue;
            rows[mesh] = row; changed = true;
        }
        return changed;
    }, true);

    /// <summary>Takes models out of WW_Physics.json (their files were removed).</summary>
    public static void Forget(string exportRoot, HashSet<string> packages) => Change(exportRoot, rows =>
    {
        var gone = rows.Properties().Where(r => packages.Contains(r.Name)).ToList();
        foreach (var row in gone) row.Remove();
        return gone.Count > 0;
    }, false);

    // the Studio and the command-line exporter may both write it: one at a time, the file replaced whole
    static void Change(string exportRoot, Func<JObject, bool> change, bool make)
    {
        string path = Path.Combine(exportRoot, FileName.Replace('/', Path.DirectorySeparatorChar));
        if (!make && !File.Exists(path)) return;
        using var turn = new Mutex(false, @"Local\WuwaExtract.WW_Physics." + Convert.ToHexString(
            System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToLowerInvariant()))));
        bool held = false;
        try { held = turn.WaitOne(TimeSpan.FromSeconds(30)); } catch (AbandonedMutexException) { held = true; }
        try
        {
            JObject doc = null;
            try { if (File.Exists(path)) doc = JObject.Parse(File.ReadAllText(path, Encoding.UTF8)); }
            catch (JsonException) { try { File.Copy(path, path + ".bad", true); } catch (IOException) { } }
            doc ??= new JObject { ["format"] = "wuwa.physics", ["version"] = 1, ["models"] = new JObject() };
            if (doc["models"] is not JObject rows) doc["models"] = rows = new JObject();
            if (!change(rows)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            AtomicFile.WriteAllText(path, doc.ToString(Formatting.Indented) + "\n", new UTF8Encoding(false));
        }
        finally { if (held) turn.ReleaseMutex(); }
    }
}
