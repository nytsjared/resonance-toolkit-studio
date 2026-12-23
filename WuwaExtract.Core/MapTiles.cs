using System.Diagnostics;
using System.Text;
using CUE4Parse.FileProvider;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>The game's own world map as a picker background: the tiles of one MapId from
/// ConfigDB db_mapfog fogtextureconfig, their world rectangles from the game's tile formula (MapDefine.DETAIL_TILE_REALSIZE =
/// 850 m; MapUtil.GetTilePosition: tile x = ceil(worldX / 85000), tile y = ceil(-worldY / 85000)), the map's name / father /
/// floor from db_map akimap, its marks from db_map_mark mapmark, and the area names from db_area. Field slots are read from
/// the game's accessors (Core/Define/Config/*.js). Written to UI/UIResources/UiWorldMap/Image/MapTiles/WW_MapTiles_&lt;MapId&gt;.json.</summary>
public static class MapTiles
{
    public const double TileCm = 85000;
    public const string Folder = "Client/Content/Aki/UI/UIResources/UiWorldMap/Image/MapTiles";

    static List<(long key, Weapons.Fb row)> Table(IFileProvider prov, string db, string table, Action<string> log, params string[] keys)
    {
        foreach (var k in keys)
        {
            try { return Weapons.Table(prov, db, table, k); }
            catch (Exception) { }
        }
        log?.Invoke($"map tiles: {db} {table}: not read (key column not one of {string.Join(", ", keys)})");
        return new List<(long, Weapons.Fb)>();
    }

    /// <summary>(text id, row) of a ConfigDB table filtered by its MapId column.</summary>
    static List<(string key, Weapons.Fb row)> ByMap(IFileProvider prov, string db, string table, string keyColumn, int mapId)
    {
        var rows = new List<(string, Weapons.Fb)>();
        ModelNames.Rows(prov, "Client/Content/Aki/ConfigDB/" + db, $"SELECT {keyColumn}, BinData FROM {table} WHERE MapId = {mapId}", rd =>
        {
            if (rd.IsDBNull(1) || rd.GetValue(1) is not byte[] b || b.Length < 8) return;
            rows.Add((Convert.ToString(rd.GetValue(0), System.Globalization.CultureInfo.InvariantCulture), new Weapons.Fb(b)));
        });
        return rows;
    }

    /// <summary>tile "x_y" -> world rect (cm): X (x-1)*85000 .. x*85000, Y -y*85000 .. -(y-1)*85000.</summary>
    public static double[] Rect(int x, int y) => new[] { (x - 1) * TileCm, -y * TileCm, x * TileCm, -(y - 1) * TileCm };

