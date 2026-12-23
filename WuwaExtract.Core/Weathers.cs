using System.Text;
using CUE4Parse.FileProvider;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>The game's weathers (map import's weather switch): every weather row (db_weather.db weather) whose data asset is a
/// render data asset, marked photo_mode when a weather library lists it (weatherlib.PhotoWeather), its data asset exported as package JSON at its game path, and an
/// index Client/Content/Aki/WW_Weathers.json (format wuwa.weathers) with id, photo name, region and asset per weather, so the
/// add-on needs no ConfigDB reading. Field slots from the game's generated accessors:
/// - weather: Id 0, WeatherType 1, PhotoWeatherType 2, Type 3, DAPath 4;
/// - weatherlib: Id 0, PhotoWeather 1 (int vector of weather ids);
/// - photoweather (db_PhotoNew.db): Id 0, Icon 1, Name 2 (text key), IsDefault 3.</summary>
public static class Weathers
{
    public const string IndexFile = "Client/Content/Aki/WW_Weathers.json";
    const string WeatherDb = "db_weather.db", PhotoDb = "db_PhotoNew.db";

    public record Result(int Weathers, int Exported, List<string> Missing, string Index);

    /// <summary>"General" for Render/Data/Weather; else the TOD folder below LevelGIData (Leve_TOD_ dropped) with its
    /// sub-area folder ("Linaxita/2_4QiQiu"), or the AnimationTOD folder; else the package's folder.</summary>
    static string Region(string pkg)
    {
        var s = pkg.Split('/');
        int i = Array.FindIndex(s, x => x.Equals("LevelGIData", StringComparison.OrdinalIgnoreCase));
        if (i >= 0 && i + 1 < s.Length)
        {
            string a = s[i + 1].StartsWith("Leve_TOD_", StringComparison.OrdinalIgnoreCase) ? s[i + 1].Substring(9) : s[i + 1];
            string b = i + 2 < s.Length - 1 ? s[i + 2] : null;
            return b == null || b.Equals("Weather", StringComparison.OrdinalIgnoreCase) || b.Equals("Override", StringComparison.OrdinalIgnoreCase) ? a : a + "/" + b;
        }
        int j = Array.FindIndex(s, x => x.Equals("AnimationTOD", StringComparison.OrdinalIgnoreCase));
        if (j >= 0 && j + 1 < s.Length - 1) return s[j + 1];
        int w = Array.FindIndex(s, x => x.Equals("Weather", StringComparison.OrdinalIgnoreCase));
        if (w >= 2 && s[w - 1].Equals("Data", StringComparison.OrdinalIgnoreCase) && s[w - 2].Equals("Render", StringComparison.OrdinalIgnoreCase))
            return w + 1 >= s.Length - 1 ? "General" : string.Join("/", s.Skip(w + 1).Take(s.Length - w - 2));   // Render/Data/Weather/Rogue_B/1 -> Rogue_B/1
        return s.Length > 1 ? s[^2] : pkg;
    }

