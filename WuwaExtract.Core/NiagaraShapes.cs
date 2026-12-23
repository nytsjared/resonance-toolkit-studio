using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace WuwaExtract.Niagara;

/// <summary>The spawn shape of a CPU emitter whose spawn script runs a shape location module (ConeLocation, BoxLocation,
/// SphereLocation, CylinderLocation, TorusLocation, ShapeLocation). A cooked script keeps no named module inputs (they are
/// folded into the compiled code), so the shape is measured: the spawn script's Position is evaluated for Samples particles
/// (their own seeded draws) and the shape's parameters are fitted to the point cloud. Extremes approach the true bounds from
/// inside (a few tenths of a percent at this sample count); "bounds" and "centroid" are given as measured.</summary>
public static class NiagaraShapes
{
    public const int Samples = 4096;
    static readonly string[] Modules = { "ConeLocation", "BoxLocation", "SphereLocation", "CylinderLocation", "TorusLocation", "ShapeLocation" };

    public static JObject Fit(string name, string spawnScriptJson, Dictionary<string, EnvValue> baseEnv, Outputs so,
                              Dictionary<string, JObject> sc, Func<string, (string name, char kind)[]> compsOf,
                              Func<Expr, char, JToken> number, Func<double, double> shortF32)
    {
        var mods = Modules.Where(m => Regex.IsMatch(spawnScriptJson, "\"FriendlyName\":\\s*\"" + m + "(_[A-Za-z0-9]+)?\"")).ToList();
        if (mods.Count == 0) return null;
        var cs = compsOf("Position");
        if (cs == null || cs.Length < 3) return new JObject { ["modules"] = new JArray(mods), ["error"] = "no Position attribute" };
        var keys = cs.Take(3).Select(c => $"{c.kind}:Position.{c.name}").ToArray();
        if (keys.Any(k => so.Get(k) == null)) return new JObject { ["modules"] = new JArray(mods), ["error"] = "the spawn script writes no Position" };
        var b = new NiagaraParticles.Batch
        {
            Time = 0, Frame = 0, Prefix = name + ".shape", Mode = "burst", Count = Samples, Total = 0, InterpStartDt = 0, IntervalDt = 0,
            Emitter = new List<(string, EnvValue)>(),
        };
        var pts = new List<double[]>(Samples);
        var shared = AgeEval.Env(name, baseEnv);
        for (int j = 0; j < Samples; j++)
        {
            int u = j;
            var ev = new AgeEvaluator(name, baseEnv, so, Outputs.Empty, sc, new Dictionary<string, JObject>(), number, shortF32,
                                      NiagaraParticles.ParticleEnv(name, b, j), (tag, pc) => NiagaraParticles.DrawUnit(NiagaraParticles.RandomSeed, tag, pc, u), shared);
            var p = new double[3];
            bool ok = true;
            for (int k = 0; k < 3; k++)
            {
                var v = number(ev.Spawn(keys[k]), 'f');
                if (v.Type is not (JTokenType.Float or JTokenType.Integer)) { ok = false; break; }
                p[k] = (double)v;
            }
            if (!ok) return new JObject { ["modules"] = new JArray(mods), ["error"] = "Position depends on a runtime input (e.g. a vector field or mesh sample; see the renderer runtime rows)" };
            pts.Add(p);
        }
        if (Environment.GetEnvironmentVariable("WUWA_SHAPE_DUMP") is { } dump)
            System.IO.File.WriteAllLines(System.IO.Path.Combine(dump, name + ".csv"), pts.Select(p => string.Join(",", p.Select(x => x.ToString(System.Globalization.CultureInfo.InvariantCulture)))));
        double R(double x) => shortF32(x);
        JArray V(double[] v) => new(v.Select(x => (JToken)R(x)));
        var min = new double[3]; var max = new double[3]; var cen = new double[3];
        for (int k = 0; k < 3; k++) { min[k] = pts.Min(p => p[k]); max[k] = pts.Max(p => p[k]); cen[k] = pts.Average(p => p[k]); }
        var o = new JObject
        {
            ["modules"] = new JArray(mods), ["samples"] = Samples, ["space"] = "emitter local (cm, UE axes), Position after every spawn module",
            ["note"] = "fitted from evaluated spawn positions; extremes lie slightly inside the true bounds",
            ["bounds"] = new JObject { ["min"] = V(min), ["max"] = V(max) }, ["centroid"] = V(cen),
        };
        if (max.Zip(min, (a, c) => a - c).All(d => d < 1e-4)) { o["shape"] = "point"; o["position"] = V(cen); return o; }
        string m = mods[0];
        if (m == "ConeLocation") o["cone"] = Cone(pts, cen, V, R);
        else if (m == "SphereLocation") o["sphere"] = Sphere(pts, cen, V, R);
        else if (m == "BoxLocation") o["box"] = new JObject { ["center"] = V(min.Zip(max, (a, c) => (a + c) / 2).ToArray()), ["size"] = V(max.Zip(min, (a, c) => a - c).ToArray()) };
        else if (m == "CylinderLocation") o["cylinder"] = Cylinder(pts, cen, min, max, V, R);
        o["shape"] = m.Replace("Location", "").ToLowerInvariant();
        return o;
    }

