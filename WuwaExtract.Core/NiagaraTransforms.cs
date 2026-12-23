using System.Globalization;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract.Niagara;

/// <summary>Writes &lt;NS&gt;.niagara_transforms.json: per emitter and per mesh renderer, what the particle scripts write
/// to Scale / MeshOrientation / Position on the particle's first drawn frame, as numbers when they fold to constants.
/// The format is the contract with the Blender placer (NIAGARA_VM.md, "Transforms file"); niagara_vm.py --write-json
/// produces the same file, and the two are kept equal by the equivalence check described there.</summary>
public static class NiagaraTransforms
{
    public const string Format = "wuwa.niagara_transforms";
    public const int MinorVersion = 8;   // 5.4: event payloads + source ids, ribbon spines, perUnit, atEmitterAge; 5.5: list at its emitter age; 5.6: custom spawn / trace events (NIAGARA_VM.md); 5.7: loop, spawn rates, motion (NiagaraSpawner.cs); 5.8: cameraOffset, spawnShape, a particle list for every CPU emitter, DataAsset hold files
    public const int Version = 5;   // 2: + systemValues, materialBindings / materialInputs; 3: + evaluation, atAge (NiagaraAgeEval.cs); 4: + sprite / ribbon renderers; 5: + particles (NiagaraParticles.cs)
    public const string Suffix = ".niagara_transforms.json";

    static readonly Dictionary<string, double[]> RoleDefaults = new()
    {
        ["Scale"] = new[] { 1.0, 1, 1 }, ["MeshOrientation"] = new[] { 0.0, 0, 0, 1 }, ["Position"] = new[] { 0.0, 0, 0 },
    };
    static readonly (string role, string key)[] RoleKeys = { ("Scale", "scale"), ("MeshOrientation", "meshOrientation"), ("Position", "position") };

    /// <summary>True when the package JSON contains a NiagaraSystem export.</summary>
    public static bool IsNiagaraSystem(JArray exports) => exports.OfType<JObject>().Any(o => (string)o["Type"] == "NiagaraSystem");

    /// <summary>"...\NS_X.json" -> "...\NS_X.niagara_transforms.json"</summary>
    public static string PathFor(string systemJsonPath) =>
        Path.Combine(Path.GetDirectoryName(systemJsonPath) ?? "", Path.GetFileNameWithoutExtension(systemJsonPath) + Suffix);

    /// <summary>Build and write the transforms file next to the system JSON. Returns the path written. fields: where vector
    /// field assets come from (null: &lt;asset&gt;.vectorfield.json below the export root of systemJsonPath).</summary>
    public static string Write(JArray exports, string systemJsonPath, bool useUserDefaults = true, Func<string, VectorFieldData> fields = null,
                               int tableAges = AgeEval.TableAges)
    {
        var (doc, tables) = BuildWithTables(exports, useUserDefaults, fields ?? VectorFields.FromDisk(new[] { VectorFields.ExportRoot(systemJsonPath) }), tableAges);
        string outPath = PathFor(systemJsonPath);
        AtomicFile.WriteAllText(outPath, doc.ToString(Formatting.Indented), new UTF8Encoding(false));
        WriteTables(tables, TablesPathFor(outPath));
        return outPath;
    }

    /// <summary>The files for a system as spawned by an EffectModelNiagara DataAsset: &lt;NS&gt;.&lt;DA&gt;.niagara_transforms.json
    /// (+ tables) beside the system JSON (NiagaraRef, same export root) or in outDir, evaluated with the DataAsset's User.*
    /// parameters at passTime (UserParams). A DataAsset that sets nothing its system exposes (or only default values) gets
    /// no files and an older pair is removed: returns null. Throws when the system JSON is not on disk.</summary>
    public static string WriteForDataAsset(string daPath, JArray daExports, string outDir = null, Func<string, VectorFieldData> fields = null,
                                           int tableAges = AgeEval.TableAges, double passTime = 0.0)
    {
        var da = UserParams.DaNiagara(daExports) ?? throw new ArgumentException("not an EffectModelNiagara DataAsset: " + daPath);
        string nsPath = UserParams.SystemPath(daPath, da);
        if (nsPath == null || !File.Exists(nsPath)) throw new FileNotFoundException($"system of {Path.GetFileNameWithoutExtension(daPath)} not exported: {nsPath}");
        var exports = JArray.Parse(File.ReadAllText(nsPath));
        var system = exports.OfType<JObject>().FirstOrDefault(e => (string)e["Type"] == "NiagaraSystem");
        var (over, block) = UserParams.Overrides(da, system, passTime);
        var defaults = system != null ? UserDefaults(system, new List<string>()) : new Dictionary<string, EnvValue>();
        string stem = Path.GetFileNameWithoutExtension(nsPath) + "." + Path.GetFileNameWithoutExtension(daPath);
        string dir = outDir ?? Path.GetDirectoryName(nsPath) ?? "";
        string target = Path.Combine(dir, stem + Suffix), holdTarget = Path.Combine(dir, stem + HoldInfix + Suffix);
        bool Differs(List<(string name, double value)> a, Func<string, double?> b) => a.Any(o => b(o.name) is not { } v || v != o.value);
        double? Default(string n) => defaults.TryGetValue(n, out var d) ? d.Value : null;
        fields ??= VectorFields.FromDisk(new[] { VectorFields.ExportRoot(nsPath) });
        string written = null;
        double holdTime = (double)(block["holdTime"] ?? 0.0);
        var (hover, hblock) = holdTime != passTime ? UserParams.Overrides(da, system, holdTime) : (over, block);
        var atPass = over.ToDictionary(o => o.name, o => o.value);
        bool hold = holdTime != passTime && Differs(hover, n => atPass.TryGetValue(n, out var v) ? v : null);   // also when the held values equal the system defaults: one file per DataAsset to read
        Task<(JObject doc, JObject tables)> holding = null;
        if (hold)
        {   // both files at once, each from its own copy of the system
            hblock["holdFile"] = true;
            var copy = (JArray)exports.DeepClone();
            holding = Task.Run(() => BuildWithTables(copy, true, fields, tableAges, hover, hblock));
        }
        if (Differs(over, Default))
        {
            var (doc, tables) = BuildWithTables(exports, true, fields, tableAges, over, block);
            AtomicFile.WriteAllText(target, doc.ToString(Formatting.Indented), new UTF8Encoding(false));
            WriteTables(tables, TablesPathFor(target));
            written = target;
        }
        else Remove(target);
        // 5.8: the same file at the loop's hold time (lifeTime.StartTime), when a User curve has another value there: a fade-in
        // curve is 0 at passTime 0, so the file above shows the effect invisible
        if (hold)
        {
            var (doc, tables) = holding.GetAwaiter().GetResult();
            AtomicFile.WriteAllText(holdTarget, doc.ToString(Formatting.Indented), new UTF8Encoding(false));
            WriteTables(tables, TablesPathFor(holdTarget));
            written ??= holdTarget;
        }
        else Remove(holdTarget);
        return written;
    }

    /// <summary>"&lt;NS&gt;.&lt;DA&gt;.hold.niagara_transforms.json": the DataAsset file evaluated at userParameters.holdTime.</summary>
    public const string HoldInfix = ".hold";

    static void Remove(string transformsPath)
    {
        if (File.Exists(transformsPath)) File.Delete(transformsPath);
        if (File.Exists(TablesPathFor(transformsPath))) File.Delete(TablesPathFor(transformsPath));
    }

    public const string TablesFormat = "wuwa.niagara_tables";
    public const int TablesVersion = 1;
    public const string TablesSuffix = ".niagara_tables.json";
    public const string TablesNote = "dense age tables: per attribute that has atAge in the transforms file, its components at ages i / (ages - 1), " +
        "i = 0 .. ages - 1 (normalized age), row-major float32 little-endian, base64; NaN = a component that stays " +
        "symbolic. Same evaluator as atAge (one step per age; atAge.integrated keys integrated frame by frame in one " +
        "pass); with 129 ages rows 0, 32, 64, 96, 128 equal atAge.values. representative = the first particle (as " +
        "atAge); particles = each entry of particles.list, by uniqueId, with its own lifetime and seeds. Update-script " +
        "random draws between the five atAge ages use their own per-age draws.";

    /// <summary>"...\NS_X.niagara_transforms.json" -> "...\NS_X.niagara_tables.json"</summary>
    public static string TablesPathFor(string transformsPath) =>
        transformsPath.Substring(0, transformsPath.Length - Suffix.Length) + TablesSuffix;

    /// <summary>Writes the tables document, or removes an older tables file when there is none (null).</summary>
    public static void WriteTables(JObject tables, string path)
    {
        if (tables != null) AtomicFile.WriteAllText(path, tables.ToString(Formatting.Indented), new UTF8Encoding(false));
        else if (File.Exists(path)) File.Delete(path);
    }

    /// <summary>Build plus the dense age tables (tableAges samples; 0 = none): (transforms document, tables document or null
    /// when no attribute has atAge).</summary>
    public static (JObject doc, JObject tables) BuildWithTables(JArray exports, bool useUserDefaults, Func<string, VectorFieldData> fields, int tableAges,
                                                                List<(string name, double value)> userOverrides = null, JObject userBlock = null)
    {
        JObject result = null, tables = null; Exception error = null;
        fields ??= VectorFields.Resolver;
        var t = new Thread(() =>
        {
            try { VectorFields.Resolver = fields; VectorFields.Used.Clear(); Curves.DefaultLuts.Clear(); (result, tables) = BuildCore(exports, useUserDefaults, tableAges, userOverrides, userBlock); }
            catch (Exception e) { error = e; }
        }, 256 * 1024 * 1024);
        t.Start(); t.Join();
        if (error != null) throw new InvalidOperationException("niagara transforms: " + error.Message, error);
        return (result, tables);
    }

    /// <summary>NiagaraSystem package JSON (the export array) -> transforms document. Runs on its own thread with a
    /// large stack: expression trees can be thousands of levels deep and the folder recurses over them.</summary>
    public static JObject Build(JArray exports, bool useUserDefaults = true, Func<string, VectorFieldData> fields = null)
    {
        JObject result = null; Exception error = null;
        fields ??= VectorFields.Resolver;       // thread-local: handed to the worker thread
        var t = new Thread(() =>
        {
            try { VectorFields.Resolver = fields; VectorFields.Used.Clear(); Curves.DefaultLuts.Clear(); result = BuildCore(exports, useUserDefaults, 0).doc; }
            catch (Exception e) { error = e; }
        }, 256 * 1024 * 1024);
        t.Start(); t.Join();
        if (error != null) throw new InvalidOperationException("niagara transforms: " + error.Message, error);
        return result;
    }

    // ------------------------------------------------------------------ small helpers (same rules as niagara_vm.py)