    static Dictionary<string, string> byName;
    /// <summary>A bare tile name: in the tile folder when it is there, else wherever a texture of that name is (the other maps keep
    /// their tiles in their own folders).</summary>
    static string Find(string usual, string name)
    {
        // the game's own lookup first: a tile name is an id in db_ui_resource (MapConfig.GetUiResourcePathById); map 902's
        // T_JKMapTiles_<block>_UI ids point to JKTiles/T_JKTiles_<block>_UI
        if (UiResource(name) is { } ui && prov0.Files.ContainsKey(ui + ".uasset")) return ui;
        if (prov0.Files.ContainsKey(usual + ".uasset")) return usual;
        byName ??= prov0.Files.Keys.Where(k => k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase) && k.Contains("/UI/", StringComparison.OrdinalIgnoreCase))
            .GroupBy(k => Path.GetFileNameWithoutExtension(k), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Substring(0, g.First().Length - ".uasset".Length), StringComparer.OrdinalIgnoreCase);
        return byName.TryGetValue(name, out var p) ? p : usual;
    }
    static IFileProvider prov0;
    static Dictionary<string, string> uiResources;

    /// <summary>A UI resource id -> its package (db_ui_resource uiresource: Id, Path, PcPath; the PC path when there is one).</summary>
    static string UiResource(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        if (uiResources == null)
        {
            uiResources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                ModelNames.Rows(prov0, "Client/Content/Aki/ConfigDB/db_ui_resource.db", "SELECT Id, Path, PcPath FROM uiresource", rd =>
                {
                    string k = rd.IsDBNull(0) ? null : rd.GetString(0);
                    string pc = rd.IsDBNull(2) ? null : rd.GetString(2), path = rd.IsDBNull(1) ? null : rd.GetString(1);
                    string v = !string.IsNullOrEmpty(pc) ? pc : path;
                    if (k != null && !string.IsNullOrEmpty(v)) uiResources[k] = v;
                });
            }
            catch (Exception) { }
        }
        if (!uiResources.TryGetValue(id, out var gp)) return null;
        return MapManifest.StripIndex(Rules.Normalize(gp.Contains('.') ? gp.Substring(0, gp.LastIndexOf('.')) : gp, out _) ?? gp);
    }

    public static JObject Run(IFileProvider prov, string exportRoot, int mapId, bool noAssets, string gameVersion, string language = "en",
                              Action<string> log = null, CancellationToken cancel = default)
    {
        var sw = Stopwatch.StartNew();
        prov0 = prov;
        // tiles
        var tiles = new JArray();
        var mine = ByMap(prov, "db_mapfog.db", "fogtextureconfig", "Id", mapId);
        var texPkgs = new List<string>();
        foreach (var (key, r) in mine)
        {
            string block = r.Str(1);
            int x = 0, y = 0;
            var parts = block?.Split('_');
            bool ok = parts?.Length == 2 && int.TryParse(parts[0], out x) && int.TryParse(parts[1], out y);
            // a bare texture name lives in the tile folder (HD tiles in its HD subfolder); a path is a package path
            string P(int slot, string sub) => r.Str(slot) is { Length: > 0 } s && s != "None"
                ? s.Contains('/') ? MapManifest.StripIndex(Rules.Normalize(s, out _) ?? s) : Find(Folder + sub + "/" + s, s) : null;
            string tile = P(4, ""), hd = P(6, "/HD"), mini = P(5, "");
            if (tile != null) texPkgs.Add(tile);
            if (hd != null) texPkgs.Add(hd);
            tiles.Add(new JObject
            {
                ["id"] = key, ["block"] = block, ["x"] = ok ? x : null, ["y"] = ok ? y : null,
                ["image"] = tile, ["image_file"] = tile != null ? tile + ".png" : null,
                ["image_missing"] = tile == null || !prov.Files.ContainsKey(tile + ".uasset"),   // not in the mounted paks: draw a blank tile
                ["hd_image"] = hd, ["hd_image_file"] = hd != null ? hd + ".png" : null, ["mini_image"] = mini,
                ["world_rect"] = ok ? new JArray(Rect(x, y)) : null,
                ["gravity_flip"] = r.Int(3), ["sub_map_group_id"] = r.Int(9),
                ["tile_load_filter_by_area"] = r.Ints(10) is { Count: > 0 } f ? new JArray(f) : null,
            });
        }
        // the map row
        var maps = Table(prov, "db_map.db", "akimap", log, "MapId", "Id");
        var mapRow = maps.FirstOrDefault(m => m.row.Int(0) == mapId).row;
        // marks
        var marks = ByMap(prov, "db_map_mark.db", "mapmark", "MarkId", mapId);
        var areas = Table(prov, "db_area.db", "area", log, "AreaId", "Id");
        var textKeys = new List<string>();
        if (mapRow?.Str(1) is { } mn) textKeys.Add(mn);
        foreach (var (_, m) in marks) if (m.Str(18) is { } t) textKeys.Add(t);
        foreach (var (_, a) in areas) { if (a.Str(4) is { } an) textKeys.Add(an); if (a.Str(7) is { } at) textKeys.Add(at); }
        var texts = textKeys.Count > 0 ? Roles.Texts(prov, language, textKeys.Distinct().ToList()) : new Dictionary<string, string>();
        string Tx(string k) => k != null && texts.TryGetValue(k, out var v) ? v : null;

        var markArr = new JArray();
        foreach (var (key, m) in marks)
        {
            var v = m.Table(27);
            markArr.Add(new JObject
            {
                ["id"] = key, ["object_type"] = m.Int(9), ["title_key"] = m.Str(18), ["title"] = Tx(m.Str(18)),
                ["position"] = v == null ? null : new JArray(v.Int(0), v.Int(1), v.Int(2)),
                ["entity_config_id"] = m.Int(7), ["relative_type"] = m.Int(4), ["relative_id"] = m.Int(6),
                ["show_priority"] = m.Int(10), ["multi_map_floor_id"] = m.Int(24),
                ["show_range"] = m.Ints(11) is { Count: 2 } sr ? new JArray(sr) : null,   // the map zoom range the name shows in (low = zoomed out)
            });
        }
        var areaArr = new JArray(areas.Select(a => new JObject
        {
            ["id"] = a.key, ["name_key"] = a.row.Str(4), ["name"] = Tx(a.row.Str(4)), ["title"] = Tx(a.row.Str(7)),
            ["map_config_id"] = a.row.Int(5), ["delivery_mark_id"] = a.row.Int(3), ["father"] = a.row.Int(8), ["level"] = a.row.Int(1),
        }));

        // floors (db_map multimap; MultiMap.js: Id, GroupId, MapId, GravityFlip, Floor, MapTilePath[], MiniMapTilePath[], Area[], Mark[],
        // ConditionId, FloorName, FloorIcon)
        var floorRows = Table(prov, "db_map.db", "multimap", log, "Id").Where(f => f.row.Int(2) == mapId)
            .Select(f => (key: f.key.ToString(System.Globalization.CultureInfo.InvariantCulture), f.row)).ToList();
        var floorTexts = Roles.Texts(prov, language, floorRows.Select(f => f.row.Str(10)).Where(x => x != null).Distinct().ToList());
        var areaNames = new Dictionary<int, string>();
        var floors = new JArray(floorRows.Select(f => new JObject
        {
            ["id"] = f.key, ["group_id"] = f.row.Int(1), ["floor"] = f.row.Int(4), ["gravity_flip"] = f.row.Int(3),
            ["name_key"] = f.row.Str(10), ["name"] = f.row.Str(10) is { } fk && floorTexts.TryGetValue(fk, out var fn) ? fn : null,
            ["tiles"] = new JArray(f.row.Strs(5)), ["mini_tiles"] = new JArray(f.row.Strs(6)), ["areas"] = new JArray(f.row.Ints(7)), ["area_names"] = null,
            ["condition_id"] = f.row.Int(9), ["icon"] = f.row.Str(11),
        }));
        // floor tiles: the block is in the texture name (T_MapSubTiles_<x>_<y>_...); placed like the map's tiles
        foreach (var fl in floors.OfType<JObject>())
        {
            var entries = new JArray();
            foreach (var tn in ((JArray)fl["tiles"]).Select(x => (string)x).Where(x => !string.IsNullOrEmpty(x)))
            {
                var m = System.Text.RegularExpressions.Regex.Match(tn, @"_(-?\d+)_(-?\d+)_");
                string img = tn.Contains('/') ? MapManifest.StripIndex(Rules.Normalize(tn, out _) ?? tn) : Find(Folder + "/" + tn, tn);
                bool okb = m.Success;
                int fx = okb ? int.Parse(m.Groups[1].Value) : 0, fy = okb ? int.Parse(m.Groups[2].Value) : 0;
                bool missing = !prov.Files.ContainsKey(img + ".uasset");
                if (!missing) texPkgs.Add(img);
                entries.Add(new JObject
                {
                    ["name"] = tn, ["x"] = okb ? fx : null, ["y"] = okb ? fy : null, ["world_rect"] = okb ? new JArray(Rect(fx, fy)) : null,
                    ["image"] = img, ["image_file"] = img + ".png", ["image_missing"] = missing,
                });
            }
            fl["tile_entries"] = entries;
        }

        // picture swaps (db_map blockswitch: Id, Block, MapTilePath, MiniMapTilePath, MapConfigId, GravityFlip, Priority): a block's
        // picture after an unlock; of the unlocked swaps the game shows the one with the highest priority (MapModel.CheckUnlockMapBlockIds)
        var switches = Table(prov, "db_map.db", "blockswitch", log, "Id")
            .Where(b => (b.row.Int(4) == 0 ? 8 : b.row.Int(4)) == mapId).ToList();
        var tileByBlock = tiles.OfType<JObject>().Where(t => (string)t["block"] != null).GroupBy(t => (string)t["block"]).ToDictionary(g => g.Key, g => g.First());
        foreach (var g in switches.GroupBy(b => b.row.Str(1)))
        {
            if (g.Key == null || !tileByBlock.TryGetValue(g.Key, out var tile)) continue;
            var list = new JArray();
            foreach (var (id, row) in g.OrderBy(b => b.row.Int(6)).ThenBy(b => b.key))
            {
                string name = row.Str(2);
                if (string.IsNullOrEmpty(name)) continue;
                string img = name.Contains('/') ? MapManifest.StripIndex(Rules.Normalize(name, out _) ?? name) : Find(Folder + "/" + name, name);
                bool missing = !prov.Files.ContainsKey(img + ".uasset");
                if (!missing) texPkgs.Add(img);
                list.Add(new JObject { ["id"] = id, ["priority"] = row.Int(6), ["image"] = img, ["image_file"] = img + ".png", ["image_missing"] = missing });
            }
            tile["switches"] = list;
            var last = list.OfType<JObject>().Where(x => (bool?)x["image_missing"] != true).LastOrDefault();
            tile["latest_image_file"] = last?["image_file"]?.DeepClone();
        }

        // floor area names (English)
        var nameById = areaArr.OfType<JObject>().Where(a => a["id"] != null).GroupBy(a => (long)a["id"]).ToDictionary(g => g.Key, g => (string)g.First()["title"]);
        foreach (var fl in floors.OfType<JObject>())
            fl["area_names"] = new JArray(((JArray)fl["areas"]).Select(a => nameById.TryGetValue((long)a, out var n) ? n : null).Where(n => n != null).Distinct());

        // tile images
        int fresh = 0, present = 0, failed = 0;
        if (!noAssets)
        {
            var ex = new ChainExtractor(prov, new ChainOptions { OutDir = exportRoot, MaxDepth = 0, MaxPackages = int.MaxValue, WriteNiagaraTransforms = false, Cancel = cancel });
            foreach (var t in texPkgs) ex.Run(t, "<map tiles>");
            foreach (var e in ex.Exported) { if (e.Files.Any(f => f.EndsWith("(already present)"))) present++; else fresh++; }
            failed = ex.Missing.Count + ex.Errors.Count;
        }
        var doc = new JObject
        {
            ["format"] = "wuwa.map_tiles", ["version"] = 1, ["game_version"] = gameVersion, ["tool"] = "wuwa_extract",
            ["generated"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
            ["map_id"] = mapId, ["map_name_key"] = mapRow?.Str(1), ["map_name"] = Tx(mapRow?.Str(1)),
            ["father_map"] = mapRow?.Int(2), ["floor"] = mapRow?.Int(4),
            ["map_pic_2d"] = mapRow?.Str(7), ["map_pic_3d"] = mapRow?.Str(6),
            ["tile_size_cm"] = TileCm,
            ["formula"] = "tile x_y covers world X (x-1)*85000 .. x*85000 and world Y -y*85000 .. -(y-1)*85000 (cm); map up = world -Y " +
                          "(MapDefine DETAIL_TILE_REALSIZE 850 m, MapUtil.GetTilePosition, world2UiUnit (0.01, -0.01, 0.01))",
            ["stitching"] = "columns by ascending x (left to right), rows by DESCENDING y (the largest y at the top); a tile image's left edge is " +
                            "world_rect min X and its top edge world_rect min Y. Pixel of a world point: px = (X / 85000 - (x_min - 1)) * size, " +
                            "py = (y_max + Y / 85000) * size (checked: edges of neighbouring tiles match, and placed meshes land on the drawn buildings)",
            ["locked_note"] = "fogtextureconfig has no lock flag; the unexplored overlay is the fog tiles (FogTilePath), left out",
            ["mark_position_note"] = "mapmark MarkVector is an IntVector; its unit is checked against the world in the reply",
            ["switches_note"] = "tiles[].switches: pictures the game swaps in after unlocks (quest progress), lowest priority first; " +
                                "latest_image_file = the one shown once everything is unlocked",
            ["floors_note"] = "a floor is a display layer of the map view: it shows its own tiles (floors[].tiles) while the player is in one of its " +
                              "areas (floors[].areas, db_area ids; the game's WorldMapSubMapItem / GetSubMapConfigByAreaId); not a Z range, a set of cells or a " +
                              "data layer: the world's cells are the same for every floor",
            ["tiles"] = tiles, ["marks"] = markArr, ["areas"] = areaArr, ["floors"] = floors,
        };
        string path = Path.Combine(exportRoot, Folder.Replace('/', Path.DirectorySeparatorChar), $"WW_MapTiles_{mapId}.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        AtomicFile.WriteAllText(path, doc.ToString(Formatting.Indented));
        log?.Invoke($"map tiles {mapId}: {tiles.Count} tiles ({texPkgs.Count} images: {fresh} exported, {present} already present, {failed} failed), " +
                    $"{markArr.Count} marks, {areaArr.Count} areas, {floors.Count} floors -> {path} ({sw.Elapsed.TotalSeconds:F0} s)");
        return doc;
    }
}
