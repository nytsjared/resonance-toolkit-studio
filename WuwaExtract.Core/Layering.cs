using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>Draw-order (layering) data of every exported Niagara system, resolved so the placer does not walk material chains
/// or guess defaults: written after the walk as &lt;NS&gt;.niagara_layering.json next to the system JSON (all its materials and
/// DataAssets are on disk by then).
///
/// Per renderer (mesh / sprite / ribbon, in EmitterHandles x RendererProperties order): emitter index and enabled state,
/// renderer index, SortOrderHint (absent = 0), SortMode, quality mask / KuroImportance, and per material slot the
/// effective RenderQueue / BlendMode / TwoSided / effect-space flags with the material that set them. Then `order`: the
/// renderers sorted by key = (RenderQueue, SortOrderHint, emitter index, renderer index), ranked, ties flagged.
/// `spawnedBy`: the exported DataAssets that play the system, with their TranslucencySortPriority (absent = 0), which goes
/// in front of the key when systems are ordered against each other.
///
/// INFERRED, not confirmed by the engine: that RenderQueue is the outer bucket and SortOrderHint draws ascending (two
/// in-game checks agree); the tie-break between equal keys (unknown; the key's emitter / renderer index is only a stable order).
/// A material property counts from the first material of the chain that overrides it (bOverride_X), else the value stored
/// in the chain's last instance, else the master's own property, else the UE default.</summary>
public static class Layering
{
    public const string Format = "wuwa.niagara_layering", Suffix = ".niagara_layering.json";
    public const int Version = 1;

    const string Note = "key = (renderQueue, sortOrderHint, emitterIndex, rendererIndex), ascending = drawn earlier (inferred: queue bucket and " +
                        "ascending hint agree with two in-game checks; the tie-break is unknown, the indices only make the order stable: renderers with " +
                        "equal (renderQueue, sortOrderHint) are flagged tie). renderQueue of a renderer = the lowest over its materials. Between " +
                        "systems put spawnedBy.translucencySortPriority in front of the key. Disabled emitters / renderers are listed but not ranked. " +
                        "Material properties: first material in the Parent chain that overrides it (bOverride_X), else the value stored in the last " +
                        "instance, else the master's property, else the UE default (from = which).";

    static readonly (string name, JToken dflt)[] MatProps =
    {
        ("RenderQueue", JValue.CreateNull()), ("BlendMode", "BLEND_Opaque"), ("TwoSided", false),
        ("bEffectSpaceRead", false), ("bEffectSpaceWrite", false), ("bIsUsedWithWriteStencil", false),
    };

