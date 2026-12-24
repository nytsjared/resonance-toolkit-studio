using System.Text;
using CUE4Parse.FileProvider;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>The scene effects of an exported map or interior, read from its manifest (effects[]), written as a sidecar
/// &lt;manifest stem&gt;_Effects.json beside it. Every map and interior export writes it; it can also be added to an older export
/// (--map-effects). The manifest is not changed and no level is loaded: each effect's DataAsset goes
/// through the effect walk (DataAsset, NiagaraSystem, emitters, renderer meshes, materials, textures, niagara_transforms),
/// then one row per effect actor lists where it is, what it draws and with which parameters.</summary>
public static class MapEffects
{
    public const string Format = "wuwa.map_effects";
    public const int Version = 1;

    public sealed class Result
    {
        public string SidecarPath;
        public int Effects, WithMeshRenderer, Unresolved;
        public readonly List<string> Errors = new(), Missing = new();
    }

    // the effect actor's own fields (Blueprint variable names as stored)
    const string UseParams = "使用特效参数";           // use effect parameters
    const string ParamFloat = "用户参数Float";               // user parameters Float
    const string ParamColor = "用户参数Color";               // user parameters Color
    const string ParamVector = "用户参数Vector";             // user parameters Vector
    const string AmbientOverride = "环境光影响强度覆盖";   // ambient light strength override

    public static string SidecarPathFor(string manifestPath) =>
        Path.Combine(Path.GetDirectoryName(manifestPath) ?? "", Path.GetFileNameWithoutExtension(manifestPath) + "_Effects.json");

    public static Result Run(IFileProvider prov, string exportRoot, string manifestPath, Action<string> log, CancellationToken cancel = default)
    {
        return Run(prov, exportRoot, manifestPath, ReadEffects(manifestPath), log, cancel);
    }

    /// <summary>The manifest's effects[] alone: the file of a large area is hundreds of megabytes.</summary>
    static JArray ReadEffects(string manifestPath)
    {
        using var sr = new StreamReader(manifestPath, Encoding.UTF8);
        using var jr = new JsonTextReader(sr);
        jr.Read();
        while (jr.Read() && jr.TokenType == JsonToken.PropertyName)
        {
            bool found = (string)jr.Value == "effects";
            jr.Read();
            if (found) return JToken.ReadFrom(jr) as JArray ?? new JArray();
            jr.Skip();
        }
        return new JArray();
    }