    /// <summary>The English area name of each weather folder (region), where the game has one: "Huanglong: Mengzhou". An area row
    /// names its weather library and a library its weathers, so a folder gets the country of the areas that use it and, when they
    /// all lie in one, that area (for a sub-folder also the area group). A folder no area uses gets the country whose map icon
    /// carries the folder's name. Folders shared by several countries get none.</summary>
    static Dictionary<string, string> RegionTitles(IFileProvider prov, Dictionary<string, HashSet<int>> libsOf)
    {
        var titles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // area: AreaId 0, Level 1, CountryId 2, Title 7, Father 8, WeatherLib, State; the last two move between game versions, so they
        // are found by their values. country: Id 0, Title 2, its map icon (.../SP_Icon<folder name>). state: StateId 0, name 1
        var areas = Weapons.Table(prov, "db_area.db", "area", "AreaId").GroupBy(a => a.row.Int(0)).ToDictionary(g => g.Key, g => g.First().row);
        var countries = Weapons.Table(prov, "db_influence.db", "country", "Id").GroupBy(c => c.row.Int(0)).ToDictionary(g => g.Key, g => g.First().row);
        var states = Weapons.Table(prov, "db_area.db", "state", "StateId").GroupBy(s => s.row.Int(0)).ToDictionary(g => g.Key, g => g.First().row);
        var libs = Weapons.Table(prov, WeatherDb, "weatherlib", "Id").Select(l => (int)l.key).ToHashSet();
        int Slot(HashSet<int> ids, int from, int to) => Enumerable.Range(from, to - from + 1)
            .Select(i => (i, values: areas.Values.Select(a => a.Int(i)).Where(v => v != 0).ToHashSet()))
            .Where(x => x.values.Count > 0 && x.values.All(ids.Contains)).OrderByDescending(x => x.values.Count).Select(x => x.i).FirstOrDefault(-1);
        int libSlot = Slot(libs.Where(l => l > 1).ToHashSet(), 13, 18), stateSlot = Slot(states.Keys.ToHashSet(), 15, 20);
        if (libSlot == stateSlot) stateSlot = -1;

        var keys = areas.Values.Select(a => a.Str(7)).Concat(countries.Values.Select(c => c.Str(2))).Concat(states.Values.Select(s => s.Str(1))).Where(k => !string.IsNullOrEmpty(k)).Distinct().ToList();
        var text = Roles.Texts(prov, "en", keys);
        string T(string k) => k != null && text.TryGetValue(k, out var v) && v.Length > 0 ? v : null;
        var byIcon = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, c) in countries)
            for (int i = 1; i < 12; i++)
                if (c.TryStr(i) is { } s && System.Text.RegularExpressions.Regex.Match(s, @"/SP_Icon([A-Za-z]+)\d*\.") is { Success: true } m) byIcon.TryAdd(m.Groups[1].Value, id);
        // the level-2 area (the map's own list) an area lies in
        int Top(int id)
        {
            for (int n = 0; n < 10 && areas.TryGetValue(id, out var a); n++, id = a.Int(8)) if (a.Int(1) == 2) return id;
            return 0;
        }

        foreach (var (region, used) in libsOf)
        {
            var of = libSlot < 0 ? new List<int>() : areas.Where(a => used.Contains(a.Value.Int(libSlot))).Select(a => a.Key).ToList();
            var lands = of.Select(a => areas[a].Int(2)).Distinct().ToList();
            if (lands.Count > 1) continue;
            int land = lands.Count == 1 ? lands[0] : byIcon.GetValueOrDefault(region.Split('/')[0], -1);
            if (!countries.TryGetValue(land, out var country) || T(country.Str(2)) is not { } name) continue;
            var tops = of.Select(Top).Where(a => a != 0).Distinct().ToList();
            string area = tops.Count == 1 ? T(areas[tops[0]].Str(7)) : null;
            if (area == null && tops.Count > 1 && stateSlot >= 0 && region.Contains('/')
                && tops.Select(a => areas[a].Int(stateSlot)).Distinct().ToList() is { Count: 1 } one && states.TryGetValue(one[0], out var state)) area = T(state.Str(1));
            string bare = name.StartsWith("The ", StringComparison.Ordinal) ? name.Substring(4) : name;
            titles[region] = area == null || area.Contains(bare, StringComparison.OrdinalIgnoreCase) ? name : name + ": " + area;
        }
        return titles;
    }

    /// <summary>Reads the tables, exports each listed weather's data asset with <paramref name="export"/> (package path ->
    /// nothing; the caller's extractor writes &lt;package&gt;.json under the export root) and writes the index.</summary>
    public static Result Run(IFileProvider prov, string exportRoot, Action<string> export, Action<string> log, string gameVersion = null)
    {
        var (text, _, _) = ModelNames.Texts(prov);
        string T(string k) => k != null && text.TryGetValue(k, out var v) && v.Length > 0 ? v : null;

        var photo = new SortedDictionary<int, (string key, string name, bool isDefault)>();
        foreach (var (id, f) in Weapons.Table(prov, PhotoDb, "photoweather", "Id"))
            photo[(int)id] = (f.Str(2), T(f.Str(2)), f.Bool(3));
        var weather = new Dictionary<int, Weapons.Fb>();
        foreach (var (id, f) in Weapons.Table(prov, WeatherDb, "weather", "Id")) weather[(int)id] = f;
        var libs = new SortedDictionary<int, List<int>>();
        foreach (var (id, f) in Weapons.Table(prov, WeatherDb, "weatherlib", "Id")) libs[(int)id] = f.Ints(1);

        var inLibs = new SortedDictionary<int, List<int>>();
        foreach (var (lib, ids) in libs)
            foreach (var w in ids)
            {
                if (!inLibs.TryGetValue(w, out var l)) inLibs[w] = l = new List<int>();
                l.Add(lib);
            }

        var entries = new JArray();
        var missing = new List<string>();
        int exported = 0;
        var skipped = new JArray();
        foreach (var id in inLibs.Keys.Where(k => !weather.ContainsKey(k))) missing.Add($"weather {id}: listed by a library, no row in the weather table");
        foreach (var (id, f) in weather.OrderBy(x => x.Key))
        {
            var inLib = inLibs.GetValueOrDefault(id) ?? new List<int>();
            string raw = f.Str(4);
            string pkg = string.IsNullOrEmpty(raw) ? null : Rules.Normalize(raw, out _);
            if (pkg == null || !pkg.Contains("/Render/", StringComparison.OrdinalIgnoreCase))
            {   // not a weather data asset (an effect data asset, or no usable path): listed, not exported
                skipped.Add(new JObject { ["id"] = id, ["asset"] = pkg ?? raw, ["photo_mode"] = inLib.Count > 0, ["why"] = pkg == null ? "no usable data asset path" : "not a weather data asset (outside Render)" });
                continue;
            }
            int pt = f.Int(2);
            string file = null;
            if (pkg != null)
            {
                export(pkg);
                string json = Path.Combine(exportRoot, (pkg + ".json").Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(json)) { file = pkg + ".json"; exported++; }
                else missing.Add($"weather {id}: {pkg} not exported");
            }
            else missing.Add($"weather {id}: data asset path '{raw}' not usable");
            entries.Add(new JObject
            {
                ["id"] = id,
                ["name"] = pkg == null ? null : pkg.Substring(pkg.LastIndexOf('/') + 1),
                ["photo_weather"] = pt,
                ["photo_name"] = photo.TryGetValue(pt, out var p) ? p.name : null,
                ["region"] = pkg == null ? null : Region(pkg),
                ["asset"] = pkg,
                ["file"] = file,
                ["weather_type"] = f.Int(1),
                ["type"] = f.Int(3),
                ["photo_mode"] = inLib.Count > 0,
                ["libs"] = new JArray(inLib),
            });
        }

        try
        {
            var used = entries.OfType<JObject>().Where(e => (string)e["region"] != null).GroupBy(e => (string)e["region"])
                .ToDictionary(g => g.Key, g => g.SelectMany(e => ((JArray)e["libs"]).Select(l => (int)l)).ToHashSet());
            var titles = RegionTitles(prov, used);
            foreach (var e in entries.OfType<JObject>())
                e.Property("region")!.AddAfterSelf(new JProperty("region_title", (string)e["region"] is { } r && titles.TryGetValue(r, out var t) ? t : null));
        }
        catch (Exception e) when (e is not OperationCanceledException) { log?.Invoke($"weathers: no region names: {e.GetType().Name}: {e.Message}"); }

        var doc = new JObject
        {
            ["format"] = "wuwa.weathers", ["version"] = 1, ["game_version"] = gameVersion,
            ["generated"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
            ["note"] = "weathers = every weather row whose data asset is a render data asset; photo_mode = a weather library offers it (photo mode's weather list per area), libs = those libraries. photo_weather 0 = no photo " +
                       "weather type (special or scripted weather); region = the asset's folder (General = Render/Data/Weather itself); region_title = the English name of the area that uses it (null when several countries or none do); file = the " +
                       "data asset's package JSON under the export root (null when it could not be exported); skipped = rows not exported " +
                       "(no usable path, or an effect data asset)",
            ["photo_weathers"] = new JArray(photo.Select(x => new JObject { ["id"] = x.Key, ["key"] = x.Value.key, ["name"] = x.Value.name, ["is_default"] = x.Value.isDefault })),
            ["weathers"] = entries,
            ["libs"] = new JObject(libs.Select(x => new JProperty(x.Key.ToString(), new JArray(x.Value)))),
            ["skipped"] = skipped,
            ["missing"] = new JArray(missing),
        };
        string path = Path.Combine(exportRoot, IndexFile.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, doc.ToString(Formatting.Indented), new UTF8Encoding(false));
        log?.Invoke($"weathers: {entries.Count} weathers in {libs.Count} libraries, {exported} data assets exported, {missing.Count} missing -> {path}");
        foreach (var m in missing) log?.Invoke("weathers: " + m);
        return new Result(entries.Count, exported, missing, path);
    }
}
