using System.Globalization;
using System.Text;
using CUE4Parse.FileProvider;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>The manifest's "engine" block: the game's own shadow, LOD and foliage cull settings for the Windows PC, at the
/// default menu preset and at the highest one. Read from the config files in the paks (engine, game and Windows layers, in
/// load order) and the device table the graphics menu uses (ConfigDB db_device_render_feature).</summary>
internal static class MapEngine
{
    const string DeviceDb = "Client/Content/Aki/ConfigDB/db_device_render_feature.db";
    /// <summary>The device row of a plain Windows device profile (Windows_High uses the same row).</summary>
    const int PcDevice = 14;
    /// <summary>The scalability level the High and Highest Windows device profiles set for view distance and foliage.</summary>
    const int PcGroupLevel = 3;

    static readonly string[] ScalabilityFiles =
        { "Engine/Config/BaseScalability.ini", "Client/Config/DefaultScalability.ini", "Client/Config/Windows/WindowsScalability.ini" };
    static readonly string[] EngineFiles =
    {
        "Engine/Config/BaseEngine.ini", "Engine/Config/Windows/BaseWindowsEngine.ini", "Client/Config/DefaultEngine.ini",
        "Engine/Config/Windows/WindowsEngine.ini", "Client/Config/Windows/WindowsEngine.ini",
    };
    /// <summary>The menu's vegetation density steps and the foliage.DensityScale each one sets.</summary>
    static readonly double[] VegetationDensityScale = { 0.6, 0.7, 0.8, 1.0 };

    static readonly string[] ShadowCvars =
    {
        "r.Shadow.MaxCSMResolution", "r.Shadow.MaxResolution", "r.Shadow.MinResolution", "r.Shadow.CSM.MaxCascades",
        "r.Shadow.RadiusThreshold", "r.Shadow.DistanceScale", "r.Shadow.CSM.TransitionScale", "r.Shadow.ForbidHISMShadowStartIndex",
        "r.Shadow.CSMEnableFixedDistance", "r.Shadow.PerObjectShadowMapResolution",
    };

    public static JObject Build(IFileProvider prov)
    {
        var o = new JObject { ["source"] = "game config files and the graphics menu's device table, Windows PC" };
        try
        {
            var sc = Merge(prov, ScalabilityFiles);
            var en = Merge(prov, EngineFiles);
            var rows = DeviceRows(prov, PcDevice);
            if (rows.Count == 0) { o["error"] = "no device rows for the Windows PC"; return o; }
            var def = rows.FirstOrDefault(r => r.Default) ?? rows[0];
            var top = rows.OrderBy(r => r.Quality).Last();
            o["pc_default"] = Preset(sc, en, def);
            o["highest"] = Preset(sc, en, top);
            o["presets"] = new JArray(rows.OrderBy(r => r.Quality).Select(r => new JObject
            {
                ["quality_level"] = r.Quality, ["shadow_quality"] = r.Shadow, ["vegetation_density"] = r.Vegetation, ["default"] = r.Default,
            }));
            o["notes"] = new JArray(
                "distances in cm",
                "quality_level selects the KuroRenderQuality group of that number; shadow_quality the ShadowQuality group",
                "with r.Shadow.CSMEnableFixedDistance 1 the cascades end at cascade_distances_cm instead of the light's distribution",
                "cascade_distances_cm entries 5 and 6 are used for impostors only; the main light's own cascades are the first ones",
                "r.Shadow.ForbidHISMShadowStartIndex: instanced foliage casts no shadow from that cascade on",
                "r.Shadow.RadiusThresholdCSM0..5 replace r.Shadow.RadiusThreshold per cascade when r.Shadow.RadiusThresholdOverrideEnable is 1",
                "foliage_cull_cm: the bands an instance list's kuro_cull_type refers to, [min, max] (a fade between them)",
                "the graphics menu's view distance slider scales r.Kuro.Foliage.GrassCullDistanceMax and foliage.LODDistanceScale at runtime");
        }
        catch (Exception e) { o["error"] = e.GetType().Name + ": " + e.Message; }
        return o;
    }

    sealed record Row(int Quality, bool Default, int Shadow, int Vegetation);