    /// <summary>Writes the layering file of every exported NiagaraSystem. load(pkg) = the package JSON on disk or null.
    /// Returns the number of files written; failures go to errors.</summary>
    public static int WriteAll(IEnumerable<ExportedItem> exported, string outDir, List<ErrorItem> errors, Action<int> left = null)
    {
        var items = exported.ToList();
        var cache = new System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<JArray>>(StringComparer.OrdinalIgnoreCase);
        JArray Load(string pkg) => pkg == null ? null : cache.GetOrAdd(pkg, k => new Lazy<JArray>(() => Read(k))).Value;
        JArray Read(string pkg)
        {
            JArray a;
            string p = Path.Combine(outDir, pkg.Replace('/', Path.DirectorySeparatorChar) + ".json");
            try
            {
                var text = File.Exists(p) ? File.ReadAllText(p, Encoding.UTF8) : null;
                a = text != null && text.TrimStart().TrimStart((char)0xFEFF).StartsWith("[") ? JArray.Parse(text) : null;
            }
            catch (JsonException) { a = null; }
            return a;
        }
        // DataAssets that play each system
        var spawners = new Dictionary<string, List<JObject>>(StringComparer.OrdinalIgnoreCase);
        foreach (var it in items.Where(i => i.Type == "EffectModelNiagara_C"))
        {
            var da = Load(it.Package)?.OfType<JObject>().FirstOrDefault(o => (string)o["Type"] == "EffectModelNiagara_C");
            var ns = Rules.Normalize((string)G(G(G(da, "Properties"), "NiagaraRef"), "ObjectPath") ?? "", out _);
            if (ns == null) continue;
            var pr = G(G(da, "Properties"), "TranslucencySortPriority");
            if (!spawners.TryGetValue(ns, out var l)) spawners[ns] = l = new List<JObject>();
            l.Add(new JObject { ["dataAsset"] = it.Package, ["translucencySortPriority"] = pr != null ? pr.DeepClone() : 0, ["priorityInJson"] = pr != null });
        }
        int n = 0;
        var systems = items.Where(i => i.Type == "NiagaraSystem").ToList();
        int todo = systems.Count;
        Parallel.ForEach(systems, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(ChainExtractor.BatchThreads, 4) }, it =>
        {
            try
            {
                var doc = Build(it.Package, Load, spawners.GetValueOrDefault(it.Package) ?? new List<JObject>());
                cache.TryRemove(it.Package, out _);   // a system is read for its own file only
                if (doc == null) return;
                string target = Path.Combine(outDir, it.Package.Replace('/', Path.DirectorySeparatorChar) + Suffix);
                File.WriteAllText(target, doc.ToString(Formatting.Indented), new UTF8Encoding(false));
                Interlocked.Increment(ref n);
            }
            catch (Exception e) { lock (errors) errors.Add(new ErrorItem(it.Package, null, "layering: " + e.GetType().Name + ": " + e.Message)); }
            finally { left?.Invoke(Interlocked.Decrement(ref todo)); }
        });
        return n;
    }

    static JToken G(JToken t, string k) => t is JObject o ? o[k] : null;

    static int? Ref(JToken r)
    {
        string op = (string)G(r, "ObjectPath");
        if (op == null) return null;
        int dot = op.LastIndexOf('.');
        return dot >= 0 && int.TryParse(op.Substring(dot + 1), out var k) ? k : null;
    }

    static string Pkg(JToken r) => Rules.Normalize((r is JObject o ? (string)o["ObjectPath"] : r?.Type == JTokenType.String ? (string)r : null) ?? "", out _);

    public static JObject Build(string systemPkg, Func<string, JArray> load, List<JObject> spawnedBy)
    {
        var exports = load(systemPkg);
        if (exports == null) return null;
        var sys = exports.OfType<JObject>().FirstOrDefault(o => (string)o["Type"] == "NiagaraSystem");
        if (sys == null) return null;
        var rows = new List<JObject>();
        int ei = -1;
        foreach (var h in G(G(sys, "Properties"), "EmitterHandles") as JArray ?? new JArray())
        {
            ei++;
            bool hEnabled = !(h["bIsEnabled"]?.Type == JTokenType.Boolean && !(bool)h["bIsEnabled"]);
            int? idx = Ref(h["Instance"]);
            var em = idx != null && idx < exports.Count ? exports[idx.Value] as JObject : null;
            var ep = em?["Properties"] as JObject;
            string ename = (string)h["Name"] ?? (string)ep?["UniqueEmitterName"];
            int ri = -1;
            foreach (var rref in ep?["RendererProperties"] as JArray ?? new JArray())
            {
                ri++;
                int? rx = Ref(rref);
                if (rx == null || rx >= exports.Count) continue;
                var rp = (JObject)exports[rx.Value];
                var props = rp["Properties"] as JObject ?? new JObject();
                string type = ((string)rp["Type"] ?? "").Replace("Niagara", "").Replace("RendererProperties", "");
                if (type is not ("Mesh" or "Sprite" or "Ribbon")) continue;
                bool rEnabled = !(props["bIsEnabled"]?.Type == JTokenType.Boolean && !(bool)props["bIsEnabled"]);
                var mats = new JArray();
                foreach (var (slot, mat) in Materials(type, props, load)) mats.Add(MaterialRow(slot, mat, load));
                var queues = mats.Select(m => m["renderQueue"]?["value"]).Where(v => v != null && v.Type is JTokenType.Integer or JTokenType.Float).Select(v => (double)v).ToList();
                rows.Add(new JObject
                {
                    ["id"] = $"{ename}/{rp["Name"]}", ["emitter"] = ename, ["emitterIndex"] = ei, ["emitterEnabled"] = hEnabled && em != null,
                    ["emitterHasInstance"] = em != null, ["rendererIndex"] = ri, ["export"] = rx.Value, ["name"] = (string)rp["Name"], ["type"] = type,
                    ["enabled"] = rEnabled, ["sortOrderHint"] = props["SortOrderHint"]?.DeepClone() ?? 0, ["sortMode"] = props["SortMode"]?.DeepClone() ?? "None",
                    ["facingMode"] = props["FacingMode"]?.DeepClone() ?? JValue.CreateNull(),
                    ["qualityLevelMask"] = G(props["Platforms"], "QualityLevelMask")?.DeepClone() ?? JValue.CreateNull(),
                    ["emitterQualityLevelMask"] = G(G(ep, "Platforms"), "QualityLevelMask")?.DeepClone() ?? JValue.CreateNull(),
                    ["kuroImportance"] = ep?["KuroImportance"]?.DeepClone() ?? JValue.CreateNull(),
                    ["materialUserParam"] = (string)G(G(props["MaterialUserParamBinding"], "Parameter"), "Name") is { } up && up != "None" ? up : null,
                    ["renderQueue"] = queues.Count > 0 ? queues.Min() : JValue.CreateNull(),
                    ["materials"] = mats,
                });
            }
        }
        // order: enabled renderers by key
        var ranked = rows.Where(r => (bool)r["emitterEnabled"] && (bool)r["enabled"])
            .OrderBy(r => r["renderQueue"].Type == JTokenType.Null ? double.MaxValue : (double)r["renderQueue"])
            .ThenBy(r => (double)r["sortOrderHint"]).ThenBy(r => (int)r["emitterIndex"]).ThenBy(r => (int)r["rendererIndex"]).ToList();
        var order = new JArray();
        for (int i = 0; i < ranked.Count; i++)
        {
            var r = ranked[i];
            bool Same(JObject o) => JToken.DeepEquals(o["renderQueue"], r["renderQueue"]) && (double)o["sortOrderHint"] == (double)r["sortOrderHint"];
            bool tie = (i > 0 && Same(ranked[i - 1])) || (i + 1 < ranked.Count && Same(ranked[i + 1]));
            order.Add(new JObject
            {
                ["rank"] = i, ["id"] = r["id"], ["key"] = new JArray(r["renderQueue"].DeepClone(), r["sortOrderHint"].DeepClone(), r["emitterIndex"], r["rendererIndex"]),
                ["tie"] = tie,
            });
        }
        return new JObject
        {
            ["format"] = Format, ["version"] = Version, ["system"] = systemPkg, ["note"] = Note,
            ["spawnedBy"] = new JArray(spawnedBy), ["renderers"] = new JArray(rows), ["order"] = order,
        };
    }

    /// <summary>(slot, material package) per renderer: mesh = OverrideMaterials when bOverrideMaterials, else the mesh's own
    /// material slots; sprite / ribbon = Material.</summary>
    static IEnumerable<(int slot, string mat)> Materials(string type, JObject props, Func<string, JArray> load)
    {
        if (type != "Mesh") { yield return (0, Pkg(props["Material"])); yield break; }
        bool over = props["bOverrideMaterials"]?.Type == JTokenType.Boolean && (bool)props["bOverrideMaterials"];
        var overrides = props["OverrideMaterials"] as JArray ?? new JArray();
        var meshPkgs = new List<string>();
        if (props["ParticleMesh"] != null) meshPkgs.Add(Pkg(props["ParticleMesh"]));
        foreach (var m in props["Meshes"] as JArray ?? new JArray()) meshPkgs.Add(Pkg(G(m, "Mesh")));
        var own = new List<string>();
        foreach (var mp in meshPkgs.Where(p => p != null))
        {
            var mesh = load(mp)?.OfType<JObject>().FirstOrDefault(o => (string)o["Type"] is "StaticMesh" or "SkeletalMesh");
            foreach (var key in new[] { "StaticMaterials", "SkeletalMaterials" })
                foreach (var s in (G(mesh, key) ?? G(G(mesh, "Properties"), key)) as JArray ?? new JArray())
                    own.Add(Pkg(G(s, "MaterialInterface") ?? G(s, "Material")));
        }
        int n = Math.Max(own.Count, over ? overrides.Count : 0);
        if (n == 0 && over) n = overrides.Count;
        for (int i = 0; i < n; i++)
        {
            string m = over && i < overrides.Count ? Pkg(G(overrides[i], "ExplicitMat")) : null;
            yield return (i, m ?? (i < own.Count ? own[i] : null));
        }
    }

    static JObject MaterialRow(int slot, string mat, Func<string, JArray> load)
    {
        var row = new JObject { ["slot"] = slot, ["material"] = mat };
        var chain = new List<(string pkg, JObject props, bool isMaster)>();
        string cur = mat; var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (cur != null && seen.Add(cur))
        {
            var o = load(cur)?.OfType<JObject>().FirstOrDefault(x => (string)x["Type"] is "MaterialInstanceConstant" or "Material");
            if (o == null) { row["chainBrokenAt"] = cur; break; }
            var p = o["Properties"] as JObject ?? new JObject();
            bool master = (string)o["Type"] == "Material";
            chain.Add((cur, p, master));
            if (master) break;
            cur = Pkg(p["Parent"]);
        }
        row["master"] = chain.Count > 0 && chain[^1].isMaster ? chain[^1].pkg : null;
        foreach (var (name, dflt) in MatProps)
        {
            JToken val = null; string from = null, how = null;
            foreach (var (pkg, p, isMaster) in chain.Where(c => !c.isMaster))
            {
                var bpo = p["BasePropertyOverrides"] as JObject;
                if (bpo?["bOverride_" + name]?.Type == JTokenType.Boolean && (bool)bpo["bOverride_" + name] && bpo[name] != null) { val = bpo[name]; from = pkg; how = "override"; break; }
            }
            if (val == null)
                foreach (var (pkg, p, isMaster) in Enumerable.Reverse(chain).Where(c => !c.isMaster))
                    if (G(p["BasePropertyOverrides"], name) is { } v) { val = v; from = pkg; how = "stored"; break; }
            if (val == null && chain.Count > 0 && chain[^1].isMaster && chain[^1].props[name] is { } mv) { val = mv; from = chain[^1].pkg; how = "master"; }
            if (val == null) { val = dflt; how = "default"; }
            row[char.ToLowerInvariant(name[0]) + name.Substring(1)] = new JObject { ["value"] = val.DeepClone(), ["from"] = from, ["how"] = how };
        }
        return row;
    }
}
