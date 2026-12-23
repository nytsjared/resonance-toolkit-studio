using System.Text;
using CUE4Parse.FileProvider;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>Exports a list of packages as their package JSON only (properties format, no textures), each with its material
/// Parent chain up to the master. A list line is a package path (Client/Content/Aki/...,
/// /Game/..., with or without extension) or a bare asset name, which is looked up in the paks (every package of that name).
/// A JSON on disk that is not a package export (FModel's {Textures, Parameters} material summary) is written over; a package
/// JSON already there is kept and its Parent chain still followed.</summary>
public static class PackageExport
{
    public record Result(int Requested, int Written, int Present, int Parents, List<string> NotFound, List<string> Ambiguous,
                         List<string> Errors, string ReportPath);

    static string Local(string exportRoot, string pkg) => Path.Combine(exportRoot, pkg.Replace('/', Path.DirectorySeparatorChar) + ".json");

    /// <summary>The package exports on disk, or null when the file is missing or not a package export (a summary object).</summary>
    static JArray OnDisk(string exportRoot, string pkg)
    {
        string p = Local(exportRoot, pkg);
        if (!File.Exists(p)) return null;
        try
        {
            var text = File.ReadAllText(p, Encoding.UTF8).TrimStart().TrimStart('﻿');
            return text.StartsWith("[") ? JArray.Parse(text) : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The Parent of the package's material export (MaterialInstanceConstant / MaterialInstanceDynamic), as a package path.</summary>
    static string ParentOf(JArray exports, string pkg)
    {
        string leaf = pkg.Substring(pkg.LastIndexOf('/') + 1);
        var mi = exports.OfType<JObject>().FirstOrDefault(o => string.Equals((string)o["Name"], leaf, StringComparison.OrdinalIgnoreCase))
                 ?? exports.OfType<JObject>().FirstOrDefault(o => ((string)o["Type"] ?? "").StartsWith("MaterialInstance", StringComparison.Ordinal));
        var parent = mi?["Properties"]?["Parent"]?["ObjectPath"];
        return parent is JValue v ? Rules.Normalize((string)v, out _) : null;
    }

    /// <summary>FastGeo containers met by a run: a half-read container is counted, not hidden.</summary>
    sealed class FastGeoCount
    {
        public int Containers, Clusters, Hlods;
        public readonly SortedDictionary<string, int> Components = new(StringComparer.Ordinal);
        public readonly HashSet<string> Meshes = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> Errors = new();
    }

    static void CountFastGeo(JArray exports, string pkg, FastGeoCount c)
    {
        foreach (var o in exports.OfType<JObject>().Where(o => (string)o["Type"] is "FastGeoContainer" or "SPFastGeoContainer"))
        {
            c.Containers++;
            if ((string)o["FastGeoError"] is { } err) c.Errors.Add($"{pkg}: {err}");
            foreach (var (list, isHlod) in new[] { (o["ComponentClusters"] as JArray, false), (o["HLODs"] as JArray, true) })
                foreach (var cl in list?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
                {
                    if (isHlod) c.Hlods++; else c.Clusters++;
                    foreach (var p in cl.Properties().Where(p => p.Name.EndsWith("Components") && p.Value is JArray))
                    {
                        var arr = (JArray)p.Value;
                        if (arr.Count == 0) continue;
                        c.Components[p.Name] = c.Components.GetValueOrDefault(p.Name) + arr.Count;
                        foreach (var comp in arr.OfType<JObject>())
                            if ((string)comp.SelectToken("SceneProxyDesc.StaticMeshSceneProxyDesc.StaticMesh.ObjectPath") is { } m) c.Meshes.Add(m);
                    }
                }
        }
    }

    /// <summary>Instanced static mesh components met by a run: a list that could not be read is counted (InstanceError).</summary>
    sealed class InstanceCount
    {
        public int Components, Instances;
        public readonly List<string> Errors = new();
    }

    static void CountInstances(JArray exports, string pkg, InstanceCount c)
    {
        foreach (var o in exports.OfType<JObject>().Where(o => ((string)o["Type"] ?? "").EndsWith("InstancedStaticMeshComponent")))
        {
            c.Components++;
            c.Instances += (o["PerInstanceSMData"] as JArray)?.Count ?? 0;
            if ((string)o["InstanceError"] is { } err) c.Errors.Add($"{pkg}: {o["Name"]}: {err}");
        }
    }

    public static Result Run(IFileProvider prov, string exportRoot, IEnumerable<string> lines, Action<string> log, string gameVersion = null, CancellationToken cancel = default, int maxTexture = 0)
    {
        Directory.CreateDirectory(exportRoot);
        // bare names -> packages (every .uasset of that name)
        Dictionary<string, List<string>> byName = null;
        List<string> Find(string name)
        {
            byName ??= prov.Files.Keys.Where(k => k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase))
                .Select(k => k.Substring(0, k.Length - ".uasset".Length)).Distinct(StringComparer.OrdinalIgnoreCase)
                .GroupBy(k => k.Substring(k.LastIndexOf('/') + 1), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
            return byName.TryGetValue(name, out var l) ? l : new List<string>();
        }
        var roots = new List<string>();
        var notFound = new List<string>();
        var ambiguous = new List<string>();
        foreach (var raw in lines)
        {
            string line = raw.Trim().Trim('`');
            if (line.Length == 0 || line.StartsWith("#")) continue;
            if (line.Contains('/'))
            {
                string pkg = Rules.Normalize(line, out _) ?? line.Trim('/');
                if (pkg.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase)) pkg = pkg.Substring(0, pkg.Length - 7);
                if (prov.TryGetGameFile(pkg, out _)) { roots.Add(pkg); continue; }
                // not at that path any more (removed or moved by an update): reported with the packages of the same name, not
                // exported (a package of the same name elsewhere is usually another asset)
                var same = Find(pkg.Substring(pkg.LastIndexOf('/') + 1));
                notFound.Add(same.Count == 0 ? line : $"{line} (same name elsewhere: {string.Join(", ", same)})");
                continue;
            }
            var hits = Find(line);
            if (hits.Count == 0) notFound.Add(line);
            else
            {
                if (hits.Count > 1) ambiguous.Add($"{line}: {string.Join(", ", hits)}");
                roots.AddRange(hits);
            }
        }
        roots = roots.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        // a list run has no package cap (the walker's default 5,000 cut a 6,211-cell sweep short)
        var ex = new ChainExtractor(prov, new ChainOptions { OutDir = exportRoot, MaxDepth = 0, MaxPackages = int.MaxValue, Log = log, Cancel = cancel, WriteNiagaraTransforms = false, MaxTexture = maxTexture });
        int written = 0, present = 0, parents = 0;
        var errors = new List<string>();
        var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fastGeo = new FastGeoCount();
        var ism = new InstanceCount();
        using var recorded = new Catalog.ExportBatch(exportRoot, gameVersion);   // written once at the end
        foreach (var root in roots)
        {
            string pkg = root;
            bool isParent = false;
            while (pkg != null && done.Add(pkg))
            {
                cancel.ThrowIfCancellationRequested();
                var exports = OnDisk(exportRoot, pkg);
                // a texture whose image is not there yet is exported although its JSON is: with a cap the _max<N>.png, else
                // the .png or (float textures) the .exr; a cube: its equirectangular .exr (written whatever the cap)
                string Abs(string rel) => Path.Combine(exportRoot, rel.Replace('/', Path.DirectorySeparatorChar));
                if (exports != null && exports.OfType<JObject>().Any(o => ((string)o["Type"])?.StartsWith("Texture2D", StringComparison.Ordinal) == true))
                {
                    bool image = maxTexture > 0 ? File.Exists(Abs(pkg + $"_max{maxTexture}.png"))
                                                : File.Exists(Abs(pkg + ".png")) || File.Exists(Abs(pkg + ".exr"));
                    if (!image) exports = null;
                }
                else if (exports != null && exports.OfType<JObject>().Any(o => (string)o["Type"] == "TextureCube") && !File.Exists(Abs(pkg + ".exr")))
                    exports = null;
                if (exports != null) present++;
                else
                {
                    int errs = ex.Errors.Count, miss = ex.Missing.Count;
                    ex.Run(pkg, isParent ? "<parent>" : "<list>");
                    exports = OnDisk(exportRoot, pkg);
                    if (exports == null)
                    {
                        errors.Add(pkg + ": " + (ex.Errors.Count > errs ? ex.Errors[^1].Error : ex.Missing.Count > miss ? ex.Missing[^1].Reason : "not written"));
                        break;
                    }
                    written++;
                    if (isParent) parents++;
                }
                CountFastGeo(exports, pkg, fastGeo);
                CountInstances(exports, pkg, ism);
                pkg = ParentOf(exports, pkg);
                isParent = true;
            }
            recorded.Add(root);
        }
        // report
        var report = new JObject
        {
            ["format"] = "wuwa.package_export", ["version"] = 1, ["game_version"] = gameVersion,
            ["generated"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
            ["requested"] = roots.Count, ["written"] = written, ["already_present"] = present, ["parents_written"] = parents,
            ["not_found"] = new JArray(notFound), ["ambiguous"] = new JArray(ambiguous), ["errors"] = new JArray(errors),
        };
        var limits = ex.Skipped.Where(x => x.Reason.StartsWith("package cap")).Select(x => x.Reference + ": " + x.Reason).ToList();
        if (limits.Count > 0) { report["limits"] = new JArray(limits); log?.Invoke($"package export: LIMIT hit for {limits.Count} packages ({limits[0]})"); }
        if (fastGeo.Containers > 0)
            report["fastgeo"] = new JObject
            {
                ["containers"] = fastGeo.Containers, ["with_error"] = fastGeo.Errors.Count,
                ["clusters"] = fastGeo.Clusters, ["hlods"] = fastGeo.Hlods,
                ["components"] = JObject.FromObject(fastGeo.Components), ["unique_meshes"] = fastGeo.Meshes.Count,
                ["errors"] = new JArray(fastGeo.Errors),
            };
        if (ism.Components > 0)
            report["instanced_meshes"] = new JObject
            {
                ["components"] = ism.Components, ["instances"] = ism.Instances, ["with_error"] = ism.Errors.Count,
                ["errors"] = new JArray(ism.Errors),
            };
        string reportPath = Path.Combine(exportRoot, "Client", "Content", "Aki", "WW_PackageExport_report.json");
        Directory.CreateDirectory(Path.GetDirectoryName(reportPath));
        File.WriteAllText(reportPath, report.ToString(Formatting.Indented) + "\n", new UTF8Encoding(false));
        if (fastGeo.Containers > 0)
            log?.Invoke($"fastgeo: {fastGeo.Containers} containers, {fastGeo.Errors.Count} with an error, " +
                        string.Join(", ", fastGeo.Components.Select(kv => $"{kv.Value} {kv.Key}")) + $", {fastGeo.Meshes.Count} unique meshes");
        foreach (var e in fastGeo.Errors.Take(20)) log?.Invoke("fastgeo error: " + e);
        if (ism.Components > 0) log?.Invoke($"instanced meshes: {ism.Components} components, {ism.Instances} instances, {ism.Errors.Count} with an InstanceError");
        foreach (var e in ism.Errors.Take(20)) log?.Invoke("instance error: " + e);
        log?.Invoke($"package export: {roots.Count} packages ({notFound.Count} not found, {ambiguous.Count} names with several packages), {written} written ({parents} parents), {present} already present, {errors.Count} errors -> {reportPath}");
        return new Result(roots.Count, written, present, parents, notFound, ambiguous, errors, reportPath);
    }

    /// <summary>Slim package JSON: only the exports of the given types (e.g. KuroPostProcessVolume) and the exports of the same
    /// package they reference (their components, brush model, body setup ...; never their Outer level), written as
    /// &lt;package&gt;.&lt;first type&gt;.json beside where the full package JSON would go. The full package JSON is neither read nor
    /// written. References inside the package are renumbered to the slim array (ObjectPath "&lt;package&gt;.&lt;index&gt;"); a reference
    /// to an export that was left out keeps its original index and is listed in the report. A package with none of the types
    /// gets no file.</summary>
    public static Result RunSlim(IFileProvider prov, string exportRoot, IEnumerable<string> lines, IReadOnlyCollection<string> types, Action<string> log,
                                 string gameVersion = null, CancellationToken cancel = default)
    {
        Directory.CreateDirectory(exportRoot);
        var want = new HashSet<string>(types, StringComparer.OrdinalIgnoreCase);
        string suffix = "." + types.First() + ".json";
        var ser = JsonSerializer.CreateDefault();
        var notFound = new List<string>(); var errors = new List<string>();
        var perPackage = new JArray();
        int requested = 0, written = 0, empty = 0, kept = 0, dangling = 0;
        using var recorded = new Catalog.ExportBatch(exportRoot, gameVersion);   // written once at the end
        foreach (var raw in lines)
        {
            string line = raw.Trim().Trim('`');
            if (line.Length == 0 || line.StartsWith("#")) continue;
            string pkg = Rules.Normalize(line, out _) ?? line.Trim('/');
            if (pkg.EndsWith(".umap", StringComparison.OrdinalIgnoreCase) || pkg.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase)) pkg = pkg.Substring(0, pkg.LastIndexOf('.'));
            requested++;
            cancel.ThrowIfCancellationRequested();
            if (!prov.TryGetGameFile(pkg, out var gf)) { notFound.Add(line); continue; }
            try
            {
                var objs = prov.LoadPackage(gf).GetExports().ToList();
                var order = new List<int>(); var json = new Dictionary<int, JObject>();
                var queue = new Queue<int>();
                for (int i = 0; i < objs.Count; i++)
                    if (objs[i] != null && want.Contains(objs[i].ExportType)) queue.Enqueue(i);
                if (queue.Count == 0) { empty++; continue; }
                string prefix = pkg + ".";
                while (queue.Count > 0)
                {
                    int i = queue.Dequeue();
                    if (json.ContainsKey(i)) continue;
                    var o = JObject.FromObject(objs[i], ser);
                    json[i] = o; order.Add(i);
                    foreach (var r in o.Descendants().OfType<JProperty>().Where(q => q.Name == "ObjectPath" && q.Value.Type == JTokenType.String))
                    {
                        if (r.Parent?.Parent is JProperty owner && owner.Name == "Outer") continue;   // the level the actor sits in
                        string op = (string)r.Value;
                        if (!op.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !int.TryParse(op.Substring(prefix.Length), out int j)) continue;
                        if (j < 0 || j >= objs.Count || objs[j] == null || objs[j].ExportType is "Level" or "World") continue;
                        queue.Enqueue(j);
                    }
                }
                order.Sort();
                var newIndex = new Dictionary<int, int>();
                for (int k = 0; k < order.Count; k++) newIndex[order[k]] = k;
                var outArr = new JArray(); int missingRefs = 0;
                foreach (int i in order)
                {
                    var o = json[i];
                    foreach (var r in o.Descendants().OfType<JProperty>().Where(q => q.Name == "ObjectPath" && q.Value.Type == JTokenType.String).ToList())
                    {
                        string op = (string)r.Value;
                        if (!op.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !int.TryParse(op.Substring(prefix.Length), out int j)) continue;
                        if (newIndex.TryGetValue(j, out int nj)) r.Value = prefix + nj;
                        else if (!(r.Parent?.Parent is JProperty ow && ow.Name == "Outer")) missingRefs++;   // the Outer level keeps its index
                    }
                    outArr.Add(o);
                }
                string target = Path.Combine(exportRoot, pkg.Replace('/', Path.DirectorySeparatorChar) + suffix);
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                AtomicFile.WriteAllText(target, outArr.ToString(Formatting.Indented));
                written++; kept += order.Count; dangling += missingRefs;
                perPackage.Add(new JObject
                {
                    ["package"] = pkg, ["file"] = pkg + suffix, ["exports"] = order.Count,
                    ["of_type"] = order.Count(i => want.Contains(objs[i].ExportType)), ["left_out_references"] = missingRefs,
                });
                recorded.Add(pkg);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { errors.Add($"{pkg}: {e.GetType().Name}: {e.Message}"); }
        }
        var report = new JObject
        {
            ["format"] = "wuwa.package_export_slim", ["version"] = 1, ["game_version"] = gameVersion,
            ["generated"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
            ["types"] = new JArray(types), ["file_suffix"] = suffix,
            ["note"] = "each file holds only the exports of these types and the exports of the same package they reference; references inside the package are renumbered to the file's own array; the outer level is left out (its reference keeps the index of the full package)",
            ["requested"] = requested, ["written"] = written, ["without_these_types"] = empty, ["exports_kept"] = kept,
            ["left_out_references"] = dangling, ["not_found"] = new JArray(notFound), ["errors"] = new JArray(errors), ["packages"] = perPackage,
        };
        string reportPath = Path.Combine(exportRoot, "Client", "Content", "Aki", "WW_PackageExport_slim_report.json");
        Directory.CreateDirectory(Path.GetDirectoryName(reportPath));
        File.WriteAllText(reportPath, report.ToString(Formatting.Indented) + "\n", new UTF8Encoding(false));
        log?.Invoke($"slim package export ({string.Join(", ", types)}): {requested} packages, {written} written, {empty} without these types, {notFound.Count} not found, {errors.Count} errors, {kept} exports kept, {dangling} references left out -> {reportPath}");
        return new Result(requested, written, 0, 0, notFound, new List<string>(), errors, reportPath);
    }
}
