// environment.character_lighting: what the game combines into the light and ambient colour on characters.
using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

public static class MapCharacterLighting
{
    /// <summary>The direction of each of the weather's six sky colours (KuroSkyLightSH1..6), UE axes: a cube turned so that
    /// one corner points straight up. Despite the field names they are not spherical harmonics but an ambient cube.</summary>
    internal static readonly double[][] AmbientDirections =
    {
        new[] { -0.7071, -0.4082, 0.5774 }, new[] { 0.7071, -0.4082, 0.5774 }, new[] { 0.0, 0.8165, 0.5774 },
        new[] { 0.7071, 0.4082, -0.5774 }, new[] { -0.7071, 0.4082, -0.5774 }, new[] { 0.0, -0.8165, -0.5774 },
    };

    internal const string AmbientFormula = "ambient(N) = (1 / pi) * sum over the six of max(dot(N, direction), 0)^2 * color (linear RGB); " +
        "sky diffuse = diffuse colour * ambient(N) * ambient occlusion";

    const string GlobalGiClass = "Client/Content/Aki/Render/RuntimeBP/GI/BP_GlobalGI";

    /// <summary>How the values below combine (read from BP_GlobalGI's UpdateCharacterGI / GetTODCharacterLighting).</summary>
    public const string Rule =
        "1. The game blends the active weather settings into one setting: the time of day's weather assets for the hour " +
        "(entries; between two entries it blends from one to the next), then post-process volumes with a weather asset over it " +
        "(only the fields an override asset marks, by the volume's priority and blend weight). This blend is native code; its exact weights are not in the data. " +
        "2. From the blended main light (tint x intensity) and sky light (colour x intensity) the time-of-day character light is: " +
        "back = sky colour x sky intensity x 0.3183, brightness clamped to 0.4..1.0, then desaturated by 0.4; " +
        "front = main tint x main intensity x 0.3183, brightness clamped to 0..0.57, plus back. " +
        "3. The character setting then replaces them by its own colours, weighted by CustomCharacterLightingIntensity (0 = time of day only, 1 = the setting's colours only): " +
        "main light = lerp(front, CharacterMainLightColor, w); ambient = lerp(back, CharacterAmbientColor, w); " +
        "rim colour = lerp(main tint x main intensity, CharacterRimColor, w); SSS intensity = lerp(1, CharacterSSSIntensity, w); " +
        "light yaw = lerp(the sun's yaw, LightHorizontalAngle, w) (the rim light comes from that yaw at 30 degrees elevation). " +
        "4. The results are written each update to the level's sky light (KuroCharacterMainLightColor, KuroCharacterAmbientColor, rim colour / direction, SSS), " +
        "so the values saved on the sky light (level_fixed) are only what the level starts with. " +
        "5. MixCharacterLightingIntensity, CharacterDirectionMixIntensity, the shadow fields and the three curves are used by native code or shaders, not by this script: " +
        "their effect is not known from the data (the curves' keys are given; their time axes are 0..3.14, 0..2 and 0..0.5, not hours).";

    static readonly string[] SkyLightKeys = { "KuroCharacter", "NearChar", "KuroUseNewCharacterRim", "KuroLightProbeSH" };

    /// <summary>The character values of a BP_GlobalGI's components (the sky light's saved Kuro* values).</summary>
    public static JObject SkyLightCharacter(IEnumerable<JObject> mergedComponentProps)
    {
        var o = new JObject();
        foreach (var props in mergedComponentProps.Where(x => x != null))
            foreach (var p in props.Properties())
                if (SkyLightKeys.Any(k => p.Name.StartsWith(k, StringComparison.Ordinal))) o[p.Name] = p.Value.DeepClone();
        return o;
    }

    /// <param name="location">a location export: its volume with a time of day covers the whole place, so that config is the place's own.</param>
    /// <summary>A time-of-day asset's sun fields (KuroTODData; plain properties, absent = not set, the class default, which is
    /// not in the game files).</summary>
    internal static JObject TodSunSetting(JObject t)
    {
        if (t == null) return null;
        return new JObject
        {
            ["tod_sun_vertical_angle"] = t["TODSunVerticalAngle"]?.DeepClone(),
            ["tod_sun_horizon_angle"] = t["TODSunHorizonAngle"]?.DeepClone(),
            ["fixed_sun_vertical_angle"] = t["FixedSunVerticalAngle"]?.DeepClone(),
            ["fixed_sun_horizon_angle"] = t["FixedSunHorizonAngle"]?.DeepClone(),
            ["fixed_time"] = t["FixedTime"]?.DeepClone(),
            ["custom_sun_direction"] = t["bCustomSunDirection"]?.DeepClone(),
            ["polar_day_night"] = t["bPolarDaynight"]?.DeepClone(),
            ["day_night_switch_in_polar_day_night"] = t["bDayNightSwitchInPolarDayNight"]?.DeepClone(),
        };
    }