    /// <summary>The same with the manifest's effects[] at hand (a map export that has just written it). packages: the packages that
    /// export has open.</summary>
    internal static Result Run(IFileProvider prov, string exportRoot, string manifestPath, JArray effects, Action<string> log, CancellationToken cancel, ImportCache packages = null)
    {
        var res = new Result();
        exportRoot = Path.GetFullPath(exportRoot);

        // 1. what each row starts from: a DataAsset (effect actors) or a system (plain Niagara components)
        var roots = new List<(JObject row, string da, string ns)>();
        foreach (var e in effects.OfType<JObject>())
        {
            string da = null, ns = null;
            var props = e["properties"] as JObject;
            if ((string)props?["EffectData"]?["AssetPathName"] is { Length: > 0 } ap) da = Rules.Normalize(ap, out _);
            da ??= (e["refs"] as JArray)?.Select(x => (string)x).FirstOrDefault(x => x != null && x.Contains("/EffectDataAsset/", StringComparison.OrdinalIgnoreCase)
                                                                                    || x != null && Path.GetFileName(x).StartsWith("DA_", StringComparison.OrdinalIgnoreCase));
            if (da == null && (string)e["asset"] is { Length: > 0 } a) ns = Rules.Normalize(a, out _) ?? a;
            roots.Add((e, da, ns));
        }

        // 2. the walk, every distinct start once
        using var own = packages == null ? new ImportCache() : null;
        var ex = new ChainExtractor(prov, new ChainOptions { OutDir = exportRoot, MaxPackages = int.MaxValue, WriteNiagaraTransforms = true, Cancel = cancel,
                                                             BinaryBatch = 4 * ChainExtractor.BatchThreads, Packages = packages ?? own,
                                                             FollowBullets = false, FollowAnimBlueprints = false, FollowMontageSegments = false,
                                                             WeaponPoses = false, ChainPhysics = false });
        var starts = roots.Select(r => r.da ?? r.ns).Where(x => x != null).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        int i = 0;
        foreach (var s in starts)
        {
            MapWorld.Progress?.Invoke("effects", i, starts.Count);
            log?.Invoke($"[{++i}/{starts.Count}] {s}"); ex.Run(s, "<map effects>");
        }
        ex.Flush();
        ex.WriteUserOverrides();
        foreach (var m in ex.Missing) res.Missing.Add($"{m.Reference} (from {m.From}): {m.Reason}");
        foreach (var er in ex.Errors) res.Errors.Add($"{er.Package}: {er.Error}");

        // 3. one row per effect actor
        var rows = new JArray();
        foreach (var (e, da, ns0) in roots)
        {
            var row = new JObject { ["actor"] = e["actor"], ["class"] = e["class"] ?? e["type"], ["world"] = e["world"]?.DeepClone() };
            var props = e["properties"] as JObject;
            JArray daExports = da != null ? Load(exportRoot, da) : null;
            var daObj = daExports != null ? Niagara.UserParams.DaNiagara(daExports) : null;
            string ns = ns0;
            if (daObj != null && (string)daObj["Properties"]?["NiagaraRef"]?["ObjectPath"] is { } nr) ns = Rules.Normalize(nr, out _) ?? MapManifest.StripIndex(nr);
            row["data_asset"] = da;
            row["data_asset_type"] = daExports?.OfType<JObject>().Select(o => (string)o["Type"]).FirstOrDefault();
            row["system"] = ns;
            row["files"] = new JObject
            {
                ["data_asset"] = da != null && File.Exists(Abs(exportRoot, da) + ".json") ? da + ".json" : null,
                ["system"] = ns != null && File.Exists(Abs(exportRoot, ns) + ".json") ? ns + ".json" : null,
            };
            if (props != null)
            {
                row["play_type"] = props["PlayType"]?.DeepClone();
                row["effect_type"] = props["EffectType"]?.DeepClone();
                row["ambient_light_strength_override"] = props[AmbientOverride]?.DeepClone();
                row["use_placement_parameters"] = props[UseParams]?.DeepClone();
            }

            // transforms: the DataAsset's own evaluation when it sets something, else the system's
            JObject tr = null; string trRel = null;
            if (ns != null)
            {
                string nsJson = Abs(exportRoot, ns) + ".json";
                string daTr = da != null ? Path.Combine(Path.GetDirectoryName(nsJson) ?? "", Path.GetFileName(ns) + "." + Path.GetFileName(da) + Niagara.NiagaraTransforms.Suffix) : null;
                string sysTr = Niagara.NiagaraTransforms.PathFor(nsJson);
                string pick = daTr != null && File.Exists(daTr) ? daTr : File.Exists(sysTr) ? sysTr : null;
                if (pick != null) { tr = JObject.Parse(File.ReadAllText(pick, Encoding.UTF8)); trRel = Rel(exportRoot, pick); }
            }
            ((JObject)row["files"])["transforms"] = trRel;

            row["parameters"] = Parameters(exportRoot, ns, daObj, props, out var sources);
            row["parameter_sources"] = sources;
            if (tr != null)
            {
                var sv = tr["systemValues"] as JObject;
                row["system_loop"] = new JObject
                {
                    ["duration"] = sv?["System.CurrentLoopDuration"]?.DeepClone(), ["delay"] = sv?["System.CurrentLoopDelay"]?.DeepClone(),
                    ["count"] = sv?["System.LoopCount"]?.DeepClone(),
                };
                row["emitters"] = new JArray((tr["emitters"] as JArray ?? new JArray()).OfType<JObject>().Select(em => Emitter(exportRoot, em)));
            }
            else
            {
                row["emitters"] = new JArray();
                row["note"] = ns == null ? "no system found for this effect" : "the system was not exported (see the run's missing list)";
                res.Unresolved++;
            }
            if (((JArray)row["emitters"]).OfType<JObject>().Any(em => ((JArray)em["renderers"]).OfType<JObject>().Any(r => (string)r["kind"] == "mesh"))) res.WithMeshRenderer++;
            rows.Add(row);
        }
        res.Effects = rows.Count;

        var doc = new JObject
        {
            ["format"] = Format, ["version"] = Version,
            ["manifest"] = Rel(exportRoot, manifestPath),
            ["notes"] = new JObject
            {
                ["world"] = "as in the manifest: centimetres, rotation as a quaternion x, y, z, w, scale",
                ["parameters"] = "merged: the system's defaults, then the DataAsset's values (a curve evaluated at time 0), then the placement's own values when use_placement_parameters is true; colours as [r, g, b, a], vectors as [x, y, z]",
                ["loop"] = "count 0 = loops forever; duration and delay in seconds, as evaluated at the start of the effect",
                ["materials"] = "a mesh renderer's override materials when it uses them, else the mesh's own materials",
                ["transforms"] = "the full emitter evaluation (spawn, attributes, curves) for whoever needs more than this file holds",
            },
            ["counts"] = new JObject { ["effects"] = res.Effects, ["with_mesh_renderer"] = res.WithMeshRenderer, ["unresolved"] = res.Unresolved },
            ["effects"] = rows,
            ["missing"] = new JArray(res.Missing), ["errors"] = new JArray(res.Errors),
        };
        res.SidecarPath = SidecarPathFor(manifestPath);
        AtomicFile.WriteAllText(res.SidecarPath, doc.ToString(Formatting.Indented));
        log?.Invoke($"map: scene effects: {res.Effects}, {res.WithMeshRenderer} with meshes, {res.Unresolved} not found, {res.Missing.Count} files missing, {res.Errors.Count} errors -> {res.SidecarPath}");
        return res;
    }