    /// <summary>Shortest decimal that reads back as the same float32 (0.1, not 0.10000000149011612).</summary>
    static double ShortF32(double x) => x == 0 ? 0.0 : double.Parse(((float)x).ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    /// <summary>Folded constant -> JSON number; null when symbolic or not finite.</summary>
    static JToken Number(Expr e, char kind)
    {
        if (e == null || !e.IsConst) return JValue.CreateNull();
        if (kind == 'i') return new JValue((long)Bits.I32(e.BitsVal));
        double v = Bits.F32(e.BitsVal);
        return double.IsFinite(v) ? new JValue(ShortF32(v)) : JValue.CreateNull();
    }

    static bool IsNull(JToken t) => t == null || t.Type == JTokenType.Null;

    /// <summary>Python's d.get(key) on something that may be null or not an object: child or null, never throws.</summary>
    static JToken G(JToken t, string key) => t is JObject o ? o[key] : null;

    /// <summary>Last ".N" of an ObjectPath = index into the package's export array; null when it is not a number.</summary>
    static int? RefIndex(JToken reference)
    {
        string p = (string)G(reference, "ObjectPath") ?? "";
        string idx = p.Substring(p.LastIndexOf('.') + 1);
        return idx.Length > 0 && idx.All(char.IsDigit) ? int.Parse(idx) : null;
    }

    /// <summary>"Class'/Game/Aki/x.x'" / "Client/Content/Aki/x.N" -> "Client/Content/Aki/x".</summary>
    static string PkgPath(JToken reference)
    {
        string p = reference is JObject o ? (string)o["ObjectPath"] : reference?.Type == JTokenType.String ? (string)reference : null;
        if (string.IsNullOrEmpty(p)) return null;
        if (p.Contains('\'')) p = p.Split('\'')[1];
        int dot = p.LastIndexOf('.');
        if (dot > p.LastIndexOf('/')) p = p.Substring(0, dot);
        return p.StartsWith("/Game/Aki/") ? "Client/Content/Aki/" + p.Substring("/Game/Aki/".Length) : p;
    }

    static string EnumTail(JToken v, string dflt) => v?.Type == JTokenType.String && (string)v != "" ? ((string)v).Split("::")[^1] : dflt;

    static string BindingName(JToken rprops, string key, string dflt)
    {
        string n = (string)G(G(G(rprops, key), "DataSetVariable"), "Name");
        return string.IsNullOrEmpty(n) ? dflt : n;
    }

    static bool Flag(JToken t, bool dflt) => IsNull(t) ? dflt : t.Type == JTokenType.Boolean ? (bool)t : dflt;

    /// <summary>Spawn-count wrappers select(fires, N, 0) -> N (the count when the module fires).</summary>
    static Expr WhenFires(Expr e)
    {
        while (e.Op == "select" && e.Args[2].IsConst && e.Args[2].BitsVal == 0) e = e.Args[1];
        return e;
    }

    /// <summary>System ExposedParameters -> User.* defaults (float or int per component).</summary>
    static Dictionary<string, EnvValue> UserDefaults(JToken system, List<string> order)
    {
        var env = new Dictionary<string, EnvValue>();
        var ep = system?["Properties"]?["ExposedParameters"];
        var data = (ep?["ParameterData"] as JArray)?.Select(v => (byte)(long)v).ToArray() ?? Array.Empty<byte>();
        foreach (var p in ep?["SortedParameterOffsets"] as JArray ?? new JArray())
        {
            (string name, char kind)[] comps;
            try { comps = NiagaraTypes.Components(p["TypeDef"]); } catch (KeyNotFoundException) { continue; }
            for (int k = 0; k < comps.Length; k++)
            {
                int o = (int)p["Offset"] + 4 * k;
                if (o + 4 > data.Length) continue;
                string name = (string)p["Name"] + (comps[k].name != "" ? "." + comps[k].name : "");
                var v = comps[k].kind == 'f' ? new EnvValue(BitConverter.ToSingle(data, o), false) : new EnvValue(BitConverter.ToInt32(data, o), true);
                if (!env.ContainsKey(name)) order.Add(name);
                env[name] = v;
            }
        }
        return env;
    }

    static JObject RuntimeRow(string attribute, string role, IEnumerable<string> inputs) =>
        new() { ["attribute"] = attribute, ["role"] = role, ["inputs"] = new JArray(inputs) };

    const string Lifetime0Note = "Lifetime 0: the particle's Age wraps modulo max(Lifetime, 1e-5) and nothing kills it, so it is ageless: it lives as long as the emitter is active (the effect group's StartTime / LoopTime / EndTime bound it); NormalizedAge is meaningless, values that depend on it do not vary with a real time base";

    static JObject AttrObject(string attr, string source, JToken value, bool constant) => new()
    {
        ["attribute"] = attr, ["source"] = source, ["value"] = value, ["constant"] = constant,
        ["userDefaults"] = new JArray(), ["updated"] = false, ["writtenBy"] = new JArray(),
    };

    /// <summary>One particle attribute as the renderer sees it on the first drawn frame (= spawn script output; an
    /// interpolated spawn script already contains the update modules). Symbolic components add rows to runtime.</summary>
    static JObject AttrEntry(string attr, string[] comps, char kind, Outputs spawnOuts, Outputs updateOuts,
                             Dictionary<string, EnvValue> env, JArray runtime, string label, Dictionary<string, EnvValue> sysEnv = null)
    {
        var keys = comps.Select(c => $"{kind}:{attr}{(c != "" ? "." + c : "")}").ToArray();
        var raw = keys.Select(spawnOuts.Get).ToArray();
        if (raw.All(v => v == null)) return AttrObject(attr, "unwritten", JValue.CreateNull(), false);
        var memo = new Dictionary<Expr, Expr>(ReferenceEqualityComparer.Instance);
        sysEnv ??= new Dictionary<string, EnvValue>();
        var envAll = sysEnv.Count > 0 ? new Dictionary<string, EnvValue>(env).Concat(sysEnv).GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.Last().Value) : env;
        var sub = raw.Select(v => v == null ? null : Folder.Substitute(v, envAll, memo)).ToArray();
        var vals = sub.Select(v => Number(v, kind)).ToArray();
        var used = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var v in raw.Where(v => v != null))
            foreach (var n in Folder.Inputs(v)) if (env.ContainsKey(n)) used.Add(n);
        for (int k = 0; k < comps.Length; k++)
        {
            if (!IsNull(vals[k])) continue;
            IEnumerable<string> ins = raw[k] == null ? new[] { "unwritten" } : Folder.Inputs(sub[k]);
            if (!ins.Any()) ins = new[] { "non-finite" };
            runtime.Add(RuntimeRow(attr + (comps[k] != "" ? "." + comps[k] : ""), label, ins));
        }
        bool updated = false;
        foreach (var k in keys)
        {
            var u = updateOuts.Get(k);
            if (u != null && !(u.Op == "v" && u.Name == "In." + k.Substring(2))) updated = true;
        }
        var scopes = new SortedSet<string>(raw.Where(v => v != null && v.Scope != null).Select(v => v.Scope), StringComparer.Ordinal);
        var o = AttrObject(attr, "spawn", new JArray(vals), vals.All(v => !IsNull(v)));
        o["userDefaults"] = new JArray(used);
        var usedSys = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var v in raw.Where(v => v != null))
            foreach (var n in Folder.Inputs(v)) if (sysEnv.ContainsKey(n)) usedSys.Add(n);
        if (usedSys.Count > 0) o["systemValues"] = new JArray(usedSys);
        o["updated"] = updated;
        o["writtenBy"] = new JArray(scopes);
        if (updated)
        {   // what the update script's expression reads; In.Initial.* only = it does not depend on age (the spawn value already contains the module)
            var ins = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var k in keys)
            {
                var u = updateOuts.Get(k);
                if (u != null && !(u.Op == "v" && u.Name == "In." + k.Substring(2))) ins.UnionWith(Folder.Inputs(u));
            }
            o["updateInputs"] = new JArray(ins);
            o["updateAgeIndependent"] = ins.All(i => i.StartsWith("In.Initial.", StringComparison.Ordinal) || env.ContainsKey(i));
            // a spawn value the update script then changes with age (ScaleMeshSize: Scale 0 in the birth frame,
            // then ScaleXYZ x a curve) is the birth frame only, not constant: atAge / the tables carry it over age.
            if ((bool)o["constant"] && !(bool)o["updateAgeIndependent"]) { o["constant"] = false; o["birthFrameOnly"] = true; }
        }
        return o;
    }

    // ------------------------------------------------------------------ v2: what the material reads from the particle

    // (json key, binding property, default attribute, role). Color defaults to white; an absent dynamic parameter
    // leaves the material's own Dynamic Parameter defaults, so it has no value here.
    static readonly (string key, string prop, string attr, string role)[] MaterialKeys =
    {
        ("color", "ColorBinding", "Color", "Color"),
        ("dynamic0", "DynamicMaterialBinding", "DynamicMaterialParameter", "Dynamic"),
        ("dynamic1", "DynamicMaterial1Binding", "DynamicMaterialParameter1", "Dynamic"),
        ("dynamic2", "DynamicMaterial2Binding", "DynamicMaterialParameter2", "Dynamic"),
        ("dynamic3", "DynamicMaterial3Binding", "DynamicMaterialParameter3", "Dynamic"),
        ("cameraOffset", "CameraOffsetBinding", "CameraOffset", "CameraOffset"),   // cm toward the camera (CameraOffset module)
    };
    // role -> value of an attribute the particle does not have. Color: white; v4: zero where an absent attribute reads as
    // zero. Roles not listed (Dynamic, SpriteSize, RibbonWidth, ids, custom vectors): unknown here, no value.
    static readonly Dictionary<string, double[]> RoleDefaultsV2 = new()
    {
        ["Color"] = new[] { 1.0, 1, 1, 1 }, ["Position"] = new[] { 0.0, 0, 0 }, ["Velocity"] = new[] { 0.0, 0, 0 },
        ["SpriteRotation"] = new[] { 0.0 }, ["SubImageIndex"] = new[] { 0.0 }, ["RibbonTwist"] = new[] { 0.0 }, ["CameraOffset"] = new[] { 0.0 },
    };

    /// <summary>A double (curve sample) -> float32 JSON number; null when not finite.</summary>
    static JToken F32Num(double x)
    {
        if (!double.IsFinite(x)) return JValue.CreateNull();
        double v = Bits.F32(Bits.OfFloat(x));
        return double.IsFinite(v) ? new JValue(ShortF32(v)) : JValue.CreateNull();
    }

    static double[][] LutColumns(double[] lut, int ch, int n) =>
        Enumerable.Range(0, ch).Select(c => Enumerable.Range(0, n + 1).Select(k => lut[k * ch + c]).ToArray()).ToArray();

    /// <summary>Curves whose LUT is flat in every channel -> their value per channel.</summary>
    static Dictionary<string, double[]> FlatCurves(Dictionary<string, JObject> curveDis)
    {
        var outMap = new Dictionary<string, double[]>();
        foreach (var (label, di) in curveDis)
        {
            var (lut, ch, n) = Curves.Lut(di);
            if (lut.Length == 0 || n < 0) continue;
            var cols = LutColumns(lut, ch, n);
            if (cols.All(c => c.Min() == c.Max())) outMap[label] = cols.Select(c => c[0]).ToArray();
        }
        return outMap;
    }

    /// <summary>Curve calls still present in the expressions -> rows {call, t0, t1, min, max}, sorted by call.</summary>
    static JArray CurveRows(IEnumerable<Expr> exprs, Dictionary<string, JObject> curveDis)
    {
        var labels = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var e in exprs.Where(e => e != null))
            foreach (var i in Folder.Inputs(e))
                if (i.StartsWith("call:") && curveDis.ContainsKey(i.Substring(5))) labels.Add(i.Substring(5));
        var rows = new JArray();
        foreach (var label in labels)
        {
            var di = curveDis[label];
            var (lut, ch, n) = Curves.Lut(di);
            if (lut.Length == 0 || n < 0) continue;
            var cols = LutColumns(lut, ch, n);
            var pp = di["Properties"];
            double tmin = pp?["LUTMinTime"] != null ? (double)pp["LUTMinTime"] : 0.0, inv = pp?["LUTInvTimeRange"] != null ? (double)pp["LUTInvTimeRange"] : 1.0;
            var table = new JArray();
            for (int k = 0; k <= n; k++) table.Add(new JArray(Enumerable.Range(0, ch).Select(c => F32Num(lut[k * ch + c]))));
            string input = null;
            foreach (var e in exprs.Where(e => e != null)) { input = CurveInput(e, label, new HashSet<Expr>(ReferenceEqualityComparer.Instance)); if (input != null) break; }
            rows.Add(new JObject
            {
                ["call"] = label,
                ["t0"] = new JArray(Curves.Sample(di, 0.0).Select(F32Num)), ["t1"] = new JArray(Curves.Sample(di, 1.0).Select(F32Num)),
                ["min"] = new JArray(cols.Select(c => F32Num(c.Min()))), ["max"] = new JArray(cols.Select(c => F32Num(c.Max()))),
                // the whole baked LUT: sample k at input lutTime[0] + k / (n) * (lutTime[1] - lutTime[0]), linear between, clamped
                ["lutTime"] = double.IsFinite(inv) && inv != 0 ? new JArray(F32Num(tmin), F32Num(tmin + 1.0 / inv)) : JValue.CreateNull(),
                ["lut"] = table,
                ["input"] = input,
            });
        }
        return rows;
    }

    /// <summary>The variable a curve call reads when its input is a plain variable (In.NormalizedAge ...), else null.</summary>
    static string CurveInput(Expr e, string label, HashSet<Expr> seen)
    {
        if (e == null || !seen.Add(e)) return null;
        if (e.Op == "call" && e.Name == label && e.Args.Length == 1 && e.Args[0].Op == "v") return e.Args[0].Name.Replace("PREV_", "");
        foreach (var a in e.Args) { var r = CurveInput(a, label, seen); if (r != null) return r; }
        return null;
    }

    static JObject MaterialObject(string attr) => new()
    {
        ["attribute"] = attr, ["source"] = null, ["value"] = null, ["constant"] = false, ["userDefaults"] = new JArray(),
        ["systemValues"] = new JArray(), ["flatCurves"] = new JArray(), ["updated"] = false, ["writtenBy"] = new JArray(),
        ["curves"] = new JArray(), ["updateCurves"] = new JArray(),
    };

    /// <summary>v2 material input: like AttrEntry, plus System.* values and flat curves folded in, and the curves left
    /// over listed (curves: in the first-frame value; updateCurves: in what the update script writes later).
    /// null when the spawn script never writes the attribute.</summary>
    static JObject MaterialEntry(string attr, string[] comps, char kind, Outputs spawnOuts, Outputs updateOuts,
        Dictionary<string, EnvValue> userEnv, Dictionary<string, EnvValue> sysEnv, Dictionary<string, double[]> flat,
        Dictionary<string, JObject> spawnCurves, Dictionary<string, JObject> updateCurves, JArray runtime, string label)
    {
        var keys = comps.Select(c => $"{kind}:{attr}{(c != "" ? "." + c : "")}").ToArray();
        var raw = keys.Select(spawnOuts.Get).ToArray();
        if (raw.All(v => v == null)) return null;
        var env = new Dictionary<string, EnvValue>(userEnv);
        foreach (var (k, v) in sysEnv) env[k] = v;
        var memo = new Dictionary<Expr, Expr>(ReferenceEqualityComparer.Instance);
        var sub = raw.Select(v => v == null ? null : Folder.Substitute(v, env, memo, flat)).ToArray();
        var vals = sub.Select(v => Number(v, kind)).ToArray();
        var used = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var v in raw.Where(v => v != null)) used.UnionWith(Folder.Inputs(v));
        for (int k = 0; k < comps.Length; k++)
        {
            if (!IsNull(vals[k])) continue;
            IEnumerable<string> ins = raw[k] == null ? new[] { "unwritten" } : Folder.Inputs(sub[k]);
            if (!ins.Any()) ins = new[] { "non-finite" };
            runtime.Add(RuntimeRow(attr + (comps[k] != "" ? "." + comps[k] : ""), label, ins));
        }
        var upd = keys.Select(k => { var u = updateOuts.Get(k); return u != null && !(u.Op == "v" && u.Name == "In." + k.Substring(2)) ? u : null; }).ToArray();
        var o = MaterialObject(attr);
        o["source"] = "spawn";
        o["value"] = new JArray(vals);
        o["constant"] = vals.All(v => !IsNull(v));
        o["userDefaults"] = new JArray(used.Where(userEnv.ContainsKey));
        o["systemValues"] = new JArray(used.Where(sysEnv.ContainsKey));
        o["flatCurves"] = new JArray(used.Where(i => i.StartsWith("call:") && flat.ContainsKey(i.Substring(5))).Select(i => i.Substring(5)));
        o["updated"] = upd.Any(u => u != null);
        o["writtenBy"] = new JArray(new SortedSet<string>(raw.Where(v => v != null && v.Scope != null).Select(v => v.Scope), StringComparer.Ordinal));
        o["curves"] = CurveRows(sub, spawnCurves);
        o["updateCurves"] = CurveRows(upd.Select(u => u == null ? null : Folder.Substitute(u, env, null, flat)), updateCurves);
        var aff = new JArray();
        for (int k = 0; k < comps.Length; k++) aff.Add(AffineOf(sub[k], vals[k], env, flat, kind));
        if (aff.Any(x => !IsNull(x))) o["affine"] = aff;
        return o;
    }

    /// <summary>A component that stays symbolic in exactly one plain input X and is affine in it (checked at X = 0, 1, 2):
    /// {input, offset = f(0), slope = f(1) - f(0)}, e.g. RibbonU0Override = System.TraveledDistance / 150. Same as niagara_vm.py affine_of.</summary>
    static JToken AffineOf(Expr e, JToken n, Dictionary<string, EnvValue> env, Dictionary<string, double[]> flat, char kind)
    {
        if (e == null || !IsNull(n)) return JValue.CreateNull();
        var ins = Folder.Inputs(e).ToList();
        if (ins.Count != 1) return JValue.CreateNull();
        string x = ins[0];
        if (x.StartsWith("call:") || x.EndsWith("?")) return JValue.CreateNull();
        var f = new double[3];
        for (int t = 0; t < 3; t++)
        {
            var env2 = new Dictionary<string, EnvValue>(env) { [x] = new EnvValue(t, false) };
            var v = Number(Folder.Substitute(e, env2, null, flat), kind);
            if (IsNull(v)) return JValue.CreateNull();
            f[t] = (double)v;
        }
        if (Math.Abs((f[2] - f[1]) - (f[1] - f[0])) > 1e-4 * Math.Max(1.0, Math.Abs(f[1] - f[0]))) return JValue.CreateNull();
        return new JObject { ["input"] = x, ["offset"] = f[0], ["slope"] = f[1] - f[0] };
    }

    /// <summary>Every value the system spawn / update scripts write (System.*, and per emitter &lt;Emitter&gt;.*), run with
    /// In.User.* set to the defaults (spawn first, update overrides). null = does not fold. Particle scripts read these
    /// from their parameter store.</summary>

    const string BoundNote = "materialParameters: the renderer's MaterialParameterBindings (material parameter <- Niagara variable). value = the variable as the system scripts leave it (spawn value, update script on top; a pass-through update keeps the spawn value), User.* defaults and System.* values folded; constant false = it depends on the emitter's age: atAge gives it at 5 emitter times (seconds, 0 .. the end of the longest curve it reads, default 1 s; In.*.Age / LoopedAge = t, CurrentLoopDuration = that end, DeltaTime 0). source 'unwritten' = no script writes it (the variable keeps its default, which the cooked data does not hold): the material keeps its own value";

    static readonly Dictionary<string, int> BoundOrder = new() { [""] = 0, ["x"] = 1, ["y"] = 2, ["z"] = 3, ["w"] = 4, ["r"] = 1, ["g"] = 2, ["b"] = 3, ["a"] = 4 };

    static string BoundType(JToken b)
    {
        string name = (string)b["NiagaraVariable"]?["TypeDef"]?["ClassStructOrEnum"]?["ObjectName"] ?? "";
        return name.Contains('\'') ? name.Split('\'')[1] : name;
    }

    /// <summary>The renderer's MaterialParameterBindings with the value of each bound Niagara variable (see BoundNote). Same as niagara_vm.py bound_parameters.</summary>
    static JArray BoundParameters(JObject rprops, Dictionary<string, EnvValue> env, Dictionary<string, EnvValue> sysEnv,
                                  Dictionary<string, (Expr e, char kind)> sysExprs, Dictionary<string, JObject> sysCurves)
    {
        var result = new JArray();
        var allEnv = new Dictionary<string, EnvValue>(env);
        foreach (var (k, v) in sysEnv) allEnv[k] = v;
        foreach (var b in rprops["MaterialParameterBindings"] as JArray ?? new JArray())
        {
            string v0 = (string)b["NiagaraVariable"]?["Name"] ?? "";
            string res = (string)b["ResolvedNiagaraVariable"]?["Name"] ?? v0;
            var ent = new JObject { ["parameter"] = b["MaterialParameterName"]?.DeepClone() ?? JValue.CreateNull(), ["variable"] = v0, ["resolved"] = res, ["type"] = BoundType(b) };
            int Ord(string k, string pre) => BoundOrder.GetValueOrDefault(k.Length > pre.Length ? k.Substring(pre.Length + 1) : "", 9);
            var comps = sysExprs.Keys.Where(k => k == res || k.StartsWith(res + ".", StringComparison.Ordinal)).OrderBy(k => Ord(k, res)).ThenBy(k => k, StringComparer.Ordinal).ToList();
            if (comps.Count > 0)
            {
                var subs = comps.Select(k => Folder.Substitute(sysExprs[k].e, allEnv, null)).ToList();
                var vals = subs.Select((s, i) => Number(s, sysExprs[comps[i]].kind)).ToList();
                ent["source"] = "systemScript";
                ent["value"] = new JArray(vals);
                bool constant = vals.All(x => !IsNull(x));
                ent["constant"] = constant;
                if (!constant)
                {
                    var labels = new SortedSet<string>(StringComparer.Ordinal);
                    foreach (var s in subs) foreach (var i in Folder.Inputs(s)) if (i.StartsWith("call:") && sysCurves.ContainsKey(i.Substring(5))) labels.Add(i.Substring(5));
                    double end = 1.0; var ends = new List<double>();
                    foreach (var lab in labels)
                    {
                        var di = sysCurves[lab];
                        double tmin = di["Properties"]?["LUTMinTime"] != null ? (double)di["Properties"]["LUTMinTime"] : 0.0;
                        double inv = di["Properties"]?["LUTInvTimeRange"] != null ? (double)di["Properties"]["LUTInvTimeRange"] : 1.0;
                        if (double.IsFinite(inv) && inv > 0) ends.Add(tmin + 1.0 / inv);
                    }
                    if (ends.Count > 0) end = ends.Max();
                    var times = new JArray(); var rows = new JArray(); var left = new SortedSet<string>(StringComparer.Ordinal);
                    for (int i = 0; i < 5; i++)
                    {
                        double t = end * i / 4;
                        times.Add(ShortF32(t));
                        var e2 = new Dictionary<string, EnvValue>(allEnv);
                        foreach (var s in subs)
                            foreach (var nm in Folder.Inputs(s))
                            {
                                if (!nm.StartsWith("In.")) continue;
                                if (nm.EndsWith(".Age") || nm.EndsWith(".LoopedAge")) e2[nm] = new EnvValue(t, false);
                                else if (nm.EndsWith(".NormalizedLoopAge")) e2[nm] = new EnvValue(i / 4.0, false);
                                else if (nm.EndsWith(".CurrentLoopDuration")) e2[nm] = new EnvValue(end, false);
                            }
                        e2["Engine.DeltaTime"] = new EnvValue(0.0, false);
                        var rec = new AgeEval.Record(); var memo = new Dictionary<Expr, Expr>(ReferenceEqualityComparer.Instance);
                        var row = new JArray();
                        for (int c = 0; c < subs.Count; c++)
                        {
                            var r = AgeEval.Evaluate(subs[c], e2, sysCurves, rec, memo);
                            var nv = Number(r, sysExprs[comps[c]].kind);
                            row.Add(nv);
                            if (IsNull(nv)) left.UnionWith(Folder.Inputs(r));
                        }
                        rows.Add(row);
                    }
                    ent["atAge"] = new JObject { ["times"] = times, ["values"] = rows, ["inputsLeft"] = new JArray(left) };
                }
            }
            else if (v0.StartsWith("User."))
            {
                var uk = env.Keys.Where(k => k == v0 || k.StartsWith(v0 + ".", StringComparison.Ordinal)).OrderBy(k => Ord(k, v0)).ThenBy(k => k, StringComparer.Ordinal).ToList();
                ent["source"] = uk.Count > 0 ? "userDefault" : "unwritten";
                ent["value"] = uk.Count > 0 ? new JArray(uk.Select(k => env[k].IsInt ? new JValue((long)env[k].Value) : new JValue(env[k].Value))) : JValue.CreateNull();
                ent["constant"] = uk.Count > 0;
            }
            else { ent["source"] = "unwritten"; ent["value"] = JValue.CreateNull(); ent["constant"] = false; }
            result.Add(ent);
        }
        return result;
    }

    /// <summary>A system output that is a curve of the camera distance (System.Distance02 = Curve(|camera - system|), a distance
    /// compensation of the sizes): the script's own "distance &lt; 1e-5 -> 1" branch gives the curve input 1 at distance 0, so the
    /// value for a camera at the effect is the curve at 1 (clamped to its first sample). Same as niagara_vm.py camera_distance_value.</summary>
    const string RibbonAgesNote = "steady state of one ribbon: its particles from the newest (head, age 0) to the oldest, one spawn step apart, ages below the lifetime; normalizedAges = age / lifetime. Spawn step: rate = IntervalDt, per-frame spawn = 1/30 s (frame rate assumed), burst = all at age 0. null when the spawn step or the lifetime is not a number";
    const int RibbonMaxParticles = 256;

    /// <summary>Normalized ages of a ribbon's particles at one moment (see RibbonAgesNote). Same as niagara_vm.py ribbon_ages.</summary>
    static JToken RibbonAges(JArray spawn, JToken lifetimeTok)
    {
        if (lifetimeTok == null || lifetimeTok.Type == JTokenType.Null) return JValue.CreateNull();
        double lifetime = (double)lifetimeTok;
        if (lifetime <= 0) return JValue.CreateNull();
        foreach (var row in spawn.OfType<JObject>())
        {
            var cntT = row["count"]; var dtT = row["intervalDt"];
            double? cnt = cntT == null || cntT.Type == JTokenType.Null ? null : (double)cntT;
            double? dt = dtT == null || dtT.Type == JTokenType.Null ? null : (double)dtT;
            string mode = (string)row["mode"], module = (string)row["module"] ?? "";
            string src; double? step; double? per;
            if (mode == "burst") { src = "burst"; step = null; per = cnt; }
            else if (mode == "rate" && dt is > 0) { src = "rate"; step = dt; per = 1; }
            else if (module.Contains("PerFrame")) { src = "perFrame"; step = AgeEval.DeltaTime; per = cnt; }
            else continue;
            if (per == null || per <= 0) continue;
            var ages = new List<double>();
            if (step == null) for (int i = 0; i < Math.Min((int)per, RibbonMaxParticles); i++) ages.Add(0.0);
            else
                for (int k = 0; k * step.Value < lifetime && ages.Count < RibbonMaxParticles; k++)
                    for (int j = 0; j < Math.Min((int)per, RibbonMaxParticles - ages.Count); j++) ages.Add(k * step.Value / lifetime);
            return new JObject
            {
                ["source"] = src, ["step"] = step is { } s ? ShortF32(Bits.F32(Bits.OfFloat(s))) : JValue.CreateNull(), ["lifetime"] = lifetimeTok.DeepClone(),
                ["normalizedAges"] = new JArray(ages.Select(a => ShortF32(Bits.F32(Bits.OfFloat(a))))), ["note"] = RibbonAgesNote,
            };
        }
        return JValue.CreateNull();
    }

    static readonly string[] SystemAgeInputs = { "In.Engine.System.Age", "In.System.Age" };
    const string SystemAgeNote = "system age 0 (the effect just started): a value of Engine.System.Age, e.g. a curve over the effect's life";
    const double CameraDistance = 500.0;   // cm: assumed camera distance for values that depend on it (a typical gameplay camera, 5 m)
    const string CameraNote = "camera 500 cm from the effect: GlobalCameraPosAndRadius = (500, 0, 0), the system dataset inputs (In.ds1.*, its position) 0, curves sampled";

    static (double val, JObject note)? CameraDistanceValue(Script sc, Expr v)
    {
        var cur = v.Op == "out" ? v.Args[0] : v;
        if (cur.Op != "call" || !cur.Name.Contains('.')) return null;
        if (!Folder.Inputs(cur).Any(i => i.Contains("GlobalCameraPosAndRadius"))) return null;
        if (!sc.CurvesUsed.TryGetValue(cur.Name, out var di)) return null;
        double tmin = di["Properties"]?["LUTMinTime"] != null ? (double)di["Properties"]["LUTMinTime"] : 0.0;
        double inv = di["Properties"]?["LUTInvTimeRange"] != null ? (double)di["Properties"]["LUTInvTimeRange"] : 1.0;
        if (!double.IsFinite(inv) || inv == 0) return null;
        int idx = v.Op == "out" ? v.Index : 0;
        var first = Curves.Sample(di, CameraDistance);
        if (first == null || idx >= first.Length) return null;
        double rng = 1.0 / inv;
        var pts = new JArray();
        for (int k = 0; k < 7; k++)
        {
            double t = tmin + rng * k / 6;
            pts.Add(new JArray(ShortF32(t), ShortF32(Curves.Sample(di, t)[idx])));
        }
        return (first[idx], new JObject
        {
            ["curve"] = cur.Name, ["assumed"] = CameraNote,
            ["value"] = ShortF32(first[idx]), ["inputRangeCm"] = new JArray(ShortF32(tmin), ShortF32(tmin + rng)), ["curveAtDistanceCm"] = pts,
        });
    }

    static Dictionary<string, EnvValue?> SystemOutputs(JArray exports, JToken scd, Dictionary<string, EnvValue> env, JArray notes = null,
                                                       Dictionary<string, (Expr e, char kind)> exprs = null, Dictionary<string, JObject> curves = null)
    {
        var inputs = env.Where(p => p.Key.StartsWith("User.")).ToDictionary(p => "In." + p.Key, p => p.Value);
        var vals = new Dictionary<string, EnvValue?>();
        var last = new Dictionary<string, (Expr e, char kind)>(); var allCurves = new Dictionary<string, JObject>();
        foreach (var (usage, key) in new[] { ("SystemSpawnScript", "SpawnInstanceParamsDataSetCompiledData"), ("SystemUpdateScript", "UpdateInstanceParamsDataSetCompiledData") })
            foreach (var e in exports.OfType<JObject>())
            {
                if ((string)e["Type"] != "NiagaraScript" || !((string)e["Properties"]?["Usage"] ?? "").EndsWith(usage)) continue;
                (List<string>, List<string>)? ds1;
                try { ds1 = NiagaraTypes.DatasetLayout(scd?[key]?["Variables"] as JArray ?? new JArray()); }
                catch (KeyNotFoundException) { ds1 = null; }
                var sc = new Script(e, exports, ds1);
                var o = sc.Run(inputs);
                foreach (var (cl, cd) in sc.CurvesUsed) allCurves[cl] = cd;
                if (curves != null) foreach (var (cl, cd) in sc.CurvesUsed) curves[cl] = cd;
                foreach (var k in o.Order)
                {
                    var ex = o.Get(k);
                    if (ex != null && ex.Op == "v" && ex.Name == "In." + k.Substring(2) && vals.ContainsKey(k.Substring(2))) continue;  // update passes the value through: the spawn value stays
                    if (exprs != null && ex != null) exprs[k.Substring(2)] = (ex, k[0]);
                    var n = Number(ex, k[0]);
                    if (IsNull(n) && k[0] == 'f' && ex != null && CameraDistanceValue(sc, ex) is { } cam)
                    {
                        n = ShortF32(cam.val);
                        if (notes != null)
                        {
                            var note = new JObject { ["name"] = k.Substring(2) };
                            foreach (var pr in cam.note.Properties()) note[pr.Name] = pr.Value;
                            notes.Add(note);
                        }
                    }
                    else if (IsNull(n) && k[0] == 'f' && ex != null)
                    {   // any other value of the camera distance (System.0_Distance, sizes scaled by it): camera at the effect
                        var ins = Folder.Inputs(ex).ToList();
                        if (ins.Any(i => i.Contains("GlobalCameraPosAndRadius")))
                        {
                            var cenv = ins.Where(i => i.Contains("GlobalCameraPosAndRadius") || i.StartsWith("In.ds1.") || i.StartsWith("In.Engine.Owner.Position")).ToDictionary(i => i, i => new EnvValue(i.EndsWith("GlobalCameraPosAndRadius.r") ? CameraDistance : 0.0, false));
                            var r = Number(AgeEval.Evaluate(ex, cenv, sc.CurvesUsed, new AgeEval.Record(), new Dictionary<Expr, Expr>(ReferenceEqualityComparer.Instance)), 'f');
                            if (!IsNull(r))
                            {
                                n = r;
                                notes?.Add(new JObject { ["name"] = k.Substring(2), ["assumed"] = CameraNote, ["value"] = r });
                            }
                        }
                    }
                    vals[k.Substring(2)] = IsNull(n) ? null : k[0] == 'i' ? new EnvValue((long)n, true) : new EnvValue((double)n, false);
                    if (ex != null) last[k.Substring(2)] = (ex, k[0]);
                }
            }
        // values that read other values of the previous frame (In.System.X): plug in the folded ones (steady state), a few passes
        for (int pass = 0; pass < 3; pass++)
        {
            var env2 = vals.Where(p => p.Value.HasValue).ToDictionary(p => "In." + p.Key, p => p.Value.Value);
            foreach (var a in SystemAgeInputs) env2[a] = new EnvValue(0.0, false);
            bool changed = false;
            foreach (var (name, (e, kd)) in last)
            {
                if (vals.TryGetValue(name, out var have) && have.HasValue) continue;
                var r = Number(AgeEval.Evaluate(e, env2, allCurves, new AgeEval.Record(), new Dictionary<Expr, Expr>(ReferenceEqualityComparer.Instance)), kd);
                if (IsNull(r)) continue;
                vals[name] = kd == 'i' ? new EnvValue((long)r, true) : new EnvValue((double)r, false);
                changed = true;
                if (notes != null && Folder.Inputs(e).Any(i => SystemAgeInputs.Contains(i)))
                    notes.Add(new JObject { ["name"] = name, ["assumed"] = SystemAgeNote, ["value"] = r });
            }
            if (!changed) break;
        }
        return vals;
    }

    /// <summary>The folded outputs whose name starts with prefix, sorted by name.</summary>
    static SortedDictionary<string, EnvValue> Folded(Dictionary<string, EnvValue?> all, string prefix)
    {
        var result = new SortedDictionary<string, EnvValue>(StringComparer.Ordinal);
        foreach (var (k, v) in all) if (v.HasValue && k.StartsWith(prefix)) result[k] = v.Value;
        return result;
    }

    static JObject EnvJson(IEnumerable<KeyValuePair<string, EnvValue>> vals)
    {
        var o = new JObject();
        foreach (var (k, v) in vals) o[k] = v.IsInt ? new JValue((long)v.Value) : new JValue(v.Value);
        return o;
    }

    // ------------------------------------------------------------------ the document

    static (JObject doc, JObject tables) BuildCore(JArray exports, bool useUserDefaults, int tableAges,
                                                   List<(string name, double value)> userOverrides = null, JObject userBlock = null)
    {
        var tables = new JArray();
        var system = exports.OfType<JObject>().FirstOrDefault(e => (string)e["Type"] == "NiagaraSystem");
        var envOrder = new List<string>();
        var env = system != null && useUserDefaults ? UserDefaults(system, envOrder) : new Dictionary<string, EnvValue>();
        var userJson = new JObject();
        foreach (var n in envOrder) userJson[n] = env[n].IsInt ? new JValue((long)env[n].Value) : new JValue(ShortF32(env[n].Value));
        foreach (var (n, v) in userOverrides ?? new List<(string, double)>()) env[n] = new EnvValue(v, false);   // a DataAsset's User.* values (UserParams)
        var doc = new JObject
        {
            ["format"] = Format, ["version"] = Version, ["minorVersion"] = MinorVersion, ["generator"] = "WuwaExtract.Niagara.NiagaraTransforms",
            ["system"] = (string)system?["Name"], ["userDefaults"] = userJson,
        };
        if (userBlock != null) doc["userParameters"] = userBlock;
        doc["emitters"] = new JArray(); doc["errors"] = new JArray();
        var errorsTop = (JArray)doc["errors"];

        // the system update script writes each emitter's spawn info (Count, IntervalDt) into dataset 1
        var scd = system?["Properties"]?["SystemCompiledData"];
        Outputs sysUpdate = Outputs.Empty;
        foreach (var e in exports.OfType<JObject>())
        {
            string usage = (string)e["Properties"]?["Usage"] ?? "";
            if ((string)e["Type"] != "NiagaraScript" || !usage.EndsWith("SystemUpdateScript")) continue;
            try
            {
                (List<string>, List<string>)? ds1;
                try { ds1 = NiagaraTypes.DatasetLayout(scd?["UpdateInstanceParamsDataSetCompiledData"]?["Variables"] as JArray ?? new JArray()); }
                catch (KeyNotFoundException) { ds1 = null; }
                sysUpdate = new Script(e, exports, ds1).Run();
            }
            catch (Exception x) { errorsTop.Add($"SystemUpdateScript: {x.GetType().Name}: {x.Message}"); }
        }
        Dictionary<string, EnvValue?> sysAll;
        var camNotes = new JArray();
        var sysExprs = new Dictionary<string, (Expr e, char kind)>(); var sysCurves = new Dictionary<string, JObject>();
        try { sysAll = SystemOutputs(exports, scd, env, camNotes, sysExprs, sysCurves); }
        catch (Exception x) { sysAll = new Dictionary<string, EnvValue?>(); camNotes = new JArray(); sysExprs.Clear(); sysCurves.Clear(); errorsTop.Add($"systemValues: {x.GetType().Name}: {x.Message}"); }
        var sysVals = Folded(sysAll, "System.");
        var sysEnv = new Dictionary<string, EnvValue>(sysVals);
        doc["systemValues"] = EnvJson(sysVals);
        if (camNotes.Count > 0) doc["assumedValues"] = camNotes;
        doc["materialParametersNote"] = BoundNote;
        doc["evaluation"] = AgeEval.Document(ShortF32);
        doc["particlesEvaluation"] = NiagaraParticles.Document();
        doc["spawnerNotes"] = new JObject { ["loop"] = NiagaraSpawner.LoopNote, ["rate"] = NiagaraSpawner.RateNote, ["motion"] = NiagaraSpawner.MotionNote };
        Dictionary<string, NiagaraParticles.Schedule> schedules = null;   // v5: spawn schedule of every emitter, made on first need
        bool flagOwner = false, flagIntegrated = false, flagTime = false, flagLod = false;                     // v5.1: from the age evaluations
        bool flagEvent = false, flagPerUnit = false, flagEmitterAge = false, flagCustom = false;                                                                                 // v5.3: event-spawned emitters

        // emitters in EmitterHandles order (fallback: every NiagaraEmitter export)
        var handles = new List<(string name, int? idx, bool enabled)>();
        foreach (var h in system?["Properties"]?["EmitterHandles"] as JArray ?? new JArray())
            handles.Add(((string)G(h, "Name"), RefIndex(G(h, "Instance")), Flag(G(h, "bIsEnabled"), true)));
        if (handles.Count == 0)
            for (int k = 0; k < exports.Count; k++)
                if ((string)exports[k]["Type"] == "NiagaraEmitter") handles.Add(((string)exports[k]["Name"], k, true));

        // v5.3: event spawns (NiagaraParticles.EventNote): handle ids, the schedules on first need, the source particles' deaths
        JObject EmitterProps(int? i) => i != null && i < exports.Count ? exports[i.Value]["Properties"] as JObject ?? new JObject() : new JObject();
        string EmitterName(string h, int? i) => EmitterProps(i)["UniqueEmitterName"] != null ? (string)EmitterProps(i)["UniqueEmitterName"] : h;
        var handleIds = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var h in system?["Properties"]?["EmitterHandles"] as JArray ?? new JArray())
            handleIds[((string)G(h, "Id") ?? "").ToUpperInvariant()] = EmitterName((string)G(h, "Name"), RefIndex(G(h, "Instance")));
        var byName = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (h, i, _) in handles)
            if (i != null && i < exports.Count) byName[EmitterName(h, i)] = i.Value;
        Dictionary<string, NiagaraSpawner.EmitterRun> runs = null;   // 5.7: loop and spawn rates of every emitter, on first need
        Dictionary<string, NiagaraSpawner.EmitterRun> Runs()
        {
            if (runs == null)
            {
                var names = handles.Where(h => h.idx != null && h.idx < exports.Count).Select(h => EmitterName(h.name, h.idx)).ToList();
                try { runs = NiagaraSpawner.Run(names, NiagaraParticles.SystemScripts(exports, scd, env), sysAll, Number, ShortF32); }
                catch (Exception x) { runs = new Dictionary<string, NiagaraSpawner.EmitterRun>(); errorsTop.Add($"loop: {x.GetType().Name}: {x.Message}"); }
            }
            return runs;
        }
        Dictionary<string, NiagaraParticles.Schedule> Schedules()
        {
            if (schedules == null)
            {
                var names = handles.Where(h => h.idx != null && h.idx < exports.Count).Select(h => EmitterName(h.name, h.idx)).ToList();
                schedules = NiagaraParticles.SpawnSchedule(names, NiagaraParticles.SystemScripts(exports, scd, env), sysAll, Number);
            }
            return schedules;
        }
        bool Generates(string src, string ev)
        {
            var sp = EmitterProps(byName.TryGetValue(src, out var i) ? i : null);
            return new[] { "SpawnScriptProps", "UpdateScriptProps" }.Any(k => (sp[k]?["EventGenerators"] as JArray ?? new JArray()).Any(g => (string)g["ID"] == ev));
        }
        var deathsMemo = new Dictionary<string, (List<(double t0, double t1, int uid)> lives, string reason)>(StringComparer.Ordinal);
        bool HasRibbon(string n)        // 5.4: the emitter draws a ribbon renderer
        {
            foreach (var r in EmitterProps(byName.TryGetValue(n, out var i) ? i : null)["RendererProperties"] as JArray ?? new JArray())
                if (RefIndex(r) is int ri && ri < exports.Count && (string)exports[ri]["Type"] == "NiagaraRibbonRendererProperties") return true;
            return false;
        }
        var eventMemo = new Dictionary<string, (NiagaraParticles.Schedule schedule, List<NiagaraParticles.EventHandler> handlers)>(StringComparer.Ordinal);
        NiagaraParticles.Schedule ScheduleOf(string n, int depth = 0)
        {
            var hs = NiagaraParticles.EventHandlers(EmitterProps(byName.TryGetValue(n, out var i) ? i : null), handleIds);
            if (hs.Count == 0) return Schedules().GetValueOrDefault(n);
            if (!eventMemo.ContainsKey(n))
                eventMemo[n] = (NiagaraParticles.EventBatches(n, hs, Schedules(), src => LivesOf(src, depth + 1), Generates, ShortF32,
                                                              HasRibbon(n) ? NiagaraParticles.EventRibbonCap : NiagaraParticles.Cap,
                                                              (src, ev) => CustomEvent(src, ev, depth + 1)), hs);
            return eventMemo[n].schedule;
        }
        // (spawn time, death time = spawn time + lifetime) of the source emitter's particles, sorted by death
        (List<(double t0, double t1, int uid)> lives, string reason) LivesOf(string src, int depth)
        {
            if (deathsMemo.TryGetValue(src, out var have)) return have;
            if (depth > 4) return (null, "event chain deeper than 4 emitters");
            deathsMemo[src] = (null, "event cycle");
            var sp = EmitterProps(byName.TryGetValue(src, out var i) ? i : null);
            int? si = RefIndex(G(sp["SpawnScriptProps"], "Script"));
            var sched = ScheduleOf(src, depth);
            if (si == null || si >= exports.Count || sched == null || sched.Error != null)
                return deathsMemo[src] = (null, $"source {src}: {(sched == null ? "no spawn script" : sched.Error ?? "no spawn script")}");
            var s = new Script((JObject)exports[si.Value], exports);
            var o = s.Run();
            var baseEnv = new Dictionary<string, EnvValue>(env);
            foreach (var (k, v) in sysEnv) baseEnv[k] = v;
            foreach (var (k, v) in Folded(sysAll, src + ".")) baseEnv[k] = v;
            var times = new List<(double t0, double t1, int uid)>();
            foreach (var b in sched.Batches)
                for (int j = 0; j < b.Count; j++)
                {
                    int u = b.Total + j;
                    var ev = new AgeEvaluator(src, baseEnv, o, Outputs.Empty, s.CurvesUsed, new Dictionary<string, JObject>(), Number, ShortF32,
                                              NiagaraParticles.ParticleEnv(src, b, j), (tag, pc) => NiagaraParticles.DrawUnit(NiagaraParticles.RandomSeed, tag, pc, u));
                    if (ev.LifetimeFrom != "spawn") return deathsMemo[src] = (null, $"source {src}: lifetime does not fold");
                    double t0 = b.Time + b.InterpStartDt + b.IntervalDt * j;
                    times.Add((t0, t0 + ev.Lifetime, u));
                }
            times = times.OrderBy(x => x.t1).ThenBy(x => x.uid).ToList();   // stable, as Python's sorted
            return deathsMemo[src] = (times, null);
        }

        // 5.6: custom events (NiagaraParticles.CustomEventNote): the kind from the source's event-dataset write conditions
        bool IsTrue(Expr e) => e != null && e.IsConst && e.BitsVal != 0;
        bool IsFalse(Expr e) => e != null && e.IsConst && e.BitsVal == 0;
        (Script s, Outputs o) RunScript(JObject sp, string key)
        {
            int? si = RefIndex(G(sp[key], "Script"));
            if (si == null || si >= exports.Count) return (null, Outputs.Empty);
            var sc = new Script((JObject)exports[si.Value], exports);
            return (sc, sc.Run());
        }
        var customMemo = new Dictionary<string, (string kind, List<(int f, int uid, double t0, double t1)> hits, string reason)>(StringComparer.Ordinal);
        (string kind, List<(int f, int uid, double t0, double t1)> hits, string reason) CustomEvent(string src, string ev, int depth)
        {
            string mk = src + "|" + ev;
            if (customMemo.TryGetValue(mk, out var have)) return have;
            customMemo[mk] = (null, null, "event cycle");
            var sp = EmitterProps(byName.TryGetValue(src, out var i) ? i : null);
            int gens = new[] { "SpawnScriptProps", "UpdateScriptProps" }.Max(k => (sp[k]?["EventGenerators"] as JArray ?? new JArray()).Count);
            if (gens != 1) return customMemo[mk] = (null, null, $"the source writes {gens} event datasets; one is read");
            var (ss, _) = RunScript(sp, "SpawnScriptProps");
            var (us, _) = RunScript(sp, "UpdateScriptProps");
            Expr sw = ss?.Acquire.GetValueOrDefault(1), sk = ss?.Acquire.GetValueOrDefault(0), uw = us?.Acquire.GetValueOrDefault(1);
            if (IsTrue(sw) && (IsFalse(sk) || uw == null)) return customMemo[mk] = ("spawn", null, null);
            if (uw != null && AsyncTraceIn(uw) is { } tcall)
            {
                var (hits, reason) = TraceOf(src, tcall, depth);
                return customMemo[mk] = ("trace", hits, reason);
            }
            return customMemo[mk] = (null, null, "its write condition is neither a spawn-frame write nor a collision query");
        }
        static bool IsAsyncTrace(Expr c) => c.Op == "call" && c.Name.Contains("PerformCollisionQueryAsync") && c.Args.Length >= 10;
        static bool IsSyncTrace(Expr c) => c.Op == "call" && c.Name.Contains("PerformCollisionQuerySync") && c.Args.Length >= 9;
        // the async query whose CollisionValid output the event's write condition reads (directly or or-ed with a sync fallback)
        static Expr AsyncTraceIn(Expr e)
        {
            if (e.Op == "out" && e.Index == 1 && IsAsyncTrace(e.Args[0])) return e.Args[0];
            if (e.Op is "logic_or" or "bit_or") foreach (var a in e.Args) if (AsyncTraceIn(a) is { } c) return c;
            return null;
        }
        static bool HasTrace(Expr e, HashSet<Expr> seen = null)
        {
            seen ??= new HashSet<Expr>(ReferenceEqualityComparer.Instance);
            if (e == null || !seen.Add(e)) return false;
            if (e.Op == "call" && (IsAsyncTrace(e) || IsSyncTrace(e))) return true;
            return e.Args.Any(a => HasTrace(a, seen));
        }
        // the source particles of a trace event: per particle the frame its query is read (NiagaraParticles.CustomEventNote)
        (List<(int f, int uid, double t0, double t1)> hits, string reason) TraceOf(string src, Expr call, int depth)
        {
            if (depth > 4) return (null, "event chain deeper than 4 emitters");
            var sp = EmitterProps(byName.TryGetValue(src, out var i) ? i : null);
            var (ss, so) = RunScript(sp, "SpawnScriptProps");
            var (us, uo) = RunScript(sp, "UpdateScriptProps");
            var sched = ScheduleOf(src, depth);
            if (ss == null || us == null || sched == null || sched.Error != null)
                return (null, $"source {src}: {(sched == null ? "no spawn script" : sched.Error ?? "no spawn or update script")}");
            string idName = call.Args[1].Op == "v" ? call.Args[1].Name.Replace("PREV_", "") : null;
            var hook = NiagaraParticles.EventHandlers(sp, handleIds).Count > 0 ? EventHookFor(sp) : null;
            var baseEnv = new Dictionary<string, EnvValue>(env);
            foreach (var (k, v) in sysEnv) baseEnv[k] = v;
            foreach (var (k, v) in Folded(sysAll, src + ".")) baseEnv[k] = v;
            var extra = new Dictionary<string, EnvValue>(StringComparer.Ordinal);
            if (idName != null) extra[idName] = new EnvValue(-1, true);
            // inputs of the query the update script carries from frame to frame (a tick counter ...): stepped per frame
            string Written(string n)
            {
                foreach (var kd in new[] { "f:", "i:" })
                    if (uo.Get(kd + n.Substring(3)) is { } u && !(u.Op == "v" && u.Name == n)) return kd + n.Substring(3);
                return null;
            }
            var carried = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var todo = new Stack<Expr>(new[] { call.Args[9], call.Args[4], call.Args[7] });
            while (todo.Count > 0)
                foreach (var n in Folder.Inputs(todo.Pop()))
                    if (n.StartsWith("In.") && !AgeEval.AgeState.Contains(n) && n != idName && !carried.ContainsKey(n) && Written(n) is { } wk)
                    {
                        if (HasTrace(uo.Get(wk))) continue;
                        carried[n] = wk;
                        todo.Push(uo.Get(wk));
                    }
            var hits = new List<(int f, int uid, double t0, double t1)>();
            foreach (var b in sched.Batches)
                for (int j = 0; j < b.Count; j++)
                {
                    int u = b.Total + j;
                    var so2 = so;
                    if (hook != null && b.Mode == "event") so2 = hook(b, j, so).Item1;
                    var ev = new AgeEvaluator(src, baseEnv, so2, uo, ss.CurvesUsed, us.CurvesUsed, Number, ShortF32,
                                              NiagaraParticles.ParticleEnv(src, b, j), (tag, pc) => NiagaraParticles.DrawUnit(NiagaraParticles.RandomSeed, tag, pc, u));
                    var a0 = ev.Spawn("f:Age");
                    double age0 = a0 != null && a0.IsConst && double.IsFinite(a0.Num('f')) ? a0.Num('f') : 0.0;
                    double t0 = b.Time + b.InterpStartDt + b.IntervalDt * j;
                    var x = new Dictionary<string, EnvValue>(extra, StringComparer.Ordinal);
                    foreach (var (n, wk) in carried)
                        if (ev.Spawn(wk) is { IsConst: true } sv) x[n] = new EnvValue(sv.Num(wk[0]), wk[0] == 'i');
                    for (int k = 1; k <= NiagaraParticles.TraceMaxFrames; k++)
                    {
                        double age = age0 + (k - 1) * AgeEval.DeltaTime;
                        var skip = ev.EvalUpdate(call.Args[9], age, x, AgeEval.IntegrateTag + k);
                        if (!skip.IsConst)
                            return (null, $"source {src}: SkipTrace does not fold ({string.Join(", ", Folder.Inputs(skip))})");
                        if (skip.BitsVal != 0)
                        {
                            var next = carried.Select(c => (c.Key, c.Value, v: ev.EvalUpdate(uo.Get(c.Value), age, x, AgeEval.IntegrateTag + k))).ToList();
                            foreach (var (n, wk, v) in next)
                                if (v.IsConst) x[n] = new EnvValue(v.Num(wk[0]), wk[0] == 'i'); else x.Remove(n);
                            continue;
                        }
                        var sz = ev.EvalUpdate(call.Args[4], age, x, AgeEval.IntegrateTag + k);
                        var ez = ev.EvalUpdate(call.Args[7], age, x, AgeEval.IntegrateTag + k);
                        if (sz.IsConst && ez.IsConst && sz.Num('f') != ez.Num('f') && sz.Num('f') * ez.Num('f') <= 0)
                        {
                            int f = b.Frame + k + 1;
                            hits.Add((f, u, t0, f * AgeEval.DeltaTime));
                        }
                        break;      // the query is sent: hit or miss, it is read on the next frame
                    }
                }
            return (hits, null);
        }
        // the trace's outputs on flat ground at owner height (z 0): CollisionValid true, the segment's crossing, normal +Z
        static Expr FlatGround(Expr e, Dictionary<Expr, Expr> memo)
        {
            if (memo.TryGetValue(e, out var done)) return done;
            Expr r;
            if (e.Op == "out" && (IsAsyncTrace(e.Args[0]) || IsSyncTrace(e.Args[0])))
            {   // async: (DI, PreviousFrameQueryID, start, end, channel, skip ...) -> (QueryID, Valid, Inside, Pos, Normal, Friction, Restitution)
                // sync:  (DI, start, end, channel, skip ...)                     -> (Valid, Inside, Pos, Normal, Friction, Restitution)
                var a = e.Args[0].Args;
                int sa = IsAsyncTrace(e.Args[0]) ? 2 : 1, o = IsAsyncTrace(e.Args[0]) ? 1 : 0, ix = e.Index - o;
                Expr F(string op, Expr x, Expr y) => Folder.Fold(op, new[] { x, y }, null);
                Expr T() => F("div", F("sub", Expr.C(0.0), a[sa + 2]), F("sub", a[sa + 5], a[sa + 2]));
                r = ix switch
                {
                    -1 => Expr.C(0, 'i'),
                    0 => Expr.Const(0xFFFFFFFFu, 'i'),
                    1 => Expr.Const(0u, 'i'),
                    2 or 3 or 4 => F("add", a[sa + ix - 2], F("mul", F("sub", a[sa + 3 + ix - 2], a[sa + ix - 2]), T())),
                    7 => Expr.C(1.0),
                    _ => Expr.C(0.0),
                };
            }
            else if (e.Op is "c" or "v" or "call" or "out" or "random" or "randomi") r = e;
            else r = Folder.Fold(e.Op, e.Args.Select(x => FlatGround(x, memo)).ToArray(), e.Scope);
            memo[e] = r;
            return r;
        }

        // 5.4: the source particles' payloads (their spawn + update scripts) and the event hook of an event-spawned emitter
        var payloadMemo = new Dictionary<string, Dictionary<int, (AgeEvaluator ev, string[] keys)>>(StringComparer.Ordinal);
        Dictionary<int, (AgeEvaluator ev, string[] keys)> SourcePayloads(string src)
        {
            if (payloadMemo.TryGetValue(src, out var have)) return have;
            payloadMemo[src] = null;
            var sp = EmitterProps(byName.TryGetValue(src, out var i) ? i : null);
            int? si = RefIndex(G(sp["SpawnScriptProps"], "Script")), ui = RefIndex(G(sp["UpdateScriptProps"], "Script"));
            var sched = ScheduleOf(src);
            if (si == null || si >= exports.Count || sched == null || sched.Error != null) return null;
            var ss = new Script((JObject)exports[si.Value], exports); var so = ss.Run();
            Script us = ui != null && ui < exports.Count ? new Script((JObject)exports[ui.Value], exports) : null;
            var uo = us?.Run() ?? Outputs.Empty;
            if (us?.Acquire.GetValueOrDefault(1) is { } uw && AsyncTraceIn(uw) != null)
            {   // 5.6: a trace source's event values on flat ground (NiagaraParticles.CustomEventNote)
                var fg = new Outputs(); var fm = new Dictionary<Expr, Expr>(ReferenceEqualityComparer.Instance);
                foreach (var k in uo.Order) fg.Set(k, FlatGround(uo.Get(k), fm));
                uo = fg;
            }
            // 5.6: an event-spawned source runs its own event script first (its positions come from there)
            var srcHook = NiagaraParticles.EventHandlers(sp, handleIds).Count > 0 ? EventHookFor(sp) : null;
            var keys = so.Order.Concat(uo.Order).Where(k => k.Substring(2).StartsWith("ds1.", StringComparison.Ordinal)).Distinct().OrderBy(k => k, StringComparer.Ordinal).ToArray();
            if (keys.Length == 0) return null;
            var baseEnv = new Dictionary<string, EnvValue>(env);
            foreach (var (k, v) in sysEnv) baseEnv[k] = v;
            foreach (var (k, v) in Folded(sysAll, src + ".")) baseEnv[k] = v;
            var evd = new Dictionary<int, (AgeEvaluator, string[])>();
            foreach (var b in sched.Batches)
                for (int j = 0; j < b.Count; j++)
                {
                    int u = b.Total + j;
                    var so2 = srcHook != null && b.Mode == "event" ? srcHook(b, j, so).Item1 : so;
                    evd[u] = (new AgeEvaluator(src, baseEnv, so2, uo, ss.CurvesUsed, us?.CurvesUsed ?? new Dictionary<string, JObject>(), Number, ShortF32,
                                               NiagaraParticles.ParticleEnv(src, b, j), (tag, pc) => NiagaraParticles.DrawUnit(NiagaraParticles.RandomSeed, tag, pc, u)), keys);
                }
            return payloadMemo[src] = evd;
        }
        Func<NiagaraParticles.Batch, int, Outputs, (Outputs, JObject)> EventHookFor(JObject P)
        {
            var scripts = new Dictionary<string, Outputs>(StringComparer.Ordinal);
            foreach (var h in (P["EventHandlerScriptProps"] as JArray ?? new JArray()).OfType<JObject>())
            {
                int? si = RefIndex(h["Script"]);
                if (si == null || si >= exports.Count) continue;
                try { scripts[(string)h["SourceEventName"] ?? ""] = new Script((JObject)exports[si.Value], exports).Run(); }
                catch (Exception) { }
            }
            return (b, j, spawnOuts) =>
            {
                var h = b.Handler;
                int n = (int)Math.Max(1, h?.Count ?? 1);
                var srcs = b.Sources ?? new List<NiagaraParticles.EventSource>();
                if (j / n >= srcs.Count) return (spawnOuts, null);
                var s = srcs[j / n];
                var source = new JObject { ["emitter"] = s.Emitter, ["uniqueId"] = s.Uid, ["frame"] = b.Frame, ["event"] = h?.Event };
                var evd = SourcePayloads(s.Emitter);
                var payload = new List<(string, double?)>();
                if (evd != null && evd.TryGetValue(s.Uid, out var pe))
                {
                    double age = s.Kind == "death" ? s.T1 - s.T0 : Math.Max(0.0, b.Frame * AgeEval.DeltaTime - s.T0);
                    double a = pe.ev.Lifetime != 0 ? age / pe.ev.Lifetime : 0.0;
                    var vals = s.Kind == "spawn" ? pe.keys.ToDictionary(k => k, k => new List<Expr> { pe.ev.Spawn(k) ?? Expr.C(0.0, k[0]) })   // 5.6
                                                 : pe.ev.AtAges(pe.keys, null, new[] { (a, NiagaraParticles.EventPayloadTag + b.Frame) });
                    foreach (var k in pe.keys)
                    {
                        var t = Number(vals[k][0], k[0]);
                        payload.Add((k, t.Type == JTokenType.Null ? null : (double?)(double)t));
                    }
                }
                if (h == null || !scripts.TryGetValue(h.Event ?? "", out var eo)) return (spawnOuts, source);
                return (NiagaraParticles.EventSpawnOuts(spawnOuts, eo, payload, j % n), source);
            };
        }

        foreach (var (hname, idx, enabled) in handles)
        {
            if (idx == null || idx >= exports.Count) continue;
            var em = (JObject)exports[idx.Value];
            var P = em["Properties"] as JObject ?? new JObject();
            string name = P["UniqueEmitterName"] != null ? (string)P["UniqueEmitterName"] : hname;
            string sim = ((string)P["SimTarget"] ?? "").Contains("GPU") ? "GPU" : "CPU";
            var E = new JObject
            {
                ["name"] = name, ["export"] = idx.Value, ["exportName"] = (string)em["Name"], ["enabled"] = enabled,
                ["localSpace"] = Flag(P["bLocalSpace"], false), ["interpolatedSpawn"] = Flag(P["bInterpolatedSpawning"], false), ["simTarget"] = sim,
            };
            var runtime = new JArray(); var errors = new JArray();

            // spawn modules: group Count / IntervalDt by module prefix, SpawnCountScale = 1
            var cenv = new Dictionary<string, EnvValue>(env) { [$"In.Engine.{name}.SpawnCountScale"] = new EnvValue(1.0, false) };
            var groups = new List<(string prefix, Dictionary<string, (char kind, Expr e)> fields)>();
            foreach (var key in sysUpdate.Order)
            {
                string attr = key.Substring(2);
                if (!(attr.StartsWith(name + ".") && (attr.EndsWith(".Count") || attr.EndsWith(".IntervalDt")) && attr.Contains("Spawn"))) continue;
                string rest = attr.Substring(name.Length + 1);
                int dot = rest.LastIndexOf('.');
                string prefix = dot < 0 ? "" : rest.Substring(0, dot), field = rest.Substring(dot + 1);
                var g = groups.FirstOrDefault(x => x.prefix == prefix);
                if (g.fields == null) { g = (prefix, new Dictionary<string, (char, Expr)>()); groups.Add(g); }
                g.fields[field] = (key[0], sysUpdate.Get(key));
            }
            var spawn = new JArray(); var modes = new List<string>();
            var rateIns = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);   // 5.7: what a rate that does not fold here reads
            foreach (var (prefix, fields) in groups)
            {
                string module = prefix.Split('.')[0];
                string mode = module.Contains("Burst") ? "burst" : module.Contains("Rate") ? "rate" : module.Contains("PerUnit") ? "perUnit" : "other";
                modes.Add(mode);
                var row = new JObject { ["module"] = module, ["attribute"] = prefix, ["mode"] = mode };
                foreach (var (field, outKey) in new[] { ("Count", "count"), ("IntervalDt", "intervalDt") })
                {
                    if (!fields.TryGetValue(field, out var fv)) { row[outKey] = JValue.CreateNull(); continue; }
                    var sv = Folder.Substitute(WhenFires(fv.e), cenv);
                    row[outKey] = Number(sv, fv.kind);
                    if (IsNull(row[outKey]))
                    {
                        var ins = Folder.Inputs(sv);
                        runtime.Add(RuntimeRow($"{prefix}.{field}", "spawn", ins.Count > 0 ? ins : new SortedSet<string> { "non-finite" }));
                        if (field == "IntervalDt") rateIns[prefix] = ins;
                    }
                }
                if (mode == "perUnit" && fields.TryGetValue("Count", out var cf) && NiagaraParticles.PerUnitInfo(cf.e, ShortF32) is { } pu)
                {
                    row["perUnit"] = pu;
                    flagPerUnit = true;
                }
                spawn.Add(row);
            }
            var handlers = NiagaraParticles.EventHandlers(P, handleIds);
            if (handlers.Count > 0)             // v5.3: spawned by another emitter's events (NiagaraParticles.EventNote)
            {
                try { ScheduleOf(name); handlers = eventMemo[name].handlers; }
                catch (Exception x) { foreach (var h in handlers) h.Note = $"{x.GetType().Name}: {x.Message}"; }
                foreach (var h in handlers)
                {
                    modes.Add("event");
                    var row = new JObject
                    {
                        ["module"] = "EventHandler", ["attribute"] = h.Event, ["mode"] = "event", ["count"] = h.Count, ["intervalDt"] = 0.0,
                        ["source"] = h.Source, ["event"] = h.Event, ["maxEventsPerFrame"] = h.MaxPerFrame,
                    };
                    if (h.RandomCount) row["countRange"] = new JArray(h.MinCount, h.Count);
                    if (h.Kind is "spawn" or "trace") { row["eventKind"] = h.Kind; flagCustom = true; }   // 5.6 (CustomEventNote)
                    row["spawnTimes"] = h.Times != null ? new JArray(h.Times) : JValue.CreateNull();
                    if (h.Note != null) row["note"] = h.Note;
                    spawn.Add(row);
                }
                flagEvent = true;
            }
            E["spawnMode"] = modes.Count == 0 ? "none" : modes.Distinct().Count() == 1 ? modes[0] : "mixed";
            E["spawn"] = spawn;
            if (Runs().TryGetValue(name ?? "", out var run))   // 5.7 (NiagaraSpawner.LoopNote, RateNote)
            {
                E["loop"] = run.Loop;
                foreach (var row in spawn.OfType<JObject>())
                {
                    if ((string)row["mode"] != "rate" || !run.Rates.TryGetValue((string)row["attribute"], out var rb)) continue;
                    foreach (var p in rb.Properties()) row[p.Name] = p.Value.DeepClone();
                    if (row["rateFrom"] == null)
                    {
                        var ri = rateIns.GetValueOrDefault((string)row["attribute"]);
                        bool user = ri != null && ri.Any(x => x.StartsWith("In.User.") || x.StartsWith("User."));
                        row["rateFrom"] = !IsNull(row["intervalDt"]) ? "constant" : user ? "userParameters" : "curve";
                        if (ri != null && ri.Count > 0) row["rateInputs"] = new JArray(ri);
                    }
                    else if (rateIns.GetValueOrDefault((string)row["attribute"]) is { Count: > 0 } ri2 && row["rateInputs"] == null) row["rateInputs"] = new JArray(ri2);
                }
            }

            // particle spawn / update scripts
            Script spawnS = null, updateS = null;
            Outputs spawnOuts = Outputs.Empty, updateOuts = Outputs.Empty;
            if (sim == "CPU")
                foreach (var sk in new[] { "SpawnScriptProps", "UpdateScriptProps" })
                {
                    int? si = RefIndex(G(P[sk], "Script"));
                    if (si == null || si >= exports.Count) continue;
                    try
                    {
                        var s = new Script((JObject)exports[si.Value], exports);
                        var o = s.Run();
                        if (sk == "SpawnScriptProps") { spawnS = s; spawnOuts = o; } else { updateS = s; updateOuts = o; }
                    }
                    catch (Exception x) { errors.Add($"{sk.Substring(0, sk.Length - 11)}: {x.GetType().Name}: {x.Message}"); }
                }

            (string name, char kind)[] CompsOf(string attr)
            {
                foreach (var a in spawnS?.Attrs ?? new JArray())
                    if ((string)a["Name"] == attr) return NiagaraTypes.Components(a["TypeDef"]).Where(c => c.kind != 'o').ToArray();
                return null;
            }

            JObject Entry(string attr, string role, string label, JArray rt)
            {
                if (sim == "GPU" || spawnS == null)
                {
                    string src = sim == "GPU" ? "gpu" : errors.Count > 0 ? "error" : "noScript";
                    rt.Add(RuntimeRow(attr, label, new[] { src }));
                    return AttrObject(attr, src, JValue.CreateNull(), false);
                }
                var cs = CompsOf(attr);
                RoleDefaults.TryGetValue(role, out var d);
                if (cs == null || cs.Length == 0)       // not in the dataset (or an object-typed attribute)
                    return AttrObject(attr, "default", d != null ? new JArray(d) : JValue.CreateNull(), d != null);
                char kind = cs.Select(c => c.kind).Distinct().Count() == 1 ? cs[0].kind : 'f';
                var r = AttrEntry(attr, cs.Select(c => c.name).ToArray(), kind, spawnOuts, updateOuts, env, rt, label, sysEnv);
                if ((string)r["source"] == "unwritten")
                {
                    r["value"] = d != null ? new JArray(d) : JValue.CreateNull();
                    r["constant"] = d != null;
                }
                return r;
            }

            var spawnCurves = spawnS?.CurvesUsed ?? new Dictionary<string, JObject>();
            var updateCurves = updateS?.CurvesUsed ?? new Dictionary<string, JObject>();
            var allCurves = new Dictionary<string, JObject>(spawnCurves);
            foreach (var (k, v) in updateCurves) allCurves[k] = v;
            var flat = FlatCurves(allCurves);

            // v4: <Emitter>.* values the system scripts write (emitter state at the particle's spawn), sprites / ribbons only
            var emVals = Folded(sysAll, (name ?? "None") + ".");
            var sysEmEnv = new Dictionary<string, EnvValue>(sysEnv);
            foreach (var (k, v) in emVals) sysEmEnv[k] = v;
            if (sim == "CPU" && spawnS != null)   // 5.7 (NiagaraSpawner.MotionNote)
            {
                try
                {
                    var menv = new Dictionary<string, EnvValue>(env);
                    foreach (var (k, v) in sysEnv) menv[k] = v;
                    foreach (var (k, v) in emVals) menv[k] = v;
                    if (NiagaraSpawner.Motion(name ?? "", menv, spawnOuts, updateOuts, spawnS.CurvesUsed, updateS?.CurvesUsed ?? new Dictionary<string, JObject>(), ShortF32) is { } mo)
                        E["motion"] = mo;
                }
                catch (Exception x) { errors.Add($"motion: {x.GetType().Name}: {x.Message}"); }
            }

            JObject MEntry(string attr, string role, string label, JArray rt, bool v4 = false)
            {
                RoleDefaultsV2.TryGetValue(role, out var d);
                var blank = MaterialObject(attr);
                if (sim == "GPU" || spawnS == null)
                {
                    blank["source"] = sim == "GPU" ? "gpu" : errors.Count > 0 ? "error" : "noScript";
                    rt.Add(RuntimeRow(attr, label, new[] { (string)blank["source"] }));
                    return blank;
                }
                var cs = CompsOf(attr);
                if (cs != null && cs.Length > 0)
                {
                    char kind = cs.Select(c => c.kind).Distinct().Count() == 1 ? cs[0].kind : 'f';
                    var r = MaterialEntry(attr, cs.Select(c => c.name).ToArray(), kind, spawnOuts, updateOuts, env, sysEmEnv, flat,
                                          spawnCurves, updateCurves, rt, label);
                    if (r != null) return r;
                }
                blank["source"] = cs != null && cs.Length > 0 ? "unwritten" : "default";
                blank["value"] = d != null ? new JArray(d) : JValue.CreateNull();
                blank["constant"] = d != null;
                return blank;
            }

            var lt = Entry("Lifetime", "Lifetime", "lifetime", runtime);
            E["lifetime"] = lt["value"] is JArray la && la.Count > 0 && (string)lt["source"] == "spawn" ? la[0] : JValue.CreateNull();
            if (E["lifetime"].Type != JTokenType.Null && (double)E["lifetime"] == 0) E["lifetimeNote"] = Lifetime0Note;
            foreach (var row in spawn.OfType<JObject>())
                if (row["perUnit"] is JObject pu2) { pu2["lifetime"] = E["lifetime"].DeepClone(); pu2["localSpace"] = E["localSpace"].DeepClone(); }

            var meshR = new JArray(); var otherR = new JArray(); var spriteR = new JArray(); var ribbonR = new JArray();
            var evs = new AgeEvaluator[2];  // made on demand: [0] mesh renderers (v3), [1] sprites / ribbons (v4)
            var reg = new List<(int ri, string key, JObject obj)>();   // v5: attributes with atAge
            var treq = new List<(int ri, string key, JObject obj, int box)>();   // tables: the same, with the evaluator box
            int curRi = -1;                 // the sprite / ribbon renderer ParticleAttrs works on

            void AtAge(JObject obj, int box, int ri, string key)
            {
                if ((string)obj["source"] != "spawn" || (bool)obj["constant"]) return;
                reg.Add((ri, key, obj));
                treq.Add((ri, key, obj, box));
                if (evs[box] == null)
                {
                    var baseEnv = new Dictionary<string, EnvValue>(env);
                    foreach (var (k, v) in sysEnv) baseEnv[k] = v;
                    foreach (var (k, v) in emVals) baseEnv[k] = v;   // emitter values (<Emitter>.AlphaScale ...): every renderer kind
                    if (box == 1) baseEnv["Engine.ExecutionCount"] = new EnvValue(1, true);   // v4: one particle per execution
                    evs[box] = new AgeEvaluator(name, baseEnv, spawnOuts, updateOuts, spawnCurves, updateCurves, Number, ShortF32);
                }
                var cs = CompsOf((string)obj["attribute"]);
                char kind = cs.Select(c => c.kind).Distinct().Count() == 1 ? cs[0].kind : 'f';
                evs[box].AddAtAge(obj, kind, cs.Select(c => c.name).ToArray());
                var ea = evs[box].EmitterAgeCurves(cs.Select(c => $"{kind}:{(string)obj["attribute"]}{(c.name != "" ? "." + c.name : "")}").ToArray(), EmHorizon);
                if (ea.Count > 0) { obj["atAge"]["atEmitterAge"] = ea; flagEmitterAge = true; }
            }
            double? EmHorizon()             // 5.4: the emitter's loop (schedule horizon, as written), else null (2 s)
            {
                try
                {
                    var sc = Schedules().GetValueOrDefault(name ?? "");
                    return sc != null && sc.Error == null && sc.Horizon is { } h ? Math.Min(ShortF32(Bits.F32(Bits.OfFloat(h))), NiagaraParticles.MaxFrames * AgeEval.DeltaTime) : null;   // 65500 = never ends
                }
                catch (Exception) { return null; }
            }

            // v4: bindings, folded attributes (+ atAge) and runtime rows of a sprite / ribbon renderer
            (JObject, JObject, JArray) ParticleAttrs(JObject rprops, IEnumerable<NiagaraRenderers.Spec> specs)
            {
                var bnd = new JObject(); var attrs = new JObject(); var rrun = new JArray();
                foreach (var sp in specs)
                {
                    string bkey = sp.Prop.Substring(0, sp.Prop.Length - 7);
                    bnd[bkey] = BindingName(rprops, sp.Prop, sp.Attr);
                    var a = MEntry((string)bnd[bkey], sp.Role, sp.Key, rrun, true);
                    a["bindingInJson"] = rprops.ContainsKey(sp.Prop);
                    AtAge(a, 1, curRi, sp.Key);
                    attrs[sp.Key] = a;
                }
                return (bnd, attrs, rrun);
            }
            foreach (var rref in P["RendererProperties"] as JArray ?? new JArray())
            {
                int? ri = RefIndex(rref);
                if (ri == null || ri >= exports.Count) continue;
                var rp = (JObject)exports[ri.Value];
                var rprops = rp["Properties"] as JObject ?? new JObject();
                string rtype = ((string)rp["Type"] ?? "").Replace("Niagara", "").Replace("RendererProperties", "");
                bool renabled = !(rprops["bIsEnabled"]?.Type == JTokenType.Boolean && !(bool)rprops["bIsEnabled"]);
                if ((string)rp["Type"] != "NiagaraMeshRendererProperties")
                {
                    otherR.Add(new JObject { ["export"] = ri.Value, ["name"] = (string)rp["Name"], ["type"] = rtype, ["enabled"] = renabled });
                    curRi = ri.Value;
                    if ((string)rp["Type"] == "NiagaraSpriteRendererProperties")
                    {
                        var sj = NiagaraRenderers.Sprite(ri.Value, rp, rprops, renabled, ParticleAttrs);
                        sj["materialParameters"] = BoundParameters(rprops, env, sysEnv, sysExprs, sysCurves);
                        spriteR.Add(sj);
                    }
                    else if ((string)rp["Type"] == "NiagaraRibbonRendererProperties")
                    {
                        var rj = NiagaraRenderers.Ribbon(ri.Value, rp, rprops, renabled, ParticleAttrs);
                        rj["materialParameters"] = BoundParameters(rprops, env, sysEnv, sysExprs, sysCurves);
                        rj["particleAges"] = RibbonAges(E["spawn"] as JArray ?? new JArray(), E["lifetime"]);
                        ribbonR.Add(rj);
                    }
                    continue;
                }
                var rrun = new JArray();
                var bindings = new JObject();
                foreach (var (role, _) in RoleKeys) bindings[role] = BindingName(rprops, role + "Binding", role);
                var R = new JObject
                {
                    ["export"] = ri.Value, ["name"] = (string)rp["Name"], ["enabled"] = renabled,
                    ["mesh"] = PkgPath(rprops["ParticleMesh"]),
                    ["overrideMaterialsEnabled"] = Flag(rprops["bOverrideMaterials"], false),
                    ["overrideMaterials"] = new JArray((rprops["OverrideMaterials"] as JArray ?? new JArray()).Select(m => (JToken)PkgPath(G(m, "ExplicitMat")))),
                    ["facingMode"] = EnumTail(rprops["FacingMode"], "Default"),
                    ["sortOrderHint"] = IsNull(rprops["SortOrderHint"]) ? 0 : (int)rprops["SortOrderHint"],
                    ["bindings"] = bindings,
                };
                foreach (var (role, key) in RoleKeys) R[key] = Entry((string)bindings[role], role, key, rrun);
                R["runtime"] = rrun;
                var mb = new JObject();
                foreach (var m in MaterialKeys) mb[m.prop.Substring(0, m.prop.Length - 7)] = BindingName(rprops, m.prop, m.attr);
                R["materialBindings"] = mb;
                foreach (var p in mb.Properties()) bindings[p.Name] = p.Value.DeepClone();   // every bound attribute, as the sprite renderer lists them
                var mi = new JObject(); var mrun = new JArray();
                foreach (var m in MaterialKeys)
                {
                    var entry = MEntry((string)mb[m.prop.Substring(0, m.prop.Length - 7)], m.role, m.key, mrun);
                    entry["bindingInJson"] = rprops.ContainsKey(m.prop);
                    mi[m.key] = entry;
                }
                mi["runtime"] = mrun;
                R["materialInputs"] = mi;
                foreach (var (key, obj) in RoleKeys.Select(rk => (rk.key, (JObject)R[rk.key])).Concat(MaterialKeys.Select(m => (m.key, (JObject)mi[m.key]))))
                    AtAge(obj, 0, ri.Value, key);
                R["materialParameters"] = BoundParameters(rprops, env, sysEnv, sysExprs, sysCurves);
                meshR.Add(R);
            }
            E["meshRenderers"] = meshR;
            E["otherRenderers"] = otherR;
            E["runtime"] = runtime;
            E["errors"] = errors;
            E["evaluation"] = evs[0] != null ? evs[0].Summary() : JValue.CreateNull();
            E["spriteRenderers"] = spriteR;
            E["ribbonRenderers"] = ribbonR;
            E["particleEvaluation"] = evs[1] != null ? evs[1].Summary() : JValue.CreateNull();
            E["emitterValues"] = EnvJson(emVals);
            E["particles"] = JValue.CreateNull();
            var tparts = new List<(int uid, JToken lifetime, JToken spawnTime, JObject values)>();
            var hook = handlers.Count > 0 && sim == "CPU" ? EventHookFor(P) : null;
            var preg = new List<(int ri, string key, JObject obj)>(reg);
            if (hook != null)               // 5.4: ribbon positions of event particles always (they come from the payload)
                foreach (var rr in ribbonR.OfType<JObject>())
                {
                    int rex = (int)rr["export"];
                    if (!preg.Any(x => x.ri == rex && x.key == "position")) preg.Add((rex, "position", (JObject)rr["attributes"]["position"]));
                }
            if (hook != null)               // 5.6: mesh transforms an event script writes (FlowerScale ...): the spawn script's constant is not theirs
            {
                var evKeys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var h in (P["EventHandlerScriptProps"] as JArray ?? new JArray()).OfType<JObject>())
                    if (RefIndex(h["Script"]) is int esi && esi < exports.Count)
                        try { foreach (var k in new Script((JObject)exports[esi], exports).Run().Order) evKeys.Add(k.Substring(2)); }
                        catch (Exception) { }
                foreach (var mr in meshR.OfType<JObject>())
                    foreach (var (_, key) in RoleKeys)
                    {
                        int rex = (int)mr["export"];
                        if (mr[key] is not JObject ro || ro["attribute"] == null || preg.Any(x => x.ri == rex && x.key == key)) continue;
                        string at = (string)ro["attribute"];
                        if (!(evKeys.Contains(at) || evKeys.Any(k => k.StartsWith(at + ".", StringComparison.Ordinal)))) continue;
                        preg.Add((rex, key, ro));
                        if (evs[0] != null) treq.Add((rex, key, ro, 0));    // the tables file's components too
                    }
            }
            if (sim == "CPU" && spawnS != null)   // 5.8: every CPU emitter lists its particles: where, how big (even when constant or vector-field driven)
            {
                void Want(int rex, string key, JToken o)
                {
                    if (o is JObject ro && ro["attribute"]?.Type == JTokenType.String && CompsOf((string)ro["attribute"]) is { Length: > 0 }
                        && !preg.Any(x => x.ri == rex && x.key == key)) preg.Add((rex, key, ro));
                }
                foreach (var sr in spriteR.OfType<JObject>())
                    foreach (var key in new[] { "position", "spriteSize" }) Want((int)sr["export"], key, sr["attributes"]?[key]);
                foreach (var mr in meshR.OfType<JObject>())
                    foreach (var key in new[] { "position", "scale" }) Want((int)mr["export"], key, mr[key]);
            }
            if (preg.Count > 0 && sim == "CPU" && spawnS != null)
                try
                {
                    var pEnv = new Dictionary<string, EnvValue>(env);
                    foreach (var (k, v) in sysEnv) pEnv[k] = v;
                    foreach (var (k, v) in emVals) pEnv[k] = v;
                    E["particles"] = NiagaraParticles.Block(name, ScheduleOf(name ?? ""), pEnv, spawnOuts, updateOuts, spawnCurves, updateCurves,
                                                            preg, CompsOf, Number, ShortF32, tableAges, tparts, hook);
                }
                catch (Exception x) { errors.Add($"particles: {x.GetType().Name}: {x.Message}"); tparts.Clear(); }
            if (sim == "CPU" && spawnS != null && RefIndex(G(P["SpawnScriptProps"], "Script")) is int shi && shi < exports.Count)
                try
                {   // the spawn shape (ConeLocation ...), measured from the spawn script's positions
                    var shEnv = new Dictionary<string, EnvValue>(env);
                    foreach (var (k, v) in sysEnv) shEnv[k] = v;
                    foreach (var (k, v) in emVals) shEnv[k] = v;
                    if (NiagaraShapes.Fit(name ?? "", exports[shi].ToString(Newtonsoft.Json.Formatting.None), shEnv, spawnOuts, spawnCurves, CompsOf, Number, ShortF32) is { } shp)
                        E["spawnShape"] = shp;
                }
                catch (Exception x) { errors.Add($"spawnShape: {x.GetType().Name}: {x.Message}"); }
            if (hook != null && E["particles"] is JObject pj && pj["list"] != null)
                foreach (var rr in ribbonR.OfType<JObject>())
                    if (NiagaraParticles.RibbonSpines(pj, (int)rr["export"]) is { Count: > 0 } sp)
                    {
                        rr["spines"] = sp;
                        rr["spinesNote"] = NiagaraParticles.SpinesNote;
                    }
            if (tableAges > 0 && treq.Count > 0)
                try { tables.Add(EmitterTables(name, idx.Value, treq, evs, tableAges, tparts, CompsOf)); }
                catch (Exception x) { errors.Add($"tables: {x.GetType().Name}: {x.Message}"); }
            foreach (var ev in evs)
                if (ev != null) { flagOwner |= ev.Rec.Owner; flagIntegrated |= ev.Rec.Integrated; flagTime |= ev.Rec.Time; flagLod |= ev.Rec.Lod; }
            ((JArray)doc["emitters"]).Add(E);
        }
        // v5.1: what the age evaluation assumed for the owner and the frame step, and the vector fields it sampled
        var rows = new JArray();
        if (flagOwner) rows.Add(new JObject { ["name"] = "Engine.Owner.*", ["assumed"] = AgeEval.OwnerNote, ["value"] = "identity" });
        if (flagIntegrated) rows.Add(new JObject { ["name"] = "Engine.DeltaTime", ["assumed"] = AgeEval.DeltaTimeNote, ["value"] = ShortF32(Bits.F32(Bits.OfFloat(AgeEval.DeltaTime))) });
        if (flagTime) rows.Add(new JObject { ["name"] = "Engine.Time", ["assumed"] = AgeEval.TimeNote, ["value"] = "system age" });
        if (flagLod) rows.Add(new JObject { ["name"] = AgeEval.LodDistance, ["assumed"] = AgeEval.LodNote, ["value"] = AgeEval.CameraDistance });
        if (flagEvent) rows.Add(new JObject { ["name"] = "event spawns", ["assumed"] = NiagaraParticles.EventNote, ["value"] = "source deaths" });
        if (flagCustom) rows.Add(new JObject { ["name"] = "custom events", ["assumed"] = NiagaraParticles.CustomEventNote, ["value"] = "flat ground at owner height" });
        if (flagPerUnit) rows.Add(new JObject { ["name"] = "spawn per unit", ["assumed"] = NiagaraParticles.PerUnitNote, ["value"] = "owner static" });
        if (flagEmitterAge) rows.Add(new JObject { ["name"] = "Engine.Emitter.Age", ["assumed"] = AgeEvaluator.EmitterAgeNote, ["value"] = 0.0 });
        if (Curves.DefaultLuts.Count > 0)
            rows.Add(new JObject { ["name"] = "curve LUT", ["assumed"] = Curves.DefaultLutNote, ["value"] = 0.0, ["curves"] = new JArray(Curves.DefaultLuts) });
        if (rows.Count > 0)
        {
            if (doc["assumedValues"] is JArray av) foreach (var r in rows) av.Add(r);
            else doc["assumedValues"] = rows;
        }
        if (VectorFields.Used.Count > 0)
            doc["vectorFields"] = new JArray(VectorFields.Used.Select(u => new JObject
            {
                ["asset"] = u.asset, ["found"] = u.found, ["note"] = u.found ? VectorFields.Note : VectorFields.Missing,
            }));
        JObject tablesDoc = tableAges > 0 && tables.Count > 0 ? new JObject
        {
            ["format"] = TablesFormat, ["version"] = TablesVersion, ["system"] = doc["system"]?.DeepClone(),
        } : null;
        if (tablesDoc != null)
        {
            if (userBlock != null) tablesDoc["dataAsset"] = userBlock["dataAsset"]?.DeepClone();
            tablesDoc["transformsVersion"] = Version; tablesDoc["ages"] = tableAges; tablesDoc["encoding"] = "f32le-base64";
            tablesDoc["note"] = TablesNote; tablesDoc["emitters"] = tables;
        }
        return (doc, tablesDoc);

        // tables of one emitter: {name, export, renderers: {renderer: {components, representative, particles}}} (niagara_vm.py emitter_tables)
        JObject EmitterTables(string name, int idx, List<(int ri, string key, JObject obj, int box)> treq, AgeEvaluator[] evs, int n,
                              List<(int uid, JToken lifetime, JToken spawnTime, JObject values)> tparts,
                              Func<string, (string name, char kind)[]> compsOf)
        {
            var rends = new JObject();
            foreach (var (ri, key, obj, box) in treq)
            {
                var cs = compsOf((string)obj["attribute"]);
                char kind = cs.Select(c => c.kind).Distinct().Count() == 1 ? cs[0].kind : 'f';
                var ks = cs.Select(c => $"{kind}:{(string)obj["attribute"]}{(c.name != "" ? "." + c.name : "")}").ToArray();
                if (rends[ri.ToString()] is not JObject r)
                    rends[ri.ToString()] = r = new JObject { ["components"] = new JObject(), ["representative"] = new JObject(), ["particles"] = new JArray() };
                r["components"][key] = new JArray(cs.Select(c => c.name));
                r["representative"][key] = evs[box].Table(ks, kind, n);
            }
            foreach (var (uid, life, spawnTime, vals) in tparts)
                foreach (var p in vals.Properties())
                    if (rends[p.Name] is JObject r)
                        ((JArray)r["particles"]).Add(new JObject { ["uniqueId"] = uid, ["lifetime"] = life, ["spawnTime"] = spawnTime, ["values"] = p.Value });
            return new JObject { ["name"] = name, ["export"] = idx, ["renderers"] = rends };
        }
    }
}