    static JObject Preset(Dictionary<string, Dictionary<string, string>> sc, Dictionary<string, Dictionary<string, string>> en, Row r)
    {
        var kuro = Section(sc, "KuroRenderQuality@" + r.Quality);
        var shadow = Section(sc, "ShadowQuality@" + r.Shadow);
        var view = Section(sc, "ViewDistanceQuality@" + PcGroupLevel);
        var fol = Section(sc, "FoliageQuality@" + PcGroupLevel);
        var rs = Section(en, "/Script/Engine.RendererSettings");
        JToken V(Dictionary<string, string> s, string k) => s.TryGetValue(k, out var v) ? Num(v) : null;

        var p = new JObject
        {
            ["quality_level"] = r.Quality, ["shadow_quality"] = r.Shadow, ["vegetation_density"] = r.Vegetation,
            ["view_distance_quality"] = PcGroupLevel, ["foliage_quality"] = PcGroupLevel,
        };
        var sh = new JObject();
        foreach (var k in ShadowCvars) if (V(shadow, k) is { } v) sh[k] = v;
        foreach (var k in new[] { "r.Shadow.RadiusThresholdOverrideEnable", "r.Shadow.CSMUsePCHighConfig", "r.Shadow.KuroEnablePointLightShadow", "r.DistanceFieldShadowing" })
            if (V(kuro, k) is { } v) sh[k] = v;
        if (V(rs, "r.Shadow.RadiusThresholdFar") is { } rf) sh["r.Shadow.RadiusThresholdFar"] = rf;
        p["shadow"] = sh;
        p["cascade_distances_cm"] = new JArray(Enumerable.Range(0, 7).Select(i => V(shadow, $"r.Shadow.CSM{i}Distance")).Where(x => x != null));
        p["radius_threshold_per_cascade"] = new JArray(Enumerable.Range(0, 6).Select(i => V(shadow, $"r.Shadow.RadiusThresholdCSM{i}")).Where(x => x != null));

        var lod = new JObject();
        void L(Dictionary<string, string> s, string k) { if (V(s, k) is { } v) lod[k] = v; }
        L(view, "r.ViewDistanceScale"); L(kuro, "r.StaticMeshLODDistanceScale"); L(kuro, "r.ScreenSizeCullRatioFactor"); L(rs, "r.ScreenSizeCullRatio");
        L(kuro, "r.Kuro.SkeletalMesh.LODDistanceScale"); L(kuro, "wp.Runtime.LoadingRangeScale");
        p["lod"] = lod;

        var f = new JObject
        {
            ["foliage.DensityScale"] = r.Vegetation >= 0 && r.Vegetation < VegetationDensityScale.Length ? VegetationDensityScale[r.Vegetation] : null,
        };
        foreach (var k in new[] { "grass.DensityScale", "grass.CullDistanceScale" }) if (V(fol, k) is { } v) f[k] = v;
        foreach (var k in new[] { "foliage.DensityType", "foliage.DensityScaleLOD.Switch", "foliage.DensityScaleLOD.DistanceScale" }) if (V(kuro, k) is { } v) f[k] = v;
        p["foliage"] = f;

        JArray Band(Dictionary<string, string> s, string name) =>
            V(s, $"r.Kuro.Foliage.{name}CullDistanceMin") is { } a && V(s, $"r.Kuro.Foliage.{name}CullDistanceMax") is { } b ? new JArray(a, b) : null;
        var bands = new JObject
        {
            ["Near"] = Band(rs, "Near"), ["Middle"] = Band(rs, "Middle"), ["Far"] = Band(kuro, "Far"),
            ["SuperFar"] = Band(rs, "SuperFar"), ["ImpostorFar"] = Band(rs, "ImpostorFar"), ["Pcg"] = Band(rs, "Pcg"),
            ["Grass"] = V(kuro, "r.Kuro.Foliage.GrassCullDistanceMax") is { } g ? new JArray(null, g) : null,
            ["Grass3_0"] = V(kuro, "r.Kuro.Foliage.Grass3_0CullDistanceMax") is { } g3 ? new JArray(null, g3) : null,
        };
        p["foliage_cull_cm"] = bands;
        return p;
    }

    static Dictionary<string, string> Section(Dictionary<string, Dictionary<string, string>> d, string name) =>
        d.TryGetValue(name, out var s) ? s : new Dictionary<string, string>();

    static JToken Num(string v)
    {
        v = v.Trim().Trim('"');
        return double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ? new JValue(x) : new JValue(v);
    }

    /// <summary>The config files in load order, later files overriding earlier ones, key by key per section.</summary>
    static Dictionary<string, Dictionary<string, string>> Merge(IFileProvider prov, IEnumerable<string> files)
    {
        var d = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var f in files)
        {
            if (!prov.Files.ContainsKey(f)) continue;
            Dictionary<string, string> cur = null;
            foreach (var raw in Encoding.UTF8.GetString(prov.SaveAsset(f)).Split('\n'))
            {
                var l = raw.Trim().TrimStart('﻿');
                if (l.Length == 0 || l[0] == ';') continue;
                if (l[0] == '[' && l[^1] == ']') { string n = l[1..^1]; if (!d.TryGetValue(n, out cur)) d[n] = cur = new Dictionary<string, string>(StringComparer.Ordinal); continue; }
                int eq = l.IndexOf('=');
                if (cur == null || eq <= 0) continue;
                string k = l[..eq].Trim(), v = l[(eq + 1)..];
                if (k.Length > 0 && "+-.!".Contains(k[0])) k = k[1..];
                int sc = v.IndexOf(';'); if (sc >= 0 && !v.TrimStart().StartsWith('(')) v = v[..sc];
                cur[k] = v.Trim();
            }
        }
        return d;
    }

    /// <summary>The device table's rows for one device: slot 2 the quality level, 3 the default mark, 5 the shadow quality,
    /// 16 the vegetation density (int32; the table's defaults: 0, 0, 2, 0).</summary>
    static List<Row> DeviceRows(IFileProvider prov, int device)
    {
        var rows = new List<Row>();
        Cues.WithConnection(prov, DeviceDb, con =>
        {
            using var cmd = con.CreateCommand();
            cmd.CommandText = "SELECT BinData FROM devicerenderfeature WHERE DeviceId = $d";
            cmd.Parameters.AddWithValue("$d", device);
            using var rd = cmd.ExecuteReader();
            while (rd.Read())
            {
                if (rd.IsDBNull(0)) continue;
                var b = (byte[])rd.GetValue(0);
                int t = (int)Cues.U32(b, 0);
                rows.Add(new Row(Cues.Int(b, t, 2) ?? 0, (Cues.Int(b, t, 3) ?? 0) == 1, Cues.Int(b, t, 5) ?? 2, Cues.Int(b, t, 16) ?? 0));
            }
        });
        return rows;
    }
}