    internal static JObject Build(MapManifest.Ctx c, bool location = false)
    {
        var o = new JObject { ["rule"] = Rule };
        var gis = (c.Environment["global_gi"] as JArray ?? new JArray()).OfType<JObject>().ToList();
        o["level_fixed"] = new JArray(gis.Select(g => new JObject
        {
            ["actor"] = g["actor"]?.DeepClone(), ["level"] = g["level"]?.DeepClone(), ["sky_light"] = g["sky_light_character"]?.DeepClone(),
        }));

        JObject cdo = null;
        try { cdo = c.P.Load(GlobalGiClass)?.OfType<JObject>().FirstOrDefault(x => ((string)x["Name"] ?? "").StartsWith("Default__BP_GlobalGI"))?["Properties"] as JObject; }
        catch (Exception) { }

        // the weather assets read: path -> its character setting
        var weathers = new JObject();
        JToken Weather(string path)
        {
            if (path == null) return null;
            if (weathers[path] == null)
            {
                JObject w = null;
                try { w = c.P.Load(path)?.OfType<JObject>().FirstOrDefault(x => (string)x["Type"] == "KuroWeatherDataAsset")?["Properties"] as JObject; }
                catch (Exception) { }
                weathers[path] = new JObject
                {
                    ["use_only_override_property"] = w?["UseOnlyOverrideProperty"]?.DeepClone(),
                    ["character_setting"] = w?["GISetting"]?["CharacterSetting"]?.DeepClone(),
                    ["sky_setting"] = SkySetting(w?["GISetting"]?["SkyLightSetting"] as JObject),
                    ["sun_setting"] = WeatherSunSetting(w),
                };
                c.ExtraPackages.Add(path);
            }
            return path;
        }

        // the weather's fixed sun angle (plain properties, no override flags; absent = not set, the class default)
        static JObject WeatherSunSetting(JObject w)
        {
            if (w == null) return null;
            return new JObject
            {
                ["use_fixed_sun_angle"] = w["UseFixedSunAngle"]?.DeepClone(),
                ["fixed_sun_vertical_angle"] = w["FixedSunVerticalAngle"]?.DeepClone(),
                ["fixed_sun_horizon_angle"] = w["FixedSunHorizonAngle"]?.DeepClone(),
            };
        }

        // the weather's sky light: the stored fields as they are, plus the six ambient colours with their directions and the cube
        static JObject SkySetting(JObject s)
        {
            if (s == null) return null;
            var cube = new JArray();
            for (int i = 0; i < AmbientDirections.Length; i++)
                cube.Add(new JObject { ["field"] = $"KuroSkyLightSH{i + 1}", ["direction"] = new JArray(AmbientDirections[i]), ["color"] = s[$"KuroSkyLightSH{i + 1}"]?.DeepClone() });
            return new JObject
            {
                ["cubemap"] = MapManifest.PackageOf(s["KuroSkyLightCubemap"]) is { } cp ? MapManifest.StripIndex(cp) : null,
                ["ambient_cube"] = cube,
                ["ambient_formula"] = AmbientFormula,
                ["fields"] = s.DeepClone(),
            };
        }

        // the hours of a time-of-day config
        JArray Hours(string todPath)
        {
            JToken tj = null;
            try { tj = c.P.Load(todPath)?.OfType<JObject>().FirstOrDefault(x => (string)x["Type"] == "KuroTODData")?["Properties"]; } catch (Exception) { }
            var configs = (tj?["TODConfigs"] as JArray ?? new JArray()).Select(x => MapManifest.PackageOf(x) is { } wp ? MapManifest.StripIndex(wp) : null).ToList();
            c.ExtraPackages.Add(todPath);
            return new JArray((tj?["EntryDatas"] as JArray ?? new JArray()).OfType<JObject>().Select(e => new JObject
            {
                ["start"] = e["StartEndTime"]?["X"]?.DeepClone(), ["end"] = e["StartEndTime"]?["Y"]?.DeepClone(),
                ["weather"] = (int?)e["DataIndex"] is int i && i >= 0 && i < configs.Count ? Weather(configs[i]) : null,
            }));
        }

        // the time of day: an unbound volume's own config (in a location: the volume around it), else BP_GlobalGI's
        var ppvs = ((JArray)c.Environment["post_process_volumes"]).OfType<JObject>().ToList();
        string Tod(JObject v) => MapManifest.PackageOf(v["properties"]?["PPTODDataAsset"]) is { } d ? MapManifest.StripIndex(d) : null;
        var unboundTod = ppvs.Where(v => ((bool?)v["unbound"] == true || location) && Tod(v) != null)
                             .OrderByDescending(v => (double?)v["priority"] ?? 0).FirstOrDefault();
        string giTod = gis.Select(g => (string)g["tod_data"]).FirstOrDefault(x => x != null);
        string tod = unboundTod != null ? Tod(unboundTod) : giTod ?? (MapManifest.PackageOf(cdo?["TODDataAsset"]) is { } t0 ? MapManifest.StripIndex(t0) : null);
        o["tod_data"] = tod;
        o["tod_source"] = unboundTod != null ? ((bool?)unboundTod["unbound"] == true ? "an unbound post-process volume (" : "the post-process volume around the location (") + (string)unboundTod["actor"] + ")"
                        : giTod != null ? "the placed BP_GlobalGI" : "BP_GlobalGI's class default";
        if (tod != null)
        {
            o["per_hour"] = Hours(tod);
            JObject tp = null;
            try { tp = c.P.Load(tod)?.OfType<JObject>().FirstOrDefault(x => (string)x["Type"] == "KuroTODData")?["Properties"] as JObject; } catch (Exception) { }
            o["tod_sun_setting"] = TodSunSetting(tp);
        }

        // volumes with a weather asset
        o["volumes"] = new JArray(ppvs
            .Where(v => v["properties"]?["WeatherDataAsset"] != null || v["properties"]?["PPTODDataAsset"] != null)
            .Select(v => new JObject
            {
                ["actor"] = v["actor"]?.DeepClone(), ["data_layers"] = v["data_layers"]?.DeepClone(),
                ["priority"] = v["priority"]?.DeepClone(), ["blend_radius"] = v["blend_radius"]?.DeepClone(),
                ["blend_weight"] = v["blend_weight"]?.DeepClone(), ["unbound"] = v["unbound"]?.DeepClone(),
                ["bounds"] = v["brush"] is JObject b ? new JObject { ["world"] = b["world"]?.DeepClone(), ["shape"] = b["body_setup"]?.DeepClone() } : null,
                ["weather"] = Weather(MapManifest.PackageOf(v["properties"]?["WeatherDataAsset"]) is { } a ? MapManifest.StripIndex(a) : null),
                ["tod_data"] = Tod(v),
                ["per_hour"] = Tod(v) is { } vt && vt != tod ? Hours(vt) : null,
            }));
        o["weathers"] = weathers;

        // the curves on BP_GlobalGI
        var curves = new JObject();
        foreach (var (key, name) in new[] { ("CharMainLightCurve", "main_light"), ("CharSkyLightCurve", "sky_light"), ("CharShadowCurve", "shadow") })
        {
            string cp = MapManifest.PackageOf(cdo?[key]) is { } p0 ? MapManifest.StripIndex(p0) : null;
            if (cp == null) continue;
            JToken keys = null;
            try { keys = c.P.Load(cp)?.OfType<JObject>().FirstOrDefault(x => (string)x["Type"] == "CurveFloat")?["Properties"]?["FloatCurve"]?["Keys"]; } catch (Exception) { }
            curves[name] = new JObject
            {
                ["curve"] = cp,
                ["keys"] = new JArray((keys as JArray ?? new JArray()).OfType<JObject>().Select(k => new JObject
                {
                    ["time"] = k["Time"]?.DeepClone(), ["value"] = k["Value"]?.DeepClone(), ["interp"] = k["InterpMode"]?.DeepClone(),
                    ["arrive_tangent"] = k["ArriveTangent"]?.DeepClone(), ["leave_tangent"] = k["LeaveTangent"]?.DeepClone(),
                })),
            };
        }
        o["curves"] = curves;

        // fixed at every hour: the hours' character settings are all the same and take over fully
        var hourSettings = (o["per_hour"] as JArray ?? new JArray()).OfType<JObject>()
            .Select(h => (string)h["weather"]).Where(x => x != null).Distinct()
            .Select(x => weathers[x]?["character_setting"]?.ToString(Newtonsoft.Json.Formatting.None) ?? "").Distinct().ToList();
        double w0 = hourSettings.Count == 1 && hourSettings[0].Length > 0 ? (double?)JObject.Parse(hourSettings[0])["CustomCharacterLightingIntensity"] ?? 0 : 0;
        o["same_at_every_hour"] = hourSettings.Count == 1 && w0 > 0;
        return o;
    }
}
