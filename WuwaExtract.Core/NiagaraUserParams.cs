using System.Globalization;
using Newtonsoft.Json.Linq;

namespace WuwaExtract.Niagara;

/// <summary>A DataAsset's User.* overrides. An EffectModelNiagara DataAsset
/// sets User.* parameters of its system: FloatParameters / ColorParameters / VectorParameters, each a constant or a curve
/// over the spec's PassTime. EffectModelNiagaraSpec.UpdateParameter hands them to the native
/// UE.KuroEffectLibrary.UpdateEffectModelNiagaraSpec(model, component, force, LifeTime.PassTime, ExtraState) every tick;
/// read as SetFloatParameter / SetColorParameter / SetVectorParameter("User.&lt;Key&gt;") (assumed: native code). Same rules
/// as niagara_vm.py da_overrides; the files are &lt;NS&gt;.&lt;DA&gt;.niagara_transforms.json / .niagara_tables.json.</summary>
public static class UserParams
{
    static readonly (string prop, string type, string comps)[] Kinds =
        { ("FloatParameters", "NiagaraFloat", ""), ("ColorParameters", "LinearColor", "RGBA"), ("VectorParameters", "Vector", "XYZ") };

    public const string Note = "values evaluated with this DataAsset's User.* parameters instead of the system defaults (userDefaults): " +
        "a constant as it is, a curve at passTime (the spec's PassTime, seconds; EffectLifeTime.js) and held " +
        "there for the whole effect. applied false = the system does not expose that name with that type, so " +
        "the game's Set*Parameter has no effect on it. Everything not listed keeps its default. A curve row also gives holdValue " +
        "(the curve at holdTime = lifeTime.StartTime, where the loop starts and a fade-in has usually finished) and peak " +
        "(its largest value and when): the evaluated renderer values above use passTime only.";

