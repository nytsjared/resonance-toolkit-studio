using System.Diagnostics;
using System.Text;
using CUE4Parse.FileProvider;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>The catalog of every map and small location a user can export:
/// db_instance_dungeon akimapsource (map id -> level path), instancedungeon (the dungeons, domains and story instances that
/// use a map: titles, descriptions, sub levels, born position, mini / view map, banner) and instancedungeontitle. Field
/// slots from the game's accessors (Core/Define/Config/AkiMapSource.js, InstanceDungeon.js, InstanceDungeonTitle.js).
/// Written to Client/Content/Aki/Map/WW_MapLocations.json; banners exported unless noAssets.</summary>
public static class MapLocations
{
    const string Db = "db_instance_dungeon.db";
    public const string OutPath = "Client/Content/Aki/Map/WW_MapLocations.json";

    /// <summary>InstType names from the game's protocol enum (Proto_*Instance).</summary>
    static readonly Dictionary<int, string> InstTypes = new()
    {
        [0] = "none", [1] = "open_world_instance", [2] = "normal_instance", [3] = "mirror_instance",
        [4] = "tower_challenge", [5] = "cycle_tower_challenge", [6] = "quest_recall",
    };

    /// <summary>Folders of test and editor maps, left out (and listed).</summary>
    static readonly string[] TestTokens = { "FightTest", "/Test", "CopyPrototypeTest", "NotInFinalPackage", "Compare_Test", "MonsterTestMap", "Startup",
                                            "WPTestForDesigner", "AkiWorld_WPTest", "AkiWorld_UseCaseTest" };

    /// <summary>The map ids whose akimapsource row loads this level (the game's map table), ascending.</summary>
    public static List<int> MapIdsOf(IFileProvider prov, string level) =>
        Weapons.Table(prov, Db, "akimapsource", "MapId").Where(x => string.Equals(Pkg(x.row.Str(2)), level, StringComparison.OrdinalIgnoreCase))
            .Select(x => (int)x.key).OrderBy(x => x).ToList();

    static string Pkg(string gamePath)
    {
        if (string.IsNullOrEmpty(gamePath) || gamePath == "None") return null;
        string p = gamePath.Contains('.') ? gamePath.Substring(0, gamePath.LastIndexOf('.')) : gamePath;
        return Rules.Normalize(p, out _) ?? p.Trim('/');
    }

    /// <summary>Per instance type and sub type: how many dungeons, and the titles they show most often (the sub types have no
    /// names in the game's code).</summary>
    static JObject SubTypes(List<JObject> all)
    {
        var o = new JObject();
        foreach (var g in all.SelectMany(l => ((JArray)l["dungeons"]).OfType<JObject>())
                     .GroupBy(d => $"{(string)d["inst_type_name"]}/{(int)d["inst_sub_type"]}").OrderBy(g => g.Key, StringComparer.Ordinal))
            o[g.Key] = new JObject
            {
                ["dungeons"] = g.Count(),
                ["categories"] = new JArray(g.Select(d => (string)d["category"]).Where(x => x != null).Distinct().Take(5)),
                ["example_titles"] = new JArray(g.Select(d => (string)d["title"]).Where(x => x != null).GroupBy(x => x).OrderByDescending(x => x.Count()).Take(5).Select(x => x.Key)),
            };
        return o;
    }

