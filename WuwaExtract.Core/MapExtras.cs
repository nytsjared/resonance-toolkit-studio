using System.Diagnostics;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse.UE4.Objects.Core.Math;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>Map-wide pieces of a chunk export: the map ids of a world, the
/// game's placed entities (db_level_entity), map marks (db_map_mark) and one coarse terrain heightmap per world.</summary>
public static class MapExtras
{
    // ------------------------------------------------------------------ map ids

    static Dictionary<string, List<int>> mapIdsByLevel;
    static readonly object Lock = new();

    /// <summary>The akimapsource map ids that load a level (path without extension).</summary>
    public static List<int> MapIdsFor(IFileProvider prov, string level)
    {
        lock (Lock)
        {
            if (mapIdsByLevel == null)
            {
                mapIdsByLevel = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    foreach (var (id, row) in Weapons.Table(prov, "db_instance_dungeon.db", "akimapsource", "MapId"))
                    {
                        string p = row.Str(2);
                        if (string.IsNullOrEmpty(p)) continue;
                        p = p.Contains('.') ? p.Substring(0, p.LastIndexOf('.')) : p;
                        p = Rules.Normalize(p, out _) ?? p.Trim('/');
                        if (!mapIdsByLevel.TryGetValue(p, out var l)) mapIdsByLevel[p] = l = new List<int>();
                        l.Add((int)id);
                    }
                }
                catch (Exception) { }
            }
            return mapIdsByLevel.TryGetValue(level, out var r) ? r : new List<int>();
        }
    }

    // ------------------------------------------------------------------ entities

    public sealed record Entity(int Id, int MapId, int EntityId, string Blueprint, string Name, bool Hidden, int AreaId, double[] Location, double[] Rotation, double[] Scale);

    static readonly Dictionary<int, List<Entity>> entityCache = new();

    /// <summary>db_level_entity rows of a map (LevelEntityConfig.js: Id, MapId, EntityId, BlueprintType, Name, InSleep, IsHidden,
    /// AreaId, IsScaleEnabled, Transform[] of IntVector, ComponentsData). Transform: [0] location in 1/100 cm, [1] rotation in
    /// 1/100 degree (X roll, Y pitch, Z yaw), [2] scale x 100.</summary>
    public static List<Entity> Entities(IFileProvider prov, int mapId)
    {
        lock (entityCache)
        {
            if (entityCache.TryGetValue(mapId, out var hit)) return hit;
            var list = new List<Entity>();
            ModelNames.Rows(prov, "Client/Content/Aki/ConfigDB/db_level_entity.db", $"SELECT BinData FROM levelentityconfig WHERE MapId = {mapId}", rd =>
            {
                if (rd.IsDBNull(0) || rd.GetValue(0) is not byte[] b || b.Length < 8) return;
                var f = new Weapons.Fb(b);
                var t = f.Tables(9);
                double[] V(int k, double div) => t.Count > k ? new[] { t[k].Int(0) / div, t[k].Int(1) / div, t[k].Int(2) / div } : null;
                var rot = V(1, 100.0);
                list.Add(new Entity(f.Int(0), f.Int(1), f.Int(2), f.Str(3), f.Str(4), f.Bool(6), f.Int(7), V(0, 100.0),
                                    rot == null ? null : new[] { rot[1], rot[2], rot[0] }, V(2, 100.0)));
            });
            return entityCache[mapId] = list;
        }
    }

    static bool In(double[] box, double x, double y) => x >= box[0] && x <= box[2] && y >= box[1] && y <= box[3];

    /// <summary>The entities in the box as placeholders: kind entity, blueprint type, editor name, transform.</summary>
    public static JArray EntityPlaceholders(IFileProvider prov, IEnumerable<int> mapIds, double[] box)
    {
        var a = new JArray();
        foreach (int m in mapIds.Distinct())
            foreach (var e in Entities(prov, m))
                if (e.Location != null && In(box, e.Location[0], e.Location[1]))
                    a.Add(new JObject
                    {
                        ["kind"] = "entity", ["id"] = $"entity:{m}:{e.EntityId}", ["map_id"] = m, ["entity_id"] = e.EntityId, ["config_id"] = e.Id,
                        ["blueprint_type"] = e.Blueprint, ["editor_name"] = e.Name, ["hidden"] = e.Hidden, ["area_id"] = e.AreaId,
                        ["world"] = new JObject
                        {
                            ["location"] = new JArray(e.Location), ["rotation_pyr_degrees"] = e.Rotation == null ? null : new JArray(e.Rotation),
                            ["scale"] = e.Scale == null ? null : new JArray(e.Scale),
                        },
                    });
        return a;
    }

    // ------------------------------------------------------------------ marks

    /// <summary>The map marks in the box (db_map_mark mapmark, MapMark.js slots): area names (object type 1), teleporters (marks
    /// with quick travel) and the others, with the English title. Position: the mark's entity transform from db_level_entity when
    /// the mark names one (EntityConfigId), else its MarkVector.</summary>
    public static JArray Marks(IFileProvider prov, IEnumerable<int> mapIds, double[] box, string language = "en")
    {
        var rows = new List<(int map, Weapons.Fb row)>();
        foreach (int m in mapIds.Distinct())
            ModelNames.Rows(prov, "Client/Content/Aki/ConfigDB/db_map_mark.db", $"SELECT BinData FROM mapmark WHERE MapId = {m}", rd =>
            {
                if (!rd.IsDBNull(0) && rd.GetValue(0) is byte[] b && b.Length >= 8) rows.Add((m, new Weapons.Fb(b)));
            });
        var texts = Roles.Texts(prov, language, rows.Select(r => r.row.Str(18)).Where(x => x != null).Distinct().ToList());
        var a = new JArray();
        // teleporters (db_teleporter Teleporter: Id, MapId, ObjectId, FogId, Type, TeleportEntityConfigId, ...): positions from their entity
        var marksByRelative = rows.Where(x => x.row.Int(6) != 0).GroupBy(x => x.row.Int(6)).ToDictionary(g => g.Key, g => g.First().row);
        var teleByEntity = new Dictionary<int, JObject>();
        foreach (int m in mapIds.Distinct())
            ModelNames.Rows(prov, "Client/Content/Aki/ConfigDB/db_teleporter.db", $"SELECT BinData FROM teleporter WHERE MapId = {m}", rd =>
            {
                if (rd.IsDBNull(0) || rd.GetValue(0) is not byte[] b || b.Length < 8) return;
                var t = new Weapons.Fb(b);
                int cfg = t.Int(5);
                if (Entities(prov, m).FirstOrDefault(e => e.EntityId == cfg) is not { Location: { } loc } ent || !In(box, loc[0], loc[1])) return;
                marksByRelative.TryGetValue(t.Int(0), out var mk);
                a.Add(teleByEntity[cfg] = new JObject
                {
                    ["id"] = $"teleporter:{t.Int(0)}", ["map_id"] = m, ["kind"] = "teleporter", ["teleporter_type"] = t.Int(4),
                    ["title"] = mk?.Str(18) is { } k2 && texts.TryGetValue(k2, out var t2) ? t2 : null,
                    ["location"] = new JArray(loc), ["rotation_pyr_degrees"] = ent.Rotation == null ? null : new JArray(ent.Rotation),
                    ["position_from"] = "entity", ["entity_config_id"] = cfg, ["blueprint_type"] = ent.Blueprint,
                });
            });
        foreach (var (m, r) in rows)
        {
            double[] pos = null; string source = null;
            int cfg = r.Int(7);
            if (cfg != 0 && Entities(prov, m).FirstOrDefault(e => e.EntityId == cfg) is { Location: { } loc }) { pos = loc; source = "entity"; }
            else if (r.Table(27) is { } v) { pos = new double[] { v.Int(0), v.Int(1), v.Int(2) }; source = "mark_vector"; }
            if (pos == null || !In(box, pos[0], pos[1])) continue;
            int type = r.Int(9);
            if (cfg != 0 && teleByEntity.TryGetValue(cfg, out var tele))
            {   // the teleporter's own map mark: its title and type go on the teleporter entry
                if (tele["title"]?.Type is null or JTokenType.Null && r.Str(18) is { } tk && texts.TryGetValue(tk, out var tt)) tele["title"] = tt;
                tele["mark_id"] = r.Int(0); tele["object_type"] = type;
                continue;
            }
            a.Add(new JObject
            {
                ["id"] = r.Int(0), ["map_id"] = m, ["object_type"] = type,
                ["kind"] = type == 1 ? "area_name" : r.Int(14) != 0 ? "teleporter" : "other",
                ["title"] = r.Str(18) is { } k && texts.TryGetValue(k, out var t) ? t : null,
                ["location"] = new JArray(pos), ["position_from"] = source, ["entity_config_id"] = cfg == 0 ? null : cfg,
                ["floor_id"] = r.Int(24) == 0 ? null : r.Int(24),
            });
        }
        return a;
    }

    // ------------------------------------------------------------------ region terrain

    /// <summary>One coarse 16-bit heightmap of a world's landscape (Grid_Landscape and Grid_LegacyLandscape cells), from the
    /// landscape heightmaps averaged into pixels of mPerPx metres. Written beside the world as
    /// WW_RegionTerrain_&lt;world&gt;_&lt;m&gt;m.png + .json (rect, height range, formula); reused when present for this game version.</summary>
    public static JObject RegionTerrain(IFileProvider prov, string exportRoot, IEnumerable<MapWorld.Cell> worldCells, string world, double mPerPx, string gameVersion,
                                        Action<string> log, CancellationToken cancel)
    {
        string leaf = world.Substring(world.LastIndexOf('/') + 1);
        string tag = mPerPx.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        string dir = Path.GetDirectoryName(Path.Combine(exportRoot, world.Replace('/', Path.DirectorySeparatorChar)))!;
        string png = Path.Combine(dir, $"WW_RegionTerrain_{leaf}_{tag}m.png"), json = Path.ChangeExtension(png, ".json");
        string rel(string f) => Path.GetRelativePath(exportRoot, f).Replace(Path.DirectorySeparatorChar, '/');
        if (File.Exists(json) && File.Exists(png))
            try
            {
                var old = JObject.Parse(File.ReadAllText(json));
                // written for this game version, with the failed cells listed (older sidecars only counted them)
                if ((string)old["game_version"] == gameVersion && old["failed_cells"] != null && old["cells_with_repeated_texture_names"] != null) { old["already_present"] = true; return old; }
            }
            catch (JsonException) { }

        var sw = Stopwatch.StartNew();
        var cells = worldCells.Where(c => c.Kind == "level" && c.Grid is "Grid_Landscape" or "Grid_LegacyLandscape" && c.Min != null).ToList();
        if (cells.Count == 0) return null;
        double res = mPerPx * 100;
        double x0 = cells.Min(c => c.Min[0]), y0 = cells.Min(c => c.Min[1]), x1 = cells.Max(c => c.Max[0]), y1 = cells.Max(c => c.Max[1]);
        int W = Math.Max(1, (int)Math.Ceiling((x1 - x0) / res)), H = Math.Max(1, (int)Math.Ceiling((y1 - y0) / res));
        var sum = new double[W * H]; var cnt = new int[W * H];
        int comps = 0, failed = 0, failedComponents = 0, repeatedNames = 0;
        var failedCells = new JArray();
        void Fail(MapWorld.Cell cell, string reason, string component = null)
        {
            failed++;
            if (component != null) failedComponents++;
            var o = new JObject { ["cell"] = cell.Name, ["readable_name"] = cell.Readable, ["package"] = cell.Package, ["reason"] = reason };
            if (component != null) o["component"] = component;
            failedCells.Add(o);
        }
        using var imports = new ImportCache();   // the cells refer to the same materials and blueprints
        foreach (var cell in cells)
        {
            cancel.ThrowIfCancellationRequested();
            var c = new MapManifest.Ctx { P = new MapManifest.Packages(prov), Prov = prov };
            try
            {
                var exports = c.P.Load(cell.Package);
                var wo = exports?.OfType<JObject>().FirstOrDefault(o => (string)o["Type"] == "World");
                var level = c.P.Resolve(wo?["PersistentLevel"]);
                if (level == null) { Fail(cell, cell.Package == null ? "no level package (not in the game files)" : "no level in the package"); continue; }
                MapManifest.Level(c, cell.Package, level, cell.Transform ?? FTransform.Identity);
                if (c.Landscape.Count == 0) continue;
                var pkg = prov.LoadPackage(prov.TryGetGameFile(cell.Package + ".umap", out var gf) ? gf : prov[cell.Package]);
                // a cell package can hold several landscape proxies, each with its own Texture2D_0..: a texture is found by its
                // name and its outer (the proxy), as the landscape export finds them ("Texture2D'World:PersistentLevel.<proxy>.Texture2D_0'")
                var textures = pkg.GetExports().OfType<UTexture2D>().ToList();
                if (textures.GroupBy(t => t.Name).Any(g => g.Count() > 1)) repeatedNames++;   // read by name alone, such a cell used to fail
                var decoded = new Dictionary<string, (int w, int h, ushort[] v)>();
                foreach (var e in c.Landscape.OfType<JObject>())
                {
                    var parts = ((string)e["heightmap_texture"])?.Trim('\'').Split('\'', '.', ':').Where(s => s.Length > 0).ToArray();
                    string tn = parts?.Length >= 2 ? parts[^1] : null, outer = parts?.Length >= 2 ? parts[^2] : null;
                    var tex = tn == null ? null : textures.FirstOrDefault(t => t.Name == tn && t.Outer?.Name == outer);
                    if (tex == null) { Fail(cell, "height texture not in the cell package", (string)e["id"]); continue; }
                    string key = outer + "." + tn;
                    if (!decoded.TryGetValue(key, out var hm))
                    {
                        var img = MapWorld.DecodeHeights(tex);
                        if (img == null) { Fail(cell, "height texture did not decode", (string)e["id"]); continue; }
                        decoded[key] = hm = img.Value;
                    }
                    var loc = e["world"]["location"].ToObject<double[]>(); var sc = e["world"]["scale"].ToObject<double[]>();
                    int n = (int)e["component_size_quads"], sub = (int)e["subsection_size_quads"], ns = (int)e["num_subsections"];
                    var bias = e["heightmap_scale_bias"];
                    double bz = (double)bias["Z"], bw = (double)bias["W"];
                    int step = Math.Max(1, (int)(res / Math.Max(1, sc[0]) / 2));
                    for (int qy = 0; qy <= n; qy += step)
                        for (int qx = 0; qx <= n; qx += step)
                        {
                            int sx = Math.Min(qx / sub, ns - 1), sy = Math.Min(qy / sub, ns - 1);
                            int u = (int)Math.Round(bz * hm.w) + sx * (sub + 1) + (qx - sx * sub);
                            int v = (int)Math.Round(bw * hm.h) + sy * (sub + 1) + (qy - sy * sub);
                            if (u < 0 || v < 0 || u >= hm.w || v >= hm.h) continue;
                            double z = loc[2] + (hm.v[v * hm.w + u] - 32768) / 128.0 * sc[2];
                            double X = loc[0] + qx * sc[0], Y = loc[1] + qy * sc[1];
                            int px = (int)((X - x0) / res), py = (int)((Y - y0) / res);
                            if (px < 0 || py < 0 || px >= W || py >= H) continue;
                            sum[py * W + px] += z; cnt[py * W + px]++;
                        }
                    comps++;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Fail(cell, ex.GetType().Name + ": " + ex.Message); }
        }
        double zmin = double.MaxValue, zmax = double.MinValue;
        for (int i = 0; i < sum.Length; i++) if (cnt[i] > 0) { double z = sum[i] / cnt[i]; zmin = Math.Min(zmin, z); zmax = Math.Max(zmax, z); }
        if (zmin > zmax) return null;
        var vals = new ushort[W * H];
        double span = Math.Max(1e-6, zmax - zmin);
        for (int i = 0; i < sum.Length; i++)
            if (cnt[i] > 0) vals[i] = (ushort)(1 + Math.Round((sum[i] / cnt[i] - zmin) / span * 65534));
        Png.WriteGray16(png, W, H, vals);
        var doc = new JObject
        {
            ["format"] = "wuwa.region_terrain", ["version"] = 1, ["game_version"] = gameVersion, ["world"] = world,
            ["file"] = rel(png), ["size"] = new JArray(W, H), ["m_per_px"] = mPerPx,
            ["world_rect"] = new JArray(x0, y0, x0 + W * res, y0 + H * res),
            ["z_min"] = Math.Round(zmin, 1), ["z_max"] = Math.Round(zmax, 1),
            ["formula"] = "pixel (px, py) covers world X x0 + px * m_per_px * 100 .. +1 pixel and Y y0 + py * m_per_px * 100 (cm; row 0 at the smallest Y); " +
                          "value v = 0: no landscape there; else z = z_min + (v - 1) / 65534 * (z_max - z_min) (cm), the average landscape height in the pixel",
            ["landscape_cells"] = cells.Count, ["components"] = comps, ["failed"] = failed,
            ["failed_cells"] = failedCells, ["failed_components"] = failedComponents,
            ["cells_with_repeated_texture_names"] = repeatedNames,   // cells whose package holds two textures of one name (several landscape proxies)   // failed = cells + components that could not be read
            ["seconds"] = Math.Round(sw.Elapsed.TotalSeconds, 1),
        };
        AtomicFile.WriteAllText(json, doc.ToString(Formatting.Indented));
        log?.Invoke($"map: region terrain {leaf}: {W} x {H} px at {tag} m ({cells.Count} landscape cells, {comps} components) -> {png} ({sw.Elapsed.TotalSeconds:F0} s)");
        return doc;
    }
}