    static JObject Emitter(string root, JObject em)
    {
        string name = (string)em["name"];
        var ev = em["emitterValues"] as JObject;
        var renderers = new JArray();
        foreach (var r in (em["meshRenderers"] as JArray ?? new JArray()).OfType<JObject>())
        {
            string mesh = (string)r["mesh"];
            var over = (r["overrideMaterials"] as JArray ?? new JArray()).Select(x => (string)x).Where(x => x != null).ToList();
            bool useOver = (bool?)r["overrideMaterialsEnabled"] == true && over.Count > 0;
            var scale = r["scale"] as JObject;
            renderers.Add(new JObject
            {
                ["kind"] = "mesh", ["enabled"] = r["enabled"]?.DeepClone(),
                ["mesh"] = mesh, ["mesh_file"] = mesh != null && File.Exists(Abs(root, mesh) + ".uemodel") ? mesh + ".uemodel" : null,
                ["materials"] = new JArray(useOver ? over : MeshMaterials(root, mesh)),
                ["materials_from"] = useOver ? "override" : "mesh",
                ["facing"] = r["facingMode"]?.DeepClone(),
                ["particle_scale"] = (bool?)scale?["constant"] == true ? scale["value"]?.DeepClone() : null,
            });
        }
        foreach (var (key, kind) in new[] { ("spriteRenderers", "sprite"), ("ribbonRenderers", "ribbon") })
            foreach (var r in (em[key] as JArray ?? new JArray()).OfType<JObject>())
                renderers.Add(new JObject { ["kind"] = kind, ["enabled"] = r["enabled"]?.DeepClone(), ["materials"] = new JArray(new[] { (string)r["material"] }.Where(x => x != null)) });
        foreach (var r in (em["otherRenderers"] as JArray ?? new JArray()).OfType<JObject>().Where(r => (string)r["type"] is not ("Sprite" or "Ribbon" or "Mesh")))
            renderers.Add(new JObject { ["kind"] = "other", ["type"] = r["type"] ?? r["name"], ["enabled"] = r["enabled"]?.DeepClone() });
        return new JObject
        {
            ["name"] = name, ["enabled"] = em["enabled"]?.DeepClone(), ["sim_target"] = em["simTarget"]?.DeepClone(),
            ["local_space"] = em["localSpace"]?.DeepClone(), ["lifetime"] = em["lifetime"]?.DeepClone(),
            ["spawn_mode"] = em["spawnMode"]?.DeepClone(), ["spawn"] = em["spawn"]?.DeepClone(),
            ["loop"] = new JObject
            {
                ["duration"] = ev?[name + ".CurrentLoopDuration"]?.DeepClone(), ["delay"] = ev?[name + ".CurrentLoopDelay"]?.DeepClone(),
                ["count"] = ev?[name + ".LoopCount"]?.DeepClone(),
            },
            ["renderers"] = renderers,
        };
    }