    /// <summary>The region pictures: db_areaterminal (AreaTerminal.js: Id, Country, Name, TagName, Desc, Icon, TexBgLock, TexBg,
    /// SortId, GroupId, Area[], AreaForbiddenTips, AreaMapGroup[] ...; AreaTerminalGroup: Id, Name, Icon) is the world map's
    /// regional view, one entry per region (country) with its background picture (TexBg, the T_RegionalGameplayBg_* textures) and
    /// the group's emblem. Map 8 gets regions[]: one per level-instanced world, its country from the area-name marks inside its
    /// landscape cells (db_area: the mark's area, its country), its bounds from the world's index. A map with no regional picture
    /// gets its first dungeon banner as picture (picture_source says which).</summary>
    static JObject Pictures(IFileProvider prov, string exportRoot, Dictionary<string, JObject> byLevel, List<string> textures, string gameVersion,
                            string language, Action<string> log)
    {
        var notes = new JObject
        {
            ["source"] = "db_areaterminal: AreaTerminal (the world map's regional view: TexBg per region / country) and AreaTerminalGroup (emblem); " +
                         "akimap MapPic2d / MapPic3d are empty strings for every map",
        };
        var terms = Weapons.Table(prov, "db_areaterminal.db", "areaterminal", "Id");
        var groups = Weapons.Table(prov, "db_areaterminal.db", "areaterminalgroup", "Id").ToDictionary(g => (int)g.key, g => g.row);
        var areas = Weapons.Table(prov, "db_area.db", "area", "AreaId");
        var keys = terms.Select(t => t.row.Str(2)).Concat(groups.Values.Select(g => g.Str(1))).Concat(areas.Select(a => a.row.Str(7)))
            .Where(x => x != null).Distinct().ToList();
        var texts = Roles.Texts(prov, language, keys);
        string Tx(string k) => k != null && texts.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;
        string Pk(string p) => string.IsNullOrEmpty(p) ? null : Rules.Normalize(p.Contains('.') ? p.Substring(0, p.LastIndexOf('.')) : p, out _);

        // per country: its terminals (sorted), the group emblem
        var byCountry = terms.GroupBy(t => t.row.Int(1)).ToDictionary(g => g.Key, g => g.OrderBy(t => t.row.Int(8)).ThenBy(t => t.key).ToList());
        JObject CountryJson(int country)
        {
            if (!byCountry.TryGetValue(country, out var ts)) return null;
            var first = ts[0].row;
            groups.TryGetValue(first.Int(9), out var grp);
            foreach (var t in ts) { if (Pk(t.row.Str(7)) is { } bg) textures.Add(bg); }
            if (Pk(grp?.Str(2)) is { } em) textures.Add(em);
            return new JObject
            {
                ["country"] = country, ["name"] = Tx(grp?.Str(1)),
                ["picture"] = Pk(first.Str(7)), ["picture_file"] = Pk(first.Str(7)) is { } f ? f + ".png" : null,
                ["emblem"] = Pk(grp?.Str(2)), ["emblem_file"] = Pk(grp?.Str(2)) is { } e ? e + ".png" : null,
                ["more_pictures"] = new JArray(ts.Skip(1).Select(t => new JObject { ["title"] = Tx(t.row.Str(2)), ["picture"] = Pk(t.row.Str(7)) })),
            };
        }

        // area name (English) -> (area id, country); top area per country
        var areaRows = areas.ToDictionary(a => (int)a.key, a => a.row);
        var areaByName = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, a) in areas)
            if (Tx(a.Str(7)) is { } n) {   // the area's English name is its Title (slot 4 is an internal volume name)
                if (!areaByName.TryGetValue(n, out var l)) areaByName[n] = l = new List<int>(); l.Add((int)id); }

        foreach (var loc in byLevel.Values.Where(l => (string)l["group"] == "open_world_map"))
        {
            string level = (string)loc["level"];
            var mapIds = ((JArray)loc["map_ids"]).Select(x => (int)x).ToList();
            var idx = MapWorld.FromIndex(MapWorld.IndexPath(exportRoot, level), gameVersion);
            if (idx != null && idx.LevelInstances.Count > 0)
            {   // regions: one per level-instanced world
                var regions = new JArray();
                foreach (var li in idx.LevelInstances)
                {
                    string sub = (string)li["world"];
                    var sw = MapWorld.FromIndex(MapWorld.IndexPath(exportRoot, sub), gameVersion);
                    var land = sw?.Cells.Where(c => c.Grid is "Grid_Landscape" or "Grid_LegacyLandscape" && c.Min != null).ToList() ?? new List<MapWorld.Cell>();
                    var all = sw?.Cells.Where(c => c.Min != null && c.Grid.StartsWith("Grid_StaticMesh_")).ToList() ?? new List<MapWorld.Cell>();
                    var basis = land.Count > 0 ? land : all;
                    double[] rect = basis.Count == 0 ? null : new[] { basis.Min(c => c.Min[0]), basis.Min(c => c.Min[1]), basis.Max(c => c.Max[0]), basis.Max(c => c.Max[1]) };
                    // the area-name marks inside its cells -> their areas -> the country most of them belong to
                    var votes = new Dictionary<int, int>(); var names = new List<string>();
                    if (rect != null)
                        foreach (var m in MapExtras.Marks(prov, mapIds, rect, language).OfType<JObject>().Where(m => (string)m["kind"] == "area_name"))
                        {
                            double x = (double)m["location"][0], y = (double)m["location"][1];
                            if (!basis.Any(c => x >= c.Min[0] && x <= c.Max[0] && y >= c.Min[1] && y <= c.Max[1])) continue;
                            if ((string)m["title"] is not { } t || !areaByName.TryGetValue(t, out var ids)) continue;
                            names.Add(t);
                            foreach (var id in ids.Take(1)) { int co = areaRows[id].Int(2); votes[co] = votes.GetValueOrDefault(co) + 1; }
                        }
                    if (Environment.GetEnvironmentVariable("WUWA_DEBUG_REGIONS") != null)
                        log?.Invoke($"region {sub}: rect {(rect == null ? "-" : string.Join(",", rect.Select(v => v.ToString("F0"))))}, " +
                                    $"marks {(rect == null ? 0 : MapExtras.Marks(prov, mapIds, rect, language).Count)}, matched {names.Count}, areas by name {areaByName.Count}");
                    // the main area: the level-2 area (below the overworld) most of the matched areas sit in
                    var mains = new Dictionary<int, int>();
                    foreach (var t in names)
                    {
                        int id = areaByName[t][0], guard = 0;
                        while (areaRows.TryGetValue(id, out var ar) && ar.Int(1) > 2 && ar.Int(8) != 0 && guard++ < 10) id = ar.Int(8);
                        mains[id] = mains.GetValueOrDefault(id) + 1;
                    }
                    string main = mains.Count > 0 && areaRows.TryGetValue(mains.OrderByDescending(m => m.Value).First().Key, out var mr) ? Tx(mr.Str(7)) : null;
                    int country = votes.Count > 0 ? votes.OrderByDescending(v => v.Value).First().Key : 0;
                    var cj = country != 0 ? CountryJson(country) : null;
                    var maps = MapExtras.MapIdsFor(prov, sub);
                    regions.Add(new JObject
                    {
                        ["world"] = sub, ["name"] = (string)cj?["name"] ?? names.GroupBy(n => n).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault(),
                        ["main_area"] = main, ["country"] = country == 0 ? null : country, ["area_names"] = new JArray(names.Distinct().Take(12)),
                        ["data_layers"] = li["data_layers"]?.DeepClone(),
                        ["world_rect"] = rect == null ? null : new JArray(rect), ["rect_from"] = land.Count > 0 ? "landscape cells" : "static-mesh cells",
                        ["picture"] = cj?["picture"], ["picture_file"] = cj?["picture_file"], ["emblem"] = cj?["emblem"], ["emblem_file"] = cj?["emblem_file"],
                        ["also_map"] = maps.Count > 0 ? new JArray(maps) : null,
                    });
                    // the cross reference: a world that is its own map too
                    foreach (var other in byLevel.Values.Where(o => string.Equals((string)o["level"], sub, StringComparison.OrdinalIgnoreCase)))
                        other["region_of"] = new JObject { ["map_id"] = mapIds.FirstOrDefault(), ["level"] = level };
                }
                loc["regions"] = regions;
                var first = regions.OfType<JObject>().FirstOrDefault(r => r["picture"]?.Type == JTokenType.String);
                loc["picture"] = first?["picture"]; loc["picture_file"] = first?["picture_file"];
                loc["picture_source"] = first != null ? "regional view (db_areaterminal), the first region's picture; each region has its own" : null;
            }
            if (loc["picture"]?.Type != JTokenType.String)
            {   // no regional picture: none; the map's dungeon banners other than the generic checkpoint background as candidates
                loc["picture"] = null; loc["picture_file"] = null;
                loc["picture_source"] = "none found: the game has no picture for this map in its map view (akimap MapPic2d / MapPic3d empty, no regional-view entry)";
                loc["banner_candidates"] = new JArray(((JArray)loc["dungeons"]).OfType<JObject>().Select(d => (string)d["banner"])
                    .Where(x => x != null && !x.EndsWith("/T_CheckpointsBg1_UI", StringComparison.OrdinalIgnoreCase))
                    .GroupBy(x => x).OrderByDescending(g => g.Count()).Select(g => new JObject { ["banner"] = g.Key, ["banner_file"] = g.Key + ".png", ["dungeons"] = g.Count() }));
            }
        }
        notes["regional_pictures"] = new JArray(byCountry.Keys.OrderBy(k => k).Select(CountryJson));
        return notes;
    }

    public static string Run(IFileProvider prov, string exportRoot, bool noAssets, string gameVersion, string language = "en", Action<string> log = null,
                             CancellationToken cancel = default)
    {
        var sw = Stopwatch.StartNew();
        var sources = Weapons.Table(prov, Db, "akimapsource", "MapId");
        var dungeons = Weapons.Table(prov, Db, "instancedungeon", "Id");
        var titles = Weapons.Table(prov, Db, "instancedungeontitle", "Id").ToDictionary(t => t.key, t => t.row);

        // the field numbers below are the 3.x ones; 4.0 put a new field before 9 and one more before 41. Nearly every row has its
        // banner picture (25), so the place of the picture path gives the shift
        int up = Enumerable.Range(0, 8).OrderByDescending(k => dungeons.Count(x => x.row.TryStr(25 + k)?.StartsWith("/Game/", StringComparison.Ordinal) == true)).First();
        int up2 = up > 0 ? up + 1 : 0;

        // texts
        var keys = new List<string>();
        foreach (var (_, d) in dungeons) { if (d.Str(2) is { } a) keys.Add(a); if (d.Str(23 + up) is { } b) keys.Add(b); }
        foreach (var t in titles.Values) if (t.Str(1) is { } c) keys.Add(c);
        var texts = Roles.Texts(prov, language, keys.Distinct().ToList());
        string Tx(string k) => k != null && texts.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;

        // which level paths are World Partition worlds: a _Generated_ folder of cells beside the .umap
        var generated = new HashSet<string>(prov.Files.Keys.Where(k => k.Contains("/_Generated_/", StringComparison.OrdinalIgnoreCase))
            .Select(k => k.Substring(0, k.IndexOf("/_Generated_/", StringComparison.OrdinalIgnoreCase))), StringComparer.OrdinalIgnoreCase);
        bool Exists(string pkg) => prov.Files.ContainsKey(pkg + ".umap");

        var byLevel = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
        var dropped = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var banners = new List<string>();
        foreach (var (mapId, s) in sources.OrderBy(x => x.key))
        {
            string pkg = Pkg(s.Str(2));
            if (pkg == null) continue;
            string folder = pkg.Contains('/') ? pkg.Substring(0, pkg.LastIndexOf('/')) : pkg;
            if (TestTokens.Any(t => pkg.Contains(t, StringComparison.OrdinalIgnoreCase)))
            {
                dropped[folder] = dropped.GetValueOrDefault(folder) + 1;
                continue;
            }
            if (!byLevel.TryGetValue(pkg, out var loc))
            {
                bool wp = generated.Contains(pkg);
                loc = byLevel[pkg] = new JObject
                {
                    ["level"] = pkg, ["name"] = pkg.Substring(pkg.LastIndexOf('/') + 1),
                    ["kind"] = !Exists(pkg) ? "not_in_game_files" : wp ? "world_partition" : "sublevels",
                    ["group"] = pkg.Contains("UISceneLevel", StringComparison.OrdinalIgnoreCase) ? "ui_scene" : wp ? "open_world_map" : "location",
                    ["map_ids"] = new JArray(), ["load_map_mode"] = s.Int(3), ["ignore_world_origin"] = s.Bool(4), ["pak_rule"] = s.Int(1),
                    ["dungeons"] = new JArray(),
                };
            }
            ((JArray)loc["map_ids"]).Add((int)mapId);
        }
        // dungeons per map id
        var byMap = byLevel.Values.SelectMany(l => ((JArray)l["map_ids"]).Select(m => ((int)m, l))).ToDictionary(x => x.Item1, x => x.l);
        int noLevel = 0;
        foreach (var (id, d) in dungeons.OrderBy(x => x.key))
        {
            if (!byMap.TryGetValue(d.Int(1), out var loc)) { noLevel++; continue; }
            int titleId = d.Int(24 + up);
            titles.TryGetValue(titleId, out var trow);
            string banner = Pkg(d.Str(25 + up));
            if (banner != null) banners.Add(banner);
            var born = d.Ints(17 + up); var bornRot = d.Ints(18 + up);
            ((JArray)loc["dungeons"]).Add(new JObject
            {
                ["id"] = (int)id, ["map_id"] = d.Int(1),
                ["title"] = Tx(d.Str(2)), ["title_key"] = d.Str(2),
                ["category"] = Tx(trow?.Str(1)), ["category_id"] = titleId,
                ["description"] = Tx(d.Str(23 + up)),
                ["inst_type"] = d.Int(3), ["inst_type_name"] = InstTypes.GetValueOrDefault(d.Int(3), "unknown"), ["inst_sub_type"] = d.Int(4),
                ["sub_levels"] = new JArray(d.Strs(11 + up).Select(x => Pkg(x) ?? x)),
                ["born_position"] = born.Count > 0 ? new JArray(born) : null, ["born_rotation"] = bornRot.Count > 0 ? new JArray(bornRot) : null,
                ["mini_map_id"] = d.Int(10 + up), ["view_map_id"] = d.Int(54 + up2),
                ["banner"] = banner, ["banner_file"] = banner != null ? banner + ".png" : null,
            });
        }
        // per location: the first title / description / banner of its dungeons
        foreach (var loc in byLevel.Values)
        {
            var ds = ((JArray)loc["dungeons"]).OfType<JObject>().ToList();
            loc["title"] = ds.Select(x => (string)x["title"]).FirstOrDefault(x => x != null);
            loc["description"] = ds.Select(x => (string)x["description"]).FirstOrDefault(x => x != null);
            loc["categories"] = new JArray(ds.Select(x => (string)x["category"]).Where(x => x != null).Distinct());
            loc["inst_types"] = new JArray(ds.Select(x => (string)x["inst_type_name"]).Distinct());
            loc["banner"] = ds.Select(x => (string)x["banner"]).FirstOrDefault(x => x != null);
            loc["banner_file"] = loc["banner"]?.Type == JTokenType.String ? (string)loc["banner"] + ".png" : null;
            loc["index_file"] = (string)loc["kind"] == "world_partition" ? MapWorld.IndexPath("", (string)loc["level"]).TrimStart('\\', '/').Replace('\\', '/') : null;
        }

        // pictures and regions of the open-world maps (item 1)
        var pictureNotes = Pictures(prov, exportRoot, byLevel, banners, gameVersion, language, log);

        // the Switch Map tree (its area pictures and country emblems are exported with the banners)
        var navigation = Navigation(prov, language, log, banners);

        int fresh = 0, present = 0, failed = 0;
        if (!noAssets && banners.Count > 0)
        {
            var ex = new ChainExtractor(prov, new ChainOptions { OutDir = exportRoot, MaxDepth = 0, MaxPackages = int.MaxValue, WriteNiagaraTransforms = false, Cancel = cancel });
            foreach (var b in banners.Distinct(StringComparer.OrdinalIgnoreCase)) ex.Run(b, "<location banners>");
            foreach (var e in ex.Exported) { if (e.Files.Any(f => f.EndsWith("(already present)"))) present++; else fresh++; }
            failed = ex.Missing.Count + ex.Errors.Count;
        }

        var all = byLevel.Values.OrderBy(l => (string)l["group"]).ThenBy(l => (string)l["level"], StringComparer.OrdinalIgnoreCase).ToList();
        var counts = new JObject
        {
            ["map_sources"] = sources.Count, ["levels"] = all.Count, ["dungeons"] = dungeons.Count, ["dungeons_without_a_listed_level"] = noLevel,
            ["by_group"] = JObject.FromObject(all.GroupBy(l => (string)l["group"]).ToDictionary(g => g.Key, g => g.Count())),
            ["by_kind"] = JObject.FromObject(all.GroupBy(l => (string)l["kind"]).ToDictionary(g => g.Key, g => g.Count())),
            ["by_inst_type"] = JObject.FromObject(all.SelectMany(l => ((JArray)l["inst_types"]).Select(x => (string)x)).GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count())),
            ["with_banner"] = all.Count(l => l["banner"]?.Type == JTokenType.String), ["without_banner"] = all.Count(l => l["banner"]?.Type != JTokenType.String),
            ["with_title"] = all.Count(l => l["title"]?.Type == JTokenType.String),
            ["dropped_test_maps"] = dropped.Values.Sum(),
            ["banners_exported"] = fresh, ["banners_present"] = present, ["banners_failed"] = failed,
        };
        var doc = new JObject
        {
            ["format"] = "wuwa.map_locations", ["version"] = 1, ["game_version"] = gameVersion, ["tool"] = "wuwa_extract",
            ["generated"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
            ["language"] = language,
            ["notes"] = new JArray(
                "one entry per level path; map_ids are the akimapsource rows that load it; dungeons are the instancedungeon rows on those map ids",
                "kind: world_partition (cells in a _Generated_ folder: export a box with --map <level> --box, the index from --map-index), " +
                "sublevels (a classic level: export it whole with --map <level>), not_in_game_files",
                "group: open_world_map, location, ui_scene (UI backdrop levels)",
                "inst_type names from the game's protocol enum; inst_sub_type has no names in the game's code (the category is the title the game shows)",
                "born_position / born_rotation as stored (integers; position in cm)"),
            ["counts"] = counts,
            ["locations"] = new JArray(all),
            ["dropped_test_folders"] = JObject.FromObject(dropped),
            ["pictures"] = pictureNotes,
            ["sub_types"] = SubTypes(all),
            ["navigation"] = navigation,
        };
        string path = Path.Combine(exportRoot, OutPath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", doc.ToString(Formatting.Indented), new UTF8Encoding(false));
        File.Move(path + ".tmp", path, true);
        log?.Invoke($"map locations: {all.Count} levels ({string.Join(", ", ((JObject)counts["by_group"]).Properties().Select(p => $"{p.Value} {p.Name}"))}), " +
                    $"{dungeons.Count} dungeons, {counts["with_banner"]} with a banner, {dropped.Values.Sum()} test maps left out -> {path} ({sw.Elapsed.TotalSeconds:F0} s)");
        return path;
    }

    /// <summary>The game's Switch Map tree (MapConfig: the level-2 areas of db_area by country, sorted by the country's SortIndex, and
    /// within a country by StateId when it has states, then by SortIndex): countries -> groups -> areas, each with its map when it has
    /// its own (MapConfigId; else it is a part of the main map). A group is named after the areas' parent area (Jinzhou, Mengzhou ...).</summary>
    static JObject Navigation(IFileProvider prov, string language, Action<string> log, List<string> pictures)
    {
        List<(long key, Weapons.Fb row)> Rows(string db, string table, string key)
        {
            try { return Weapons.Table(prov, db, table, key); } catch (Exception e) { log?.Invoke($"map locations: {db} {table}: {e.Message}"); return new(); }
        }
        // Area.js: AreaId 0, Level 1, CountryId 2, DeliveryMarkId 3, AreaName 4, MapConfigId 5, DungeonId 6, Title 7, Father 8, ... StateId 16, SortIndex 20 (3.x; 4.0 put one more
        // field before them: the place where every number is a known state gives the shift)
        var areas = Rows("db_area.db", "area", "AreaId");
        // Country.js: Id 0, Influences 1, Title 2, ... SortIndex 9
        var countries = Rows("db_influence.db", "country", "Id");
        // State.js: StateId 0, StateName 1, CountryId 2, SortIndex 3 (the Switch Map groups)
        var states = Rows("db_area.db", "state", "StateId");
        var stateIds = states.Select(st => st.row.Int(0)).ToHashSet();
        int shift = Enumerable.Range(0, 4).Select(d => (d, ids: areas.Select(a => a.row.Int(16 + d)).Where(x => x != 0).ToList()))
            .Where(x => x.ids.Count > 0 && x.ids.All(stateIds.Contains)).OrderByDescending(x => x.ids.Distinct().Count()).ThenBy(x => x.d).Select(x => x.d).FirstOrDefault();
        // AreaReport.js: Id 0, AreaId 1, Stage 2, ..., PicResource 6: the area's exploration report picture (its first stage's)
        var reports = Rows("db_area.db", "areareport", "Id");
        string Pkp(string p) => string.IsNullOrEmpty(p) || p == "None" ? null : Rules.Normalize(p.Contains('.') ? p.Substring(0, p.LastIndexOf('.')) : p, out _);
        var areaPic = reports.Where(r => Pkp(r.row.Str(6)) != null).OrderBy(r => r.row.Int(2)).GroupBy(r => r.row.Int(1)).ToDictionary(g => g.Key, g => Pkp(g.First().row.Str(6)));
        var keys = areas.Select(a => a.row.Str(7)).Concat(countries.Select(c => c.row.Str(2))).Concat(states.Select(st => st.row.Str(1))).Where(k => k != null).Distinct().ToList();
        var tx = keys.Count > 0 ? Roles.Texts(prov, language, keys) : new Dictionary<string, string>();
        string T(string k) => k != null && tx.TryGetValue(k, out var v) ? v : null;
        var byId = areas.GroupBy(a => a.row.Int(0)).ToDictionary(g => g.Key, g => g.First().row);
        var list = new JArray();
        foreach (var cg in areas.Where(a => a.row.Int(1) == 2).GroupBy(a => a.row.Int(2))
                                .OrderBy(g => countries.FirstOrDefault(c => c.row.Int(0) == g.Key).row?.Int(9) ?? 0))
        {
            var crow = countries.FirstOrDefault(c => c.row.Int(0) == cg.Key).row;
            var groups = new JArray();
            foreach (var sg in cg.GroupBy(a => a.row.Int(16 + shift)).OrderBy(g => g.Key))
            {
                int father = sg.GroupBy(a => a.row.Int(8)).OrderByDescending(g => g.Count()).First().Key;
                var srow = states.FirstOrDefault(st => st.row.Int(0) == sg.Key).row;
                groups.Add(new JObject
                {
                    ["state_id"] = sg.Key == 0 ? null : sg.Key, ["parent_area"] = father,
                    ["title"] = sg.Key == 0 ? null : T(srow?.Str(1)) ?? T(byId.TryGetValue(father, out var fr) ? fr.Str(7) : null),
                    ["areas"] = new JArray(sg.OrderBy(a => a.row.Int(20 + shift)).ThenBy(a => a.row.Int(0)).Select(a => new JObject
                    {
                        ["area_id"] = a.row.Int(0), ["title"] = T(a.row.Str(7)), ["title_key"] = a.row.Str(7),
                        ["map_id"] = a.row.Int(5) is int m && m != 0 ? m : null, ["delivery_mark_id"] = a.row.Int(3), ["sort"] = a.row.Int(20 + shift),
                        ["picture"] = areaPic.TryGetValue(a.row.Int(0), out var ap) ? ap : null,
                        ["picture_file"] = areaPic.TryGetValue(a.row.Int(0), out var ap2) ? ap2 + ".png" : null,
                    })),
                });
            }
            string logo = Pkp(crow?.Str(4));
            if (logo != null) pictures.Add(logo);
            list.Add(new JObject { ["country_id"] = cg.Key, ["title"] = T(crow?.Str(2)), ["sort"] = crow?.Int(9), ["logo_file"] = logo != null ? logo + ".png" : null, ["groups"] = groups });
        }
        pictures.AddRange(areaPic.Values);
        return new JObject
        {
            ["pictures_note"] = "areas[].picture: the area's exploration report picture (db_area areareport PicResource, first stage); country logo_file: the country emblem (a white mask)",
            ["note"] = "the Switch Map view: countries, then (for countries with states) groups named after their parent area, then the areas; " +
                       "an area without map_id is a part of the main map (map 8 for Huanglong / Rinascita / The Black Shores)",
            ["countries"] = list,
        };
    }
}