    static double F32(double x) => (float)x;
    static double ShortF32(double x) => x == 0 ? 0.0 : double.Parse(((float)x).ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
    static double D(JToken t) => t == null || t.Type == JTokenType.Null ? 0.0 : (double)t;

    /// <summary>FRichCurve::Eval (UE 4.26) for unweighted keys: linear, constant and cubic (Bezier from the stored tangents)
    /// interpolation, constant extrapolation (the only kind DataAssets use). Null when the curve has no keys.</summary>
    public static double? RichCurveEval(JToken curve, double t)
    {
        var keys = curve?["Keys"] as JArray;
        if (keys == null || keys.Count == 0) return null;
        if (t <= D(keys[0]["Time"])) return D(keys[0]["Value"]);
        if (t >= D(keys[^1]["Time"])) return D(keys[^1]["Value"]);
        for (int i = 0; i + 1 < keys.Count; i++)
        {
            var k1 = keys[i]; var k2 = keys[i + 1];
            double t1 = D(k1["Time"]), t2 = D(k2["Time"]);
            if (!(t1 <= t && t < t2)) continue;
            double d = t2 - t1;
            if (d <= 0) return D(k2["Value"]);
            double a = (t - t1) / d, v1 = D(k1["Value"]), v2 = D(k2["Value"]);
            string mode = (string)k1["InterpMode"] ?? "RCIM_Linear";
            if (mode == "RCIM_Linear") return v1 + (v2 - v1) * a;
            if (mode == "RCIM_Cubic")
            {
                double p1 = v1 + D(k1["LeaveTangent"]) * d / 3.0, p2 = v2 - D(k2["ArriveTangent"]) * d / 3.0, b = 1.0 - a;
                return b * b * b * v1 + 3 * b * b * a * p1 + 3 * b * a * a * p2 + a * a * a * v2;
            }
            return v1;                          // RCIM_Constant
        }
        return D(keys[^1]["Value"]);
    }

    static JArray CurveKeys(JToken curve)
    {
        var arr = new JArray();
        foreach (var k in curve?["Keys"] as JArray ?? new JArray())
        {
            var o = new JObject
            {
                ["time"] = ShortF32(D(k["Time"])), ["value"] = ShortF32(D(k["Value"])),
                ["interp"] = ((string)k["InterpMode"] ?? "RCIM_Linear").Replace("RCIM_", "").ToLowerInvariant(),
            };
            if ((string)k["InterpMode"] == "RCIM_Cubic")
            {
                o["arriveTangent"] = ShortF32(D(k["ArriveTangent"]));
                o["leaveTangent"] = ShortF32(D(k["LeaveTangent"]));
            }
            arr.Add(o);
        }
        return arr;
    }

    static JObject Pk((double v, double t) p) => new() { ["value"] = ShortF32(p.v), ["time"] = ShortF32(p.t) };

    /// <summary>The curve's largest value and its time: the keys plus 64 samples per segment (a cubic can overshoot).</summary>
    static (double v, double t) Peak(JToken curve)
    {
        var keys = curve?["Keys"] as JArray;
        if (keys == null || keys.Count == 0) return (0.0, 0.0);
        (double v, double t) best = (double.NegativeInfinity, 0.0);
        for (int i = 0; i < keys.Count; i++)
        {
            double t1 = D(keys[i]["Time"]), t2 = i + 1 < keys.Count ? D(keys[i + 1]["Time"]) : t1;
            int n = t2 > t1 ? 64 : 0;
            for (int j = 0; j <= n; j++)
            {
                double t = n == 0 ? t1 : t1 + (t2 - t1) * j / n;
                double v = F32(RichCurveEval(curve, t) ?? 0.0);
                if (v > best.v) best = (v, t);
            }
        }
        return best;
    }

    /// <summary>The EffectModelNiagara export of a DataAsset package JSON, or null.</summary>
    public static JObject DaNiagara(JArray exports) =>
        exports.OfType<JObject>().FirstOrDefault(e => ((string)e["Type"] ?? "").StartsWith("EffectModelNiagara", StringComparison.Ordinal));

    /// <summary>Path of the NiagaraSystem JSON the DataAsset spawns (NiagaraRef, below the export root of daPath), or null.</summary>
    public static string SystemPath(string daPath, JObject da)
    {
        string reference = (string)da?["Properties"]?["NiagaraRef"]?["ObjectPath"];
        string root = VectorFields.ExportRoot(daPath);
        if (string.IsNullOrEmpty(reference) || root == null) return null;
        int dot = reference.LastIndexOf('.');
        return Path.GetFullPath(Path.Combine(root, (dot > 0 ? reference.Substring(0, dot) : reference) + ".json"));
    }

    /// <summary>(env overrides in order, userParameters block) for the DataAsset export and the system export. Empty overrides
    /// when the DataAsset sets nothing the system exposes.</summary>
    public static (List<(string name, double value)> over, JObject block) Overrides(JObject da, JToken system, double passTime = 0.0)
    {
        var exposed = new Dictionary<string, string>();
        foreach (var p in system?["Properties"]?["ExposedParameters"]?["SortedParameterOffsets"] as JArray ?? new JArray())
        {
            string on = (string)p["TypeDef"]?["ClassStructOrEnum"]?["ObjectName"] ?? "";
            int q = on.IndexOf('\'');
            exposed[(string)p["Name"]] = (q >= 0 ? on.Substring(q + 1) : "").TrimEnd('\'');
        }
        var props = da["Properties"] as JObject ?? new JObject();
        double holdTime = D(props["StartTime"]);
        var over = new List<(string, double)>(); var rows = new JArray();
        foreach (var (prop, typ, comps) in Kinds)
            foreach (var it in props[prop] as JArray ?? new JArray())
            {
                string key = (string)it["Key"]; var v = it["Value"] as JObject ?? new JObject();
                string name = "User." + key;
                bool curve = (bool?)v["bUseCurve"] ?? false;
                var cs = new List<(string c, JToken cv, JToken constant)>();
                if (comps == "") cs.Add(("", v["Curve"]?["EditorCurveData"], v["Constant"]));
                else for (int i = 0; i < comps.Length; i++)
                {
                    string c = comps[i].ToString(), suffix = i > 0 ? $"[{i}]" : "";
                    var cv = prop == "ColorParameters" ? v["Curve"]?["ColorCurves" + suffix] : v["Curve" + suffix]?["EditorCurveData"];
                    cs.Add((c.ToLowerInvariant(), cv, v["Constant"]?[c]));
                }
                var vals = new List<double>(); var keys = new JObject();
                var holds = new List<double>(); var peaks = new List<(double v, double t)>();
                foreach (var (c, cv, constant) in cs)
                {
                    double x = curve ? RichCurveEval(cv, passTime) ?? 0.0 : D(constant);   // a curve without keys: Eval returns 0
                    vals.Add(F32(x));
                    if (curve)
                    {
                        keys[c == "" ? "value" : c] = CurveKeys(cv);
                        holds.Add(F32(RichCurveEval(cv, holdTime) ?? 0.0));
                        peaks.Add(Peak(cv));
                    }
                }
                var row = new JObject
                {
                    ["key"] = key, ["name"] = name, ["type"] = typ, ["source"] = curve ? "curve" : "constant",
                    ["value"] = comps == "" ? new JValue(ShortF32(vals[0])) : new JArray(vals.Select(x => ShortF32(x))),
                };
                if (curve)
                {
                    row["curve"] = comps == "" ? keys["value"] : keys;
                    row["holdValue"] = comps == "" ? new JValue(ShortF32(holds[0])) : new JArray(holds.Select(x => ShortF32(x)));
                    row["peak"] = comps == "" ? Pk(peaks[0]) : new JObject(cs.Select((q, i) => new JProperty(q.c, Pk(peaks[i]))));
                }
                exposed.TryGetValue(name, out var have);
                if (have != typ)
                {
                    row["applied"] = false;
                    row["reason"] = have == null ? "not exposed by the system" : $"the system exposes it as {have}";
                }
                else
                {
                    row["applied"] = true;
                    for (int i = 0; i < cs.Count; i++) over.Add((name + (cs[i].c != "" ? "." + cs[i].c : ""), vals[i]));
                }
                rows.Add(row);
            }
        var lt = new JObject();
        foreach (var k in new[] { "StartTime", "LoopTime", "EndTime" }) lt[k] = ShortF32(D(props[k]));
        var block = new JObject
        {
            ["dataAsset"] = (string)da["Name"], ["passTime"] = ShortF32(passTime), ["holdTime"] = ShortF32(holdTime), ["lifeTime"] = lt, ["note"] = Note, ["parameters"] = rows,
        };
        return (over, block);
    }
}