    /// <summary>System defaults (User.*), then the DataAsset's values, then the placement's own values.</summary>
    static JObject Parameters(string root, string ns, JObject daObj, JObject props, out JObject sources)
    {
        var p = new JObject(); var src = new JObject();
        // system defaults from the system's transforms file (User.X, User.Color.r ...)
        if (ns != null && File.Exists(Niagara.NiagaraTransforms.PathFor(Abs(root, ns) + ".json")))
        {
            var t = JObject.Parse(File.ReadAllText(Niagara.NiagaraTransforms.PathFor(Abs(root, ns) + ".json"), Encoding.UTF8));
            var groups = new SortedDictionary<string, SortedDictionary<string, double>>();
            foreach (var kv in t["userDefaults"] as JObject ?? new JObject())
            {
                if (kv.Value.Type is not (JTokenType.Float or JTokenType.Integer)) continue;
                string n = kv.Key.StartsWith("User.") ? kv.Key.Substring(5) : kv.Key;
                int d = n.LastIndexOf('.');
                string comp = d > 0 ? n.Substring(d + 1) : null;
                if (comp is "r" or "g" or "b" or "a" or "x" or "y" or "z" or "w") { (groups.TryGetValue(n[..d], out var g) ? g : groups[n[..d]] = new())[comp] = (double)kv.Value; }
                else { p[n] = kv.Value.DeepClone(); src[n] = "system"; }
            }
            foreach (var (n, g) in groups)
            {
                string order = g.Keys.Any(k => k is "r" or "g" or "b" or "a") ? "rgba" : "xyzw";
                p[n] = new JArray(order.Where(c => g.ContainsKey(c.ToString())).Select(c => g[c.ToString()]));
                src[n] = "system";
            }
        }
        // the DataAsset
        var dp = daObj?["Properties"];
        foreach (var (list, comps) in new[] { ("FloatParameters", ""), ("ColorParameters", "RGBA"), ("VectorParameters", "XYZ") })
            foreach (var x in dp?[list] as JArray ?? new JArray())
            {
                string key = (string)x["Key"]; var v = x["Value"];
                if (key == null || v == null) continue;
                bool curve = (bool?)v["bUseCurve"] == true;
                JToken val;
                if (comps == "")
                    val = curve ? Niagara.UserParams.RichCurveEval(v["Curve"]?["EditorCurveData"] ?? v["Curve"], 0.0) is { } c ? c : null : v["Constant"]?.DeepClone();
                else   // colour / vector: the constant (a curve is listed as such; its constant is shown)
                    val = v["Constant"] is JObject co ? new JArray(comps.Select(ch => co[ch.ToString()]?.DeepClone() ?? 0.0)) : null;
                if (val == null) continue;
                p[key] = val;
                src[key] = !curve ? "data asset" : comps == "" ? "data asset (curve at time 0)" : "data asset (curve; constant shown)";
            }
        // the placement
        if (props != null && (bool?)props[UseParams] != false)
        {
            foreach (var (list, kind) in new[] { (ParamFloat, "f"), (ParamColor, "c"), (ParamVector, "v") })
                foreach (var x in props[list] as JArray ?? new JArray())
                {
                    if (x is not JObject o) continue;
                    string key = (string)o.Properties().FirstOrDefault(q => q.Name.StartsWith("Name"))?.Value;
                    var v = o.Properties().FirstOrDefault(q => q.Name.StartsWith("Value"))?.Value;
                    if (key == null || v == null) continue;
                    JToken val = kind == "f" ? v.DeepClone()
                               : v is JObject vo ? new JArray((kind == "c" ? "RGBA" : "XYZ").Select(ch => vo[ch.ToString()]?.DeepClone() ?? 0.0)) : null;
                    if (val == null) continue;
                    p[key] = val; src[key] = "placement";
                }
        }
        sources = src;
        return p;
    }

    static IEnumerable<string> MeshMaterials(string root, string mesh)
    {
        if (mesh == null) yield break;
        var arr = Load(root, mesh);
        if (arr == null) yield break;
        foreach (var o in arr.OfType<JObject>().Where(o => (string)o["Type"] is "StaticMesh" or "SkeletalMesh"))
            foreach (var m in (o["Properties"]?["StaticMaterials"] ?? o["Properties"]?["SkeletalMaterials"] ?? o["Materials"]) as JArray ?? new JArray())
            {
                string op = (string)m["MaterialInterface"]?["ObjectPath"] ?? (string)m["ObjectPath"];
                if (op != null) yield return Rules.Normalize(op, out _) ?? MapManifest.StripIndex(op);
            }
    }

    static JArray Load(string root, string pkg)
    {
        string f = Abs(root, pkg) + ".json";
        if (!File.Exists(f)) return null;
        var text = File.ReadAllText(f, Encoding.UTF8).TrimStart((char)0xFEFF);
        return text.TrimStart().StartsWith("[") ? JArray.Parse(text) : null;
    }

    static string Abs(string root, string pkg) => Path.Combine(root, pkg.Replace('/', Path.DirectorySeparatorChar));
    static string Rel(string root, string path) => Path.GetRelativePath(root, Path.GetFullPath(path)).Replace('\\', '/');
}