    /// <summary>Cone: axis = the principal axis of the points; the largest distance from the axis per slice along it grows
    /// linearly from the apex, so a line fitted to those slice maxima gives the half angle (slope) and the apex (where it
    /// meets the axis); length = the largest distance of a point from the apex. Approximate: the slice maxima sit slightly
    /// inside the true surface.</summary>
    static JObject Cone(List<double[]> pts, double[] c, Func<double[], JArray> V, Func<double, double> R)
    {
        var a = PrincipalAxis(pts, c);
        int n = pts.Count;
        var t = new double[n]; var rad = new double[n];
        for (int i = 0; i < n; i++)
        {
            var d = new[] { pts[i][0] - c[0], pts[i][1] - c[1], pts[i][2] - c[2] };
            t[i] = d[0] * a[0] + d[1] * a[1] + d[2] * a[2];
            double x = d[0] - t[i] * a[0], y = d[1] - t[i] * a[1], z = d[2] - t[i] * a[2];
            rad[i] = Math.Sqrt(x * x + y * y + z * z);
        }
        double tMin = t.Min(), tMax = t.Max();
        const int bins = 16;
        var xs = new List<double>(); var ys = new List<double>();
        for (int b = 0; b < bins; b++)
        {
            double lo = tMin + (tMax - tMin) * b / bins, hi = tMin + (tMax - tMin) * (b + 1) / bins;
            int cnt = 0; double m = 0;
            for (int i = 0; i < n; i++) if (t[i] >= lo && (t[i] < hi || b == bins - 1 && t[i] <= hi)) { cnt++; m = Math.Max(m, rad[i]); }
            if (cnt >= 20) { xs.Add((lo + hi) / 2); ys.Add(m); }
        }
        // the last slices are cut by the cone's round cap: leave them out of the line
        if (xs.Count > 4) { xs.RemoveRange(xs.Count - 2, 2); ys.RemoveRange(ys.Count - 2, 2); }
        if (xs.Count < 3) return new JObject { ["error"] = "too few slices to fit" };
        double mx = xs.Average(), my = ys.Average();
        double k = xs.Zip(ys, (x, y) => (x - mx) * (y - my)).Sum() / xs.Sum(x => (x - mx) * (x - mx));
        double b0 = my - k * mx;
        if (k < 0) { for (int q = 0; q < 3; q++) a[q] = -a[q]; k = -k; b0 = my + k * mx; for (int i = 0; i < n; i++) t[i] = -t[i]; }
        if (k < 1e-6) return new JObject { ["axis"] = V(a), ["error"] = "the width does not grow along the axis (not a cone)" };
        double t0 = -b0 / k;
        var apex = new[] { c[0] + a[0] * t0, c[1] + a[1] * t0, c[2] + a[2] * t0 };
        double len = pts.Max(p => Math.Sqrt((p[0] - apex[0]) * (p[0] - apex[0]) + (p[1] - apex[1]) * (p[1] - apex[1]) + (p[2] - apex[2]) * (p[2] - apex[2])));
        return new JObject
        {
            ["apex"] = V(apex), ["axis"] = V(a), ["halfAngleDeg"] = R(Math.Atan(k) * 180 / Math.PI), ["length"] = R(len),
            ["alongAxisFromApex"] = new JObject { ["min"] = R(t.Min() - t0), ["max"] = R(t.Max() - t0) },
        };
    }

    static double[] PrincipalAxis(List<double[]> pts, double[] c)
    {
        var m = new double[3, 3];
        foreach (var p in pts)
            for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) m[i, j] += (p[i] - c[i]) * (p[j] - c[j]);
        var v = new[] { 0.0, 0.0, 1.0 };
        for (int it = 0; it < 100; it++)
        {
            var w = new double[3];
            for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) w[i] += m[i, j] * v[j];
            double l = Math.Sqrt(w.Sum(x => x * x));
            if (l < 1e-12) break;
            for (int i = 0; i < 3; i++) v[i] = w[i] / l;
        }
        return v;
    }

    static JObject Sphere(List<double[]> pts, double[] c, Func<double[], JArray> V, Func<double, double> R)
    {
        double rMax = 0, rMin = double.MaxValue;
        foreach (var p in pts)
        {
            double d = Math.Sqrt(Enumerable.Range(0, 3).Sum(k => (p[k] - c[k]) * (p[k] - c[k])));
            rMax = Math.Max(rMax, d); rMin = Math.Min(rMin, d);
        }
        return new JObject { ["center"] = V(c), ["radius"] = R(rMax), ["innerRadius"] = R(rMin) };
    }

    static JObject Cylinder(List<double[]> pts, double[] c, double[] min, double[] max, Func<double[], JArray> V, Func<double, double> R)
    {   // the module's axis is Z in emitter space; radius from the centroid in X / Y
        double rMax = 0;
        foreach (var p in pts) rMax = Math.Max(rMax, Math.Sqrt((p[0] - c[0]) * (p[0] - c[0]) + (p[1] - c[1]) * (p[1] - c[1])));
        return new JObject { ["center"] = V(new[] { c[0], c[1], (min[2] + max[2]) / 2 }), ["radius"] = R(rMax), ["height"] = R(max[2] - min[2]), ["axis"] = V(new[] { 0.0, 0, 1 }) };
    }
}
