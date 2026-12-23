using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Assets.Exports.Component.Landscape;
using CUE4Parse.UE4.Assets.Exports.FastGeoStreaming;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse.UE4.Objects.Core.Math;
using CUE4Parse_Conversion.Textures;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>Open-world maps. A World Partition world resolves to its cells through the runtime
/// hash's RuntimeStreamingData, read generically from the tagged properties (Kuro's WorldPartitionRuntimePlannedHashSet is
/// unknown to CUE4Parse but serialises like UE's hash set: one entry per grid with Name, LoadingRange and the cell
/// references). WW_MapIndex_&lt;world&gt;.json lists the cells for a picker; a chunk (a box, optionally a far ring) is written as
/// WW_Map_&lt;world&gt;_&lt;chunk&gt;.json in the wuwa.map format, each selected cell .umap read like an interior level (MapManifest)
/// plus cells[], fastgeo[], landscape[] and an in_box flag on every placement. No console I/O.</summary>
public static class MapWorld
{
    public const string IndexFormat = "wuwa.map_index";

    // ------------------------------------------------------------------ the world's cells

    public sealed class Cell
    {
        public string Name, Kind, Grid, Package, Container, Readable;
        public double LoadingRange;
        public double[] Min, Max;                 // CellBounds (cm); FastGeo cells: the union of their components' world bounds
        string contentBounds;                     // as JSON text: a world has tens of thousands of cells, few of them are written
        public JToken ContentBounds { get => contentBounds == null ? null : JToken.Parse(contentBounds); set => contentBounds = value?.ToString(Formatting.None); }
        public int? HierarchicalLevel, Priority;
        public bool? Is2D;
        public string[] DataLayers = Array.Empty<string>();
        public string BoundsSource;
        public string World;                      // set for a cell of a level-instanced world (its package)
        public FTransform? Transform;             // that instance's transform (null = identity)
        public double Side => Min == null ? double.MaxValue : Math.Max(Max[0] - Min[0], Max[1] - Min[1]);
        public bool Intersects(double x0, double y0, double x1, double y1) =>
            Min != null && Min[0] < x1 && Max[0] > x0 && Min[1] < y1 && Max[1] > y0;
        /// <summary>The cell's bounds touch the circle (X / Y).</summary>
        public bool TouchesCircle(double cx, double cy, double r)
        {
            if (Min == null) return false;
            double dx = Math.Max(Math.Max(Min[0] - cx, 0), cx - Max[0]), dy = Math.Max(Math.Max(Min[1] - cy, 0), cy - Max[1]);
            return dx * dx + dy * dy < r * r;
        }
    }

    public sealed class World
    {
        public string Package;
        public readonly List<Cell> Cells = new();
        public readonly List<JObject> Grids = new();
        public readonly List<JObject> DataLayers = new();
        public readonly List<JObject> Landscapes = new();
        public string RuntimeHashClass;
        public JArray MapIds;
        /// <summary>World Partition level instances placed in this world (a world made of region worlds, e.g. AkiWorld_WP):
        /// world, cell, data_layers, location / rotation (quaternion) / scale.</summary>
        public readonly List<JObject> LevelInstances = new();
    }

    static double[] V(JToken t) => t is JObject o ? new[] { (double)o["X"], (double)o["Y"], (double)o["Z"] } : null;

    /// <summary>The world's grids, cells, data layers and landscapes. fastGeoBounds: which FastGeo cells get their bounds read
    /// from their containers (null = none, an empty filter = all).</summary>
    public static World Read(IFileProvider prov, string worldPkg, Func<string, bool> fastGeoBounds, Action<string> log = null, CancellationToken cancel = default)
    {
        var P = new MapManifest.Packages(prov);
        var w = new World { Package = worldPkg };
        // only what is used below: a large world's other exports (actors, components) take gigabytes as JSON
        var exports = P.LoadTypes(worldPkg, t => t.StartsWith("WorldPartitionRuntime") && !t.Contains("CellData") || t.EndsWith("StreamingCell") || t.StartsWith("DataLayerInstance") || t == "Landscape")
                      ?? throw new InvalidOperationException(worldPkg + " is not in the game files");
        var hash = exports.OfType<JObject>().FirstOrDefault(o => o["Properties"]?["RuntimeStreamingData"] is JArray)
                   // a World Partition world that streams nothing leaves the list out: a world without cells
                   ?? exports.OfType<JObject>().FirstOrDefault(o => (string)o["Type"] is { } ht && ht.StartsWith("WorldPartitionRuntime") && !ht.EndsWith("Cell") && o["Properties"]?["StreamingGrids"] == null)
                   ?? throw new InvalidOperationException(worldPkg + ": no runtime hash with RuntimeStreamingData (not a World Partition world?)");
        w.RuntimeHashClass = (string)hash["Type"];
        if (hash["Properties"]?["RuntimeStreamingData"] is not JArray) log?.Invoke($"map: {worldPkg} ({w.RuntimeHashClass}) streams no cells");
        foreach (var g in hash["Properties"]?["RuntimeStreamingData"] as JArray ?? new JArray())
        {
            string grid = (string)g["Name"];
            double range = (double?)g["LoadingRange"] ?? 0;
            int lv = 0, fg = 0;
            foreach (var r in (g["SpatiallyLoadedCells"] as JArray ?? new JArray()).Concat(g["NonSpatiallyLoadedCells"] as JArray ?? new JArray()))
            {
                var o = P.Resolve(r);
                if (o == null) continue;
                var p = o["Properties"] as JObject ?? new JObject();
                var cell = new Cell
                {
                    Name = (string)o["Name"], Grid = grid, LoadingRange = range,
                    DataLayers = (p["DataLayers"] as JArray)?.Select(x => (string)x).ToArray() ?? Array.Empty<string>(),
                };
                if ((string)o["Type"] == "FastGeoStreamingCell")
                {
                    cell.Kind = "fastgeo"; fg++;
                    cell.Container = MapManifest.StripIndex(MapManifest.PackageOf(p["FastGeoContainerPtr"]) ?? "");
                }
                else
                {
                    cell.Kind = "level"; lv++;
                    cell.Package = MapManifest.PackageOf(p["StreamingData"]?["PackageName"] is JValue pn ? new JObject { ["AssetPathName"] = (string)pn } : null);
                    var item1 = o["CustomGameData"]?["Item1"];
                    cell.Min = V(item1?["CellBounds"]?["Min"]); cell.Max = V(item1?["CellBounds"]?["Max"]);
                    cell.ContentBounds = item1?["ContentBounds"]?.DeepClone();
                    cell.HierarchicalLevel = (int?)item1?["HierarchicalLevel"]; cell.Priority = (int?)item1?["Priority"]; cell.Is2D = (bool?)item1?["bIs2D"];
                    cell.Readable = (string)o["CustomGameData"]?["Item3"];
                    cell.BoundsSource = "CellBounds";
                }
                w.Cells.Add(cell);
            }
            w.Grids.Add(new JObject { ["name"] = grid, ["loading_range"] = range, ["level_cells"] = lv, ["fastgeo_cells"] = fg });
        }
        // World Partition level instances (StaticLevelInstance with bIsWPLevelInstance) in the level-instance grid's cells
        foreach (var cell in w.Cells.Where(c => c.Kind == "level" && c.Grid == "Grid_LevelInstance" && c.Package != null))
        {
            var arr = P.Load(cell.Package);
            foreach (var o in arr?.OfType<JObject>().Where(o => ((string)o["Type"] ?? "").EndsWith("LevelInstance")) ?? Enumerable.Empty<JObject>())
            {
                var p = o["Properties"] as JObject;
                if (p?["bIsWPLevelInstance"]?.Value<bool>() != true) continue;
                string sub = (string)p["CookedWorldAsset"]?["AssetPathName"] ?? (string)p["WorldAsset"]?["AssetPathName"];
                if (sub == null) continue;
                sub = Normalize(sub.Contains('.') ? sub.Substring(0, sub.IndexOf('.')) : sub);
                var root = P.Resolve(p["RootComponent"])?["Properties"] as JObject;
                var loc = V(root?["RelativeLocation"]) ?? new double[3];
                var rot = root?["RelativeRotation"];
                var q = MapManifest.Quat((double?)rot?["Pitch"] ?? 0, (double?)rot?["Yaw"] ?? 0, (double?)rot?["Roll"] ?? 0);
                var sc = V(root?["RelativeScale3D"]) ?? new[] { 1.0, 1.0, 1.0 };
                w.LevelInstances.Add(new JObject
                {
                    ["world"] = sub, ["actor"] = (string)o["Name"], ["cell"] = cell.Name, ["data_layers"] = new JArray(cell.DataLayers),
                    ["location"] = new JArray(loc), ["rotation"] = new JArray(q.X, q.Y, q.Z, q.W), ["scale"] = new JArray(sc),
                    ["attach_parent"] = root?["AttachParent"] != null,
                });
            }
            P.Forget(cell.Package);
        }
        // data layers
        var carriers = w.Cells.SelectMany(c => c.DataLayers).GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());
        foreach (var o in exports.OfType<JObject>().Where(o => ((string)o["Type"] ?? "").StartsWith("DataLayerInstance")))
        {
            string name = (string)o["Name"];
            w.DataLayers.Add(new JObject
            {
                ["name"] = name, ["asset"] = MapManifest.PackageOf(o["Properties"]?["DataLayerAsset"]) is { } a ? MapManifest.StripIndex(a) : null,
                ["initial_runtime_state"] = (string)o["Properties"]?["InitialRuntimeState"] ?? "(not set: Unloaded)",
                ["cells"] = carriers.GetValueOrDefault(name),
            });
        }
        // landscapes: the actors in the persistent level, and the landscape grids' cells as their proxies' bounds
        foreach (var o in exports.OfType<JObject>().Where(o => (string)o["Type"] == "Landscape"))
            w.Landscapes.Add(new JObject { ["actor"] = (string)o["Name"], ["guid"] = o["Properties"]?["LandscapeGuid"]?.DeepClone(),
                                           ["component_size_quads"] = o["Properties"]?["ComponentSizeQuads"]?.DeepClone() });
        // FastGeo cells: bounds from their containers
        if (fastGeoBounds != null)
        {
            var todo = w.Cells.Where(c => c.Kind == "fastgeo" && fastGeoBounds(c.Grid)).ToList();
            log?.Invoke($"map: reading {todo.Count:N0} FastGeo containers for their bounds ...");
            int i = 0;
            foreach (var c in todo)
            {
                cancel.ThrowIfCancellationRequested();
                var cont = Container(prov, c.Container);
                if (cont == null) { c.BoundsSource = "container not readable"; continue; }
                double[] mn = null, mx = null;
                foreach (var b in ContainerBounds(cont))
                {
                    double[] org = { b.Origin.X, b.Origin.Y, b.Origin.Z }, ext = { b.BoxExtent.X, b.BoxExtent.Y, b.BoxExtent.Z };
                    mn ??= new[] { double.MaxValue, double.MaxValue, double.MaxValue }; mx ??= new[] { double.MinValue, double.MinValue, double.MinValue };
                    for (int k = 0; k < 3; k++) { mn[k] = Math.Min(mn[k], org[k] - ext[k]); mx[k] = Math.Max(mx[k], org[k] + ext[k]); }
                }
                c.Min = mn; c.Max = mx; c.BoundsSource = mn == null ? "empty container" : "union of the container components' WorldBounds";
                if (++i % 1000 == 0) log?.Invoke($"map: {i:N0} / {todo.Count:N0} FastGeo containers");
            }
        }
        return w;
    }

    /// <summary>A FastGeo container as read, without going through JSON (null when it cannot be read; the error is recorded).</summary>
    static UFastGeoContainer Container(IFileProvider prov, string pkg)
    {
        if (string.IsNullOrEmpty(pkg)) return null;
        try
        {
            if (!(prov.TryGetGameFile(pkg + ".uasset", out var gf) || prov.TryGetGameFile(pkg + ".umap", out gf) || prov.TryGetGameFile(pkg, out gf))) return null;
            return prov.LoadPackage(gf).GetExports().OfType<UFastGeoContainer>().FirstOrDefault();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) { MapManifest.Packages.ReadErrors.Enqueue($"{pkg}: {e.GetType().Name}: {e.Message.Split('\n')[0]}"); return null; }
    }

    static IEnumerable<CUE4Parse.UE4.Objects.Core.Math.FBoxSphereBounds> ContainerBounds(UFastGeoContainer c)
    {
        foreach (var cl in (c.ComponentClusters ?? Array.Empty<FFastGeoComponentCluster>()).Concat(c.HLODs ?? Array.Empty<FFastGeoHLOD>()))
            foreach (var p in cl.StaticMeshComponents.Cast<FFastGeoPrimitiveComponent>().Concat(cl.InstancedStaticMeshComponents)
                                .Concat(cl.SkinnedMeshComponents).Concat(cl.InstancedSkinnedMeshComponents).Concat(cl.ProceduralISMComponents))
                yield return p.WorldBounds;
    }

    internal static IEnumerable<(JObject comp, JObject cluster, bool hlod)> FastGeoComponents(JObject container)
    {
        foreach (var (list, hlod) in new[] { (container["ComponentClusters"] as JArray, false), (container["HLODs"] as JArray, true) })
            foreach (var cl in list?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
                foreach (var p in cl.Properties().Where(p => p.Name.EndsWith("Components") && p.Value is JArray))
                    foreach (var comp in ((JArray)p.Value).OfType<JObject>())
                        yield return (comp, cl, hlod);
    }

    static JObject CellJson(Cell c, string ring = null) => new()
    {
        ["name"] = c.Name, ["kind"] = c.Kind, ["grid"] = c.Grid, ["loading_range"] = c.LoadingRange,
        ["package"] = c.Package, ["container"] = c.Container, ["readable_name"] = c.Readable,
        ["bounds"] = c.Min == null ? null : new JObject { ["min"] = new JArray(c.Min), ["max"] = new JArray(c.Max) },
        ["bounds_source"] = c.BoundsSource, ["content_bounds"] = c.ContentBounds?.DeepClone(),
        ["hierarchical_level"] = c.HierarchicalLevel, ["priority"] = c.Priority, ["is_2d"] = c.Is2D,
        ["data_layers"] = new JArray(c.DataLayers), ["ring"] = ring,
    };

    static string Folder(string exportRoot, string pkg) => Path.GetDirectoryName(Path.Combine(exportRoot, pkg.Replace('/', Path.DirectorySeparatorChar)))!;
    static string Leaf(string pkg) => pkg.Substring(pkg.LastIndexOf('/') + 1);

    public static string IndexPath(string exportRoot, string world) => Path.Combine(Folder(exportRoot, world), "WW_MapIndex_" + Leaf(world) + ".json");

    /// <summary>WW_MapIndex_&lt;world&gt;.json: per grid its loading range and counts, per cell grid / bounds / package / data layers,
    /// the data layers, the landscapes and the map ids (WW_MapTiles_&lt;MapId&gt;.json) that show this world.</summary>
    public static string WriteIndex(IFileProvider prov, string exportRoot, string world, string gameVersion, JArray mapIds, Action<string> log = null, CancellationToken cancel = default)
    {
        world = Normalize(world);
        var sw = Stopwatch.StartNew();
        var w = Read(prov, world, _ => true, log, cancel);
        mapIds ??= MapIds(prov, exportRoot, w);
        var doc = new JObject
        {
            ["format"] = IndexFormat, ["version"] = 1, ["game_version"] = gameVersion, ["tool"] = "wuwa_extract",
            ["generated"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
            ["world"] = world, ["runtime_hash"] = w.RuntimeHashClass,
            ["units"] = "cm, UE world coordinates (X forward, Y right, Z up)",
            ["map_ids"] = mapIds ?? new JArray(),
            ["counts"] = new JObject
            {
                ["level_cells"] = w.Cells.Count(c => c.Kind == "level"), ["fastgeo_cells"] = w.Cells.Count(c => c.Kind == "fastgeo"),
                ["grids"] = w.Grids.Count, ["data_layers"] = w.DataLayers.Count, ["landscapes"] = w.Landscapes.Count,
            },
            ["grids"] = new JArray(w.Grids), ["data_layers"] = new JArray(w.DataLayers),
            ["level_instances"] = new JArray(w.LevelInstances),
            ["landscapes"] = new JObject
            {
                ["actors"] = new JArray(w.Landscapes),
                ["proxies"] = new JArray(w.Cells.Where(c => c.Grid is "Grid_Landscape" or "Grid_LegacyLandscape").Select(c => CellJson(c))),
            },
            ["cells"] = new JArray(w.Cells.Select(c => CellJson(c))),
        };
        string path = IndexPath(exportRoot, world);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", doc.ToString(Formatting.Indented), new UTF8Encoding(false));
        File.Move(path + ".tmp", path, true);
        log?.Invoke($"map index: {doc["counts"]["level_cells"]} level cells, {doc["counts"]["fastgeo_cells"]} FastGeo cells, {w.Grids.Count} grids, " +
                    $"{w.DataLayers.Count} data layers -> {path} ({new FileInfo(path).Length / 1024} KB, {sw.Elapsed.TotalSeconds:F0} s)");
        return path;
    }

    /// <summary>The maps whose exported tiles (WW_MapTiles_&lt;MapId&gt;.json in the export) cover at least half of the world's landscape
    /// cell centres. Block names repeat in every map, so this only tells maps apart when one map's tile set covers the world and
    /// another's does not; the alignment picture in the reply is the real check.</summary>
    /// <summary>The world's map ids from the game's map table (akimapsource: the map ids that load this world), each with its
    /// name and, when its tiles file is in the export root, how many of the world's landscape cell centres its tiles cover
    /// (information only: the location worlds share coordinates near the origin, so other maps' tiles cover them too).</summary>
    static JArray MapIds(IFileProvider prov, string exportRoot, World w)
    {
        var res = new JArray();
        List<int> ids;
        try { ids = MapLocations.MapIdsOf(prov, w.Package); }
        catch (Exception) { return res; }
        string dir = Path.Combine(exportRoot, MapTiles.Folder.Replace('/', Path.DirectorySeparatorChar));
        var centres = w.Cells.Where(c => c.Grid == "Grid_Landscape" && c.Min != null).Select(c => ((c.Min[0] + c.Max[0]) / 2, (c.Min[1] + c.Max[1]) / 2)).ToList();
        foreach (int id in ids)
        {
            var e = new JObject { ["map_id"] = id, ["name"] = null, ["source"] = "the game's map table (akimapsource row of this map id loads this world)" };
            string f = Path.Combine(dir, $"WW_MapTiles_{id}.json");
            if (File.Exists(f))
                try
                {
                    var o = JObject.Parse(File.ReadAllText(f, Encoding.UTF8));
                    e["name"] = o["map_name"];
                    var rects = (o["tiles"] as JArray ?? new JArray()).OfType<JObject>().Where(t => t["world_rect"] is JArray).Select(t => t["world_rect"].ToObject<double[]>()).ToList();
                    e["tiles"] = rects.Count;
                    if (centres.Count > 0 && rects.Count > 0)
                    {
                        e["landscape_cells_covered"] = centres.Count(c => rects.Any(r => c.Item1 >= r[0] && c.Item1 < r[2] && c.Item2 >= r[1] && c.Item2 < r[3]));
                        e["landscape_cells"] = centres.Count;
                    }
                }
                catch (Exception) { }
            res.Add(e);
        }
        return res;
    }

    /// <summary>A world from its index, or null when it is of another game version. Read cell by cell: a large world's index as one
    /// JSON tree takes about a gigabyte.</summary>
    internal static World FromIndex(string path, string gameVersion)
    {
        try
        {
            var o = new JObject();   // everything but the cells
            var w = new World();
            // the same few names stand in every cell: kept once
            var pool = new Dictionary<string, string>(StringComparer.Ordinal);
            string One(string v) => v == null ? null : pool.TryGetValue(v, out var known) ? known : pool[v] = v;
            var layerSets = new Dictionary<string, string[]>(StringComparer.Ordinal);
            string[] Layers(JToken t)
            {
                if (t is not JArray { Count: > 0 } a) return Array.Empty<string>();
                string key = string.Join("|", a.Select(x => (string)x));
                return layerSets.TryGetValue(key, out var known) ? known : layerSets[key] = a.Select(x => One((string)x)).ToArray();
            }
            using (var text = new StreamReader(path, Encoding.UTF8))
            using (var jr = new JsonTextReader(text))
            {
                if (!jr.Read() || jr.TokenType != JsonToken.StartObject) return null;
                while (jr.Read() && jr.TokenType == JsonToken.PropertyName)
                {
                    string name = (string)jr.Value;
                    jr.Read();
                    if (name != "cells" || jr.TokenType != JsonToken.StartArray) { if (name != "landscapes") o[name] = JToken.ReadFrom(jr); else jr.Skip(); continue; }
                    if ((string)o["format"] != IndexFormat || (string)o["game_version"] != gameVersion) return null;   // both stand before the cells
                    while (jr.Read() && jr.TokenType != JsonToken.EndArray)
                    {
                        var c = JObject.Load(jr);
                        w.Cells.Add(new Cell
                        {
                            Name = (string)c["name"], Kind = One((string)c["kind"]), Grid = One((string)c["grid"]), LoadingRange = (double?)c["loading_range"] ?? 0,
                            Package = (string)c["package"], Container = (string)c["container"], Readable = (string)c["readable_name"],
                            Min = (c["bounds"] as JObject)?["min"]?.ToObject<double[]>(), Max = (c["bounds"] as JObject)?["max"]?.ToObject<double[]>(),
                            BoundsSource = One((string)c["bounds_source"]), ContentBounds = c["content_bounds"] is { Type: not JTokenType.Null } cb ? cb : null,
                            HierarchicalLevel = (int?)c["hierarchical_level"], Priority = (int?)c["priority"], Is2D = (bool?)c["is_2d"],
                            DataLayers = Layers(c["data_layers"]),
                        });
                    }
                }
            }
            if ((string)o["format"] != IndexFormat || (string)o["game_version"] != gameVersion) return null;
            w.Package = (string)o["world"]; w.RuntimeHashClass = (string)o["runtime_hash"]; w.MapIds = o["map_ids"] as JArray;
            foreach (var g in o["grids"].OfType<JObject>()) w.Grids.Add(g);
            foreach (var d in o["data_layers"].OfType<JObject>()) w.DataLayers.Add(d);
            if (o["level_instances"] is JArray li) foreach (var x in li.OfType<JObject>()) w.LevelInstances.Add(x);
            // an index from before level instances were read, of a world that has them: read again
            if (o["level_instances"] == null && w.Cells.Any(c => c.Grid == "Grid_LevelInstance")) return null;
            return w;
        }
        catch (Exception) { return null; }
    }

    internal static string Normalize(string p)
    {
        p = Rules.Normalize(p, out _) ?? p.Trim('/');
        if (p.EndsWith(".umap", StringComparison.OrdinalIgnoreCase)) p = p.Substring(0, p.Length - 5);
        if (!p.Contains('/')) p = "Client/Content/Aki/Map/AkiWorld/" + p;
        return p;
    }

    // ------------------------------------------------------------------ a chunk

    public sealed record ChunkOptions(double[] Box, string[] Grids = null, double MaxCellSize = 100800, double FarRing = 0,
                                      string[] DataLayers = null, bool AllDataLayers = false, string Name = null, bool NoAssets = false,
                                      bool StartState = false,
                                      string Foliage = null, bool AllLods = false, int MaxTexture = 0, double LandscapeRing = 0, double RegionTerrain = 0,
                                      bool Marks = false, bool NoAnimated = false, bool NoPlaceholders = false, bool Entities = false,
                                      double Radius = 0,    // > 0: a circle of this radius around the box centre (the box is the square around it)
                                      string IndexRoot = null,    // where the world indexes are (the map data folder); null = the export root
                                      string PlaceName = null, bool FarCards = false);   // FarCards: also the imposter cards and the far landscape. PlaceName: the place name the map panel shows for this section (written to the header)

    static bool IsLandscapeGrid(string g) => g is "Grid_Landscape" or "Grid_LegacyLandscape";

    /// <summary>The near grids. StaticMeshHLOD and the two SuperFar grids hold real meshes (actors built into the HLODs, or
    /// loaded from very far) that no other grid holds, so inside the box they are near grids too. GlobalWater holds the flat ocean
    /// tiles (sea level) that fill the coast around a chunk.</summary>
    internal static readonly string[] DefaultGrids = { "StaticMesh", "StaticMeshHLOD", "CustomSuperFar", "Foliage", "Landscape", "Env", "Volume", "GlobalWater", "CustomHLOD" };

    /// <summary>A grid token -> does the grid match: StaticMesh = Grid_StaticMesh_N, StaticMeshHLOD = Grid_StaticMeshHLOD_N,
    /// CustomSuperFar = Grid_CustomSuperFar, Grid_CustomSSuperFar and Grid_CustomSSSuperFar, Foliage = Grid_Foliage, Landscape = Grid_Landscape,
    /// Env = Grid_Env_N; anything else is a grid name (with or without "Grid_").</summary>
    internal static bool GridMatches(string token, string grid) => token switch
    {
        "StaticMesh" => Regex.IsMatch(grid, @"^Grid_C?StaticMesh_\d+m?$"),   // newer worlds: Grid_StaticMesh_3m, Grid_CStaticMesh_100m
        "StaticMeshHLOD" => Regex.IsMatch(grid, @"^Grid_(StaticMeshHLOD_\d+|HStaticMesh_\d+m)$"),
        "CustomSuperFar" => Regex.IsMatch(grid, @"^Grid_CustomS{1,3}uperFar$"),
        "CustomHLOD" => Regex.IsMatch(grid, @"^Grid_CustomHLOD_\d+$"),   // real buildings, despite the name
        "Foliage" => grid is "Grid_Foliage" or "GridAuto_Foliage",
        "Landscape" => grid == "Grid_Landscape",
        "Env" => Regex.IsMatch(grid, @"^Grid_Env_\d+m?$"),
        "Volume" => grid == "Grid_Volume",   // post-process volumes (the open-world time-of-day link sits on one)
        _ => string.Equals(grid, token, StringComparison.OrdinalIgnoreCase) || string.Equals(grid, "Grid_" + token, StringComparison.OrdinalIgnoreCase),
    };

    internal static bool IsFarGrid(string g) => Regex.IsMatch(g, @"^Grid_(Imposter(_\d+)?|StaticMeshHLOD_\d+|HStaticMesh_\d+m|HLOD_\d+|HLOD\d+_\d+m|CHLOD_\d+|CustomHLOD_\d+|LandscapeHLOD|CustomS{1,3}uperFar)$");

    /// <summary>Far grids the importer never places: imposter cards and the far landscape (the terrain ring stands for it).</summary>
    internal static bool IsFarCard(string g) => g.StartsWith("Grid_Imposter", StringComparison.Ordinal) || g == "Grid_LandscapeHLOD";

    /// <summary>How far around the section a larger cell's things are kept, in cm.</summary>
    const double LargeCellMargin = 20000;

    static Cell Centre(Cell a)
    {
        double x = (a.Min[0] + a.Max[0]) / 2, y = (a.Min[1] + a.Max[1]) / 2;
        return new Cell { Min = new[] { x, y, a.Min[2] }, Max = new[] { x, y, a.Max[2] } };
    }

    static double Gap(Cell a, Cell b)
    {
        double dx = Math.Max(Math.Max(b.Min[0] - a.Max[0], a.Min[0] - b.Max[0]), 0), dy = Math.Max(Math.Max(b.Min[1] - a.Max[1], a.Min[1] - b.Max[1]), 0);
        return Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>The near grid a far grid stands in for (from the names; the game's HLOD build links are not in the data).</summary>
    static string StandsFor(string g)
    {
        var m = Regex.Match(g, @"^Grid_(StaticMeshHLOD_\d+|HStaticMesh_\d+m)$");
        if (m.Success) return "none: real meshes built into the HLODs (inside the box they are near cells)";
        if (g == "Grid_LandscapeHLOD") return "Grid_Landscape";
        if (g.StartsWith("Grid_Imposter")) return "Grid_StaticMesh_* / Grid_Foliage (imposter cards of distant objects; inferred from the name)";
        if (Regex.IsMatch(g, @"^Grid_HLOD\d*_")) return "Grid_StaticMesh_* (merged HLOD meshes; inferred from the name)";
        if (g.StartsWith("Grid_CHLOD_")) return "Grid_CustomHLOD_* (merged HLOD meshes; inferred from the name)";
        if (g.StartsWith("Grid_CustomHLOD_")) return "none: real meshes (inside the box they are near cells)";
        if (g.Contains("SuperFar")) return "none: real meshes loaded from very far (inside the box they are near cells)";
        return null;
    }

    /// <summary>Progress of a chunk run (phase, done, total), e.g. for a panel that runs the CLI with --progress.</summary>
    public static Action<string, int, int> Progress;

    /// <summary>The region terrain (MapExtras.RegionTerrain) of every world of a map that has landscape cells: the world
    /// itself and its level-instanced worlds (map 8: one per region). No chunk, no manifest; a sidecar already written for
    /// this game version with its failed cells listed is kept.</summary>
    public static JArray RegionTerrainAll(IFileProvider prov, string exportRoot, string worldArg, double mPerPx, string indexRoot, string gameVersion,
                                          Action<string> log = null, CancellationToken cancel = default)
    {
        string world = Normalize(worldArg);
        string root = indexRoot != null && File.Exists(IndexPath(indexRoot, world)) ? indexRoot : exportRoot;
        var w = File.Exists(IndexPath(root, world)) ? FromIndex(IndexPath(root, world), gameVersion) : null;
        if (w != null) log?.Invoke("map: cells from " + IndexPath(root, world));
        else
        {
            log?.Invoke("map: no current index of this world in " + root + ": reading the world from the game files, which takes several minutes");
            w = Read(prov, world, IsLandscapeGrid, log, cancel);
        }
        AddLevelInstances(prov, root, w, IsLandscapeGrid, gameVersion, log, cancel);
        var rt = new JArray();
        foreach (var g in w.Cells.Where(x => IsLandscapeGrid(x.Grid)).GroupBy(x => x.World ?? world))
        {
            cancel.ThrowIfCancellationRequested();
            if (MapExtras.RegionTerrain(prov, exportRoot, g, g.Key, mPerPx, gameVersion, log, cancel) is { } doc) rt.Add(doc);
        }
        return rt;
    }

    public static MapManifest.Result RunChunk(IFileProvider prov, string exportRoot, string worldArg, ChunkOptions opt, string gameVersion,
                                              Action<string> log = null, CancellationToken cancel = default, MemoryGuard guard = null)
    {
        var sw = Stopwatch.StartNew();
        MapManifest.Packages.ClearReadErrors();
        string world = Normalize(worldArg);
        var box = opt.Box;
        var grids = opt.Grids is { Length: > 0 } ? opt.Grids : DefaultGrids;
        bool Near(string g) => grids.Any(t => GridMatches(t, g));
        bool Far(string g) => opt.FarRing > 0 && IsFarGrid(g) && (opt.FarCards || !IsFarCard(g));

        // the world's cells: from the index when it is there for this game version, else read now
        long tm = MapTiming.Now();
        // the indexes: in the map data folder (IndexRoot), else in the export root; without one the world is read from the paks
        string indexRoot = opt.IndexRoot != null && File.Exists(IndexPath(opt.IndexRoot, world)) ? opt.IndexRoot : exportRoot;
        var w = File.Exists(IndexPath(indexRoot, world)) ? FromIndex(IndexPath(indexRoot, world), gameVersion) : null;
        if (w != null) log?.Invoke("map: cells from " + IndexPath(indexRoot, world));
        else
        {
            log?.Invoke("map: no current index of this world in " + indexRoot + " (the map data folder): reading the world from the game files, which takes several minutes");
            w = Read(prov, world, g => Near(g) || Far(g), log, cancel);
        }
        var instanced = AddLevelInstances(prov, indexRoot, w, g => Near(g) || Far(g), gameVersion, log, cancel);
        // the parsed index trees are garbage now (several hundred MB per world): give the memory back before the cells are read
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        MapTiming.Add("world index and level instances", tm);
        MapTiming.Mem("after the world index", log);

        // data layers: by default every layer (one manifest holds every state; each entry carries its cell's layers);
        // --start-state keeps only the cells without a layer or whose layers all start Activated; --data-layers picks
        var activated = new HashSet<string>(w.DataLayers.Where(d => ((string)d["initial_runtime_state"] ?? "").EndsWith("Activated")).Select(d => (string)d["name"]));
        var chosen = opt.DataLayers is { Length: > 0 } ? new HashSet<string>(opt.DataLayers.Select(x => x.StartsWith("DLIWA_") ? x : "DLIWA_" + x)) : null;
        bool allLayers = opt.AllDataLayers || (!opt.StartState && chosen == null);
        bool LayersOk(Cell c) => allLayers || c.DataLayers.Length == 0 || c.DataLayers.All(l => chosen != null ? chosen.Contains(l) : activated.Contains(l));
        var rules = DataLayerRules.Read(prov, log);

        double cx = (box[0] + box[2]) / 2, cy = (box[1] + box[3]) / 2, R = opt.FarRing;
        var near = new List<Cell>(); var far = new List<Cell>();
        var left = new SortedDictionary<string, int>(StringComparer.Ordinal);
        void Left(string why) => left[why] = left.GetValueOrDefault(why) + 1;
        var terrain = new List<Cell>();
        double LR = opt.LandscapeRing;
        foreach (var cell in w.Cells)
        {
            bool inBox = cell.Intersects(box[0], box[1], box[2], box[3]) && (opt.Radius <= 0 || cell.TouchesCircle(cx, cy, opt.Radius));
            if (LR > 0 && IsLandscapeGrid(cell.Grid) && !(inBox && Near(cell.Grid)) && cell.Intersects(cx - LR, cy - LR, cx + LR, cy + LR) && LayersOk(cell))
            {   // the terrain ring: landscape cells outside the selection, heights only
                terrain.Add(cell);
                continue;
            }
            if (Near(cell.Grid) && inBox)
            {   // StaticMeshHLOD and the SuperFar grids are near grids inside the box and far-ring grids outside it
                if (cell.Min == null) { Left($"{cell.Kind} cell without bounds ({cell.Grid})"); continue; }
                if (!LayersOk(cell)) { Left("data layer not included: " + string.Join("+", cell.DataLayers)); continue; }
                near.Add(cell);
            }
            else if (Far(cell.Grid))
            {
                // far cells only outside the box, inside the ring; inside the box only the stand-ins are left (Imposter, HLOD, LandscapeHLOD)
                if (inBox) { Left("far stand-in inside the box: " + cell.Grid); continue; }
                if (!cell.Intersects(cx - R, cy - R, cx + R, cy + R)) continue;
                if (!LayersOk(cell)) { Left("far ring, data layer not included: " + string.Join("+", cell.DataLayers)); continue; }
                far.Add(cell);
            }
            else if (inBox && !Near(cell.Grid)) Left("grid not selected: " + cell.Grid);
        }
        // larger cells: only what is in or near the section is kept. Of the grids seen from far away, also what the far ring shows
        var clips = new Dictionary<Cell, double>(ReferenceEqualityComparer.Instance);
        foreach (var cell in near.Where(x => x.Side > opt.MaxCellSize && !IsLandscapeGrid(x.Grid)))
            clips[cell] = Far(cell.Grid) ? Math.Max(LargeCellMargin, cell.LoadingRange is > 0 and var lr ? Math.Min(R, (double)lr) : R) : LargeCellMargin;
        double[] NearRect() => new[] { box[0] - LargeCellMargin, box[1] - LargeCellMargin, box[2] + LargeCellMargin, box[3] + LargeCellMargin };
        var nearAreas = near.Select(x =>
        {
            if (!clips.ContainsKey(x)) return x;
            var q = NearRect();
            return new Cell { Min = new[] { Math.Max(x.Min[0], q[0]), Math.Max(x.Min[1], q[1]), x.Min[2] }, Max = new[] { Math.Min(x.Max[0], q[2]), Math.Min(x.Max[1], q[3]), x.Max[2] } };
        }).ToList();
        if (nearAreas.Count > 0 && far.Count > 0)
        {   // the game shows a far cell within its grid's loading range only
            double Nearest(Cell x) => nearAreas.Min(a => Gap(a, x));
            far = far.Where(x =>
            {
                double d = Nearest(x);
                if (x.LoadingRange is > 0 and var lr && d > (double)lr) { Left("far cell beyond its loading range: " + x.Grid); return false; }
                if (x.Grid.StartsWith("Grid_CHLOD_") && nearAreas.Min(a => Gap(a, Centre(x))) <= 100000) { Left("merged far mesh, its real buildings are included: " + x.Grid); return false; }
                return true;
            }).ToList();
        }
        if (clips.Count > 0) log?.Invoke($"map: {clips.Count:N0} large cells, kept only around the section");
        log?.Invoke($"map: {near.Count:N0} cells in the box ({near.Count(c => c.Kind == "fastgeo")} FastGeo), {far.Count:N0} in the far ring" +
                    (LR > 0 ? $", {terrain.Count:N0} landscape cells in the terrain ring" : ""));

        var c = new MapManifest.Ctx { P = new MapManifest.Packages(prov), Prov = prov, Spill = new List<string>(),
                                      AllLods = opt.AllLods, MaxTexture = opt.MaxTexture, RuntimeMeshes = opt.NoPlaceholders ? null : new JArray() };
        if (opt.Foliage is { } fo && fo != "all")
        {   // all | thin:<N> | near:<radius cm> | none
            var parts = fo.Split(':');
            c.FoliageMode = parts[0];
            if (c.FoliageMode == "thin") c.FoliageN = Math.Max(1, int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture));
            else if (c.FoliageMode == "near") { c.FoliageRadius = double.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture); c.FoliageCentre = new[] { cx, cy }; }
            else if (c.FoliageMode != "none") throw new ArgumentException("--foliage: all | thin:<N> | near:<radius> | none");
        }
        var r = new MapManifest.Result();
        var cells = new JArray();
        bool In(double x, double y) => opt.Radius > 0 ? (x - cx) * (x - cx) + (y - cy) * (y - cy) <= opt.Radius * opt.Radius
                                                       : x >= box[0] && x <= box[2] && y >= box[1] && y <= box[3];
        var cellOf = new Dictionary<JObject, string>(ReferenceEqualityComparer.Instance);
        var landscapeObjs = new List<(JObject entry, string pkg, string comp)>();
        int cellsUnreadable = 0, embeddedContainers = 0, fgContainers = 0;
        // edges: a selected landscape cell side without a selected landscape cell beyond it ([n, e, s, w]; north = -Y, map up)
        var selLand = near.Where(x => IsLandscapeGrid(x.Grid) && x.Min != null).ToList();
        bool[] Edges(Cell a)
        {
            bool Has(Func<Cell, bool> f) => selLand.Any(b => b != a && f(b));
            bool OverX(Cell b) => b.Min[0] < a.Max[0] - 1 && b.Max[0] > a.Min[0] + 1;
            bool OverY(Cell b) => b.Min[1] < a.Max[1] - 1 && b.Max[1] > a.Min[1] + 1;
            return new[]
            {
                !Has(b => OverX(b) && Math.Abs(b.Max[1] - a.Min[1]) < 1), !Has(b => OverY(b) && Math.Abs(b.Min[0] - a.Max[0]) < 1),
                !Has(b => OverX(b) && Math.Abs(b.Min[1] - a.Max[1]) < 1), !Has(b => OverY(b) && Math.Abs(b.Max[0] - a.Min[0]) < 1),
            };
        }
        int cellsTotal = near.Count + far.Count + terrain.Count, cellsDone = 0;
        var order = near.Select(x => (cell: x, ring: "near")).Concat(far.Select(x => (cell: x, ring: "far"))).Concat(terrain.Select(x => (cell: x, ring: "terrain"))).ToList();
        using var imports = new ImportCache();
        // the cell packages are read a few ahead on other threads; the walk takes them in order (the output stays the same)
        foreach (var ((cell, ring), read) in ReadAhead(prov, order, x => x.cell.Kind == "level" ? x.cell.Package : x.cell.Container, cancel))
        {
            cancel.ThrowIfCancellationRequested();
            c.P.Put(cell.Kind == "level" ? cell.Package : cell.Container, read);
            if (MapTiming.On && cellsDone % 200 == 0)
            {
                GC.Collect(2, GCCollectionMode.Forced, true, true);
                MapTiming.Mem($"cell {cellsDone} ({ring}, {cell.Grid}); entries: actors {c.Actors.Count}, components {c.Components.Count}, instances {c.Instances.Count}, "
                              + $"fastgeo {c.FastGeo.Count}, effects {c.Effects.Count}, spilled {c.Spill.Sum(x => (long)x.Length) * 2 / 1000000} MB", log);
            }
            Progress?.Invoke("cells", cellsDone, cellsTotal);
            cellsDone++;
            var cj = CellJson(cell, ring);
            if (ring == "far") cj["stands_for"] = StandsFor(cell.Grid);
            if (ring == "near" && selLand.Contains(cell))
            {
                var ed = Edges(cell);
                cj["edge"] = ed.Any(x => x);
                cj["edge_sides"] = new JArray(ed);
            }
            bool clipped = ring == "near" && clips.ContainsKey(cell);
            double reach = clipped ? clips[cell] : 0;
            // the distance to the section's edge; 0 inside
            double Away(double x, double y) => opt.Radius > 0 ? Math.Max(0, Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy)) - opt.Radius)
                : Math.Sqrt(Math.Pow(Math.Max(Math.Max(box[0] - x, x - box[2]), 0), 2) + Math.Pow(Math.Max(Math.Max(box[1] - y, y - box[3]), 0), 2));
            c.KeepAt = clipped ? (x, y, size) => Away(x, y) - size <= reach : null;
            if (clipped)
            {   // the area that was read, so an importer does not take the whole cell for covered
                var q = NearRect();
                cj["full_bounds"] = cj["bounds"]?.DeepClone();
                cj["bounds"] = new JObject { ["min"] = new JArray(Math.Max(cell.Min[0], q[0]), Math.Max(cell.Min[1], q[1]), cell.Min[2]),
                                             ["max"] = new JArray(Math.Min(cell.Max[0], q[2]), Math.Min(cell.Max[1], q[3]), cell.Max[2]) };
                cj["kept_within_cm"] = reach;
            }
            cells.Add(cj);
            if (ring == "terrain")
            {   // landscape only: the cell read into a scratch context, its landscape components kept (heights, rect)
                var tc = new MapManifest.Ctx { P = c.P, Prov = prov };
                try
                {
                    long tl = MapTiming.Now();
                    var tex = c.P.Load(cell.Package);
                    MapTiming.Add("cell load terrain", tl);
                    var two = tex?.OfType<JObject>().FirstOrDefault(o => (string)o["Type"] == "World");
                    var tlevel = c.P.Resolve(two?["PersistentLevel"]);
                    if (tlevel == null) { cj["error"] = "no level"; cellsUnreadable++; continue; }
                    MapManifest.Level(tc, cell.Package, tlevel, cell.Transform ?? FTransform.Identity);
                    var found = tc.Landscape.OfType<JObject>().ToList();
                    tc.Landscape.Clear();   // detached first: adding a token that has a parent would add a copy
                    foreach (var e in found)
                    {
                        e["cell"] = cell.Name; e["ring"] = "terrain"; e["data_layers"] = new JArray(cell.DataLayers);
                        c.Landscape.Add(e);
                        landscapeObjs.Add((e, cell.Package, ((string)e["id"]).Split('.').Last()));
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception e) { cj["error"] = e.GetType().Name + ": " + e.Message; }
                finally { c.P.Forget(cell.Package); }
                continue;
            }
            var before = Snapshot(c);
            try
            {
                if (cell.Kind == "level")
                {
                    long tl = MapTiming.Now();
                    var exports = c.P.Load(cell.Package);
                    MapTiming.Add($"cell load {ring} {cell.Grid}", tl);
                    var wo = exports?.OfType<JObject>().FirstOrDefault(o => (string)o["Type"] == "World");
                    var level = c.P.Resolve(wo?["PersistentLevel"]);
                    if (level == null) { cj["error"] = exports == null ? "not in the game files (or in a locked archive)" : "no level"; cellsUnreadable++; continue; }
                    tl = MapTiming.Now();
                    MapManifest.Level(c, cell.Package, level, cell.Transform ?? FTransform.Identity);
                    MapTiming.Add($"cell walk {ring} {cell.Grid}", tl);
                    foreach (var ud in level["Properties"]?["AssetUserData"] as JArray ?? new JArray())
                        if (c.P.Resolve(ud) is { } cont && (string)cont["Type"] is "FastGeoContainer" or "SPFastGeoContainer")
                        { AddFastGeo(c, cont, cell.Package, cell.Name); embeddedContainers++; }
                    // landscape components of this cell: remembered for their textures and meshes
                    for (int i = before.landscape; i < c.Landscape.Count; i++)
                        landscapeObjs.Add(((JObject)c.Landscape[i], cell.Package, ((string)c.Landscape[i]["id"]).Split('.').Last()));
                }
                else
                {
                    long tl = MapTiming.Now();
                    var arr = c.P.Load(cell.Container);
                    MapTiming.Add($"fastgeo load {ring}", tl);
                    var cont = arr?.OfType<JObject>().FirstOrDefault(o => (string)o["Type"] is "FastGeoContainer" or "SPFastGeoContainer");
                    if (cont == null) { cj["error"] = "container not readable"; cellsUnreadable++; continue; }
                    if (cell.Transform != null) r.Limits.Add($"{cell.Name}: FastGeo cell of a moved level instance ({cell.World}) written without the instance transform");
                    AddFastGeo(c, cont, cell.Container, cell.Name); fgContainers++;
                    c.P.Forget(cell.Container);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { cj["error"] = e.GetType().Name + ": " + e.Message; r.Errors.Add($"{cell.Name}: {e.GetType().Name}: {e.Message}"); }
            finally
            {
                long tf = MapTiming.Now();
                Tag(c, before, cell.Name, ring, cell.DataLayers);
                c.KeepAt = null;
                if (reach > LargeCellMargin)
                {   // what stands away from the section belongs to the far ring
                    void Mark(JArray a, int from)
                    {
                        for (int i = from; i < a.Count; i++)
                        {
                            var at = a[i]["world"]?["location"];
                            bool close = a[i]["transforms"] is JArray list
                                ? list.Any(t => Away((double)t["location"][0], (double)t["location"][1]) <= LargeCellMargin)
                                : at == null || Away((double)at[0], (double)at[1]) <= LargeCellMargin;
                            if (!close) a[i]["ring"] = "far";
                        }
                    }
                    Mark(c.Actors, before.actors); Mark(c.Components, before.comps); Mark(c.Instances, before.inst); Mark(c.FastGeo, before.fg);
                    Mark(c.Lights, before.lights); Mark(c.Decals, before.decals); Mark(c.Effects, before.effects);
                }
                // the lighter path: this cell's instance lists become compact JSON text now (with their in-box flags)
                for (int i = before.inst; i < c.Instances.Count; i++)
                    if (c.Instances[i]["transforms"] is JArray tl)
                    {
                        var e = (JObject)c.Instances[i];
                        e["instance_count"] = tl.Count;
                        e["instances_in_box"] = c.SpillOut(new JArray(tl.OfType<JObject>().Select(t => In((double)t["location"][0], (double)t["location"][1]))));
                        e["transforms"] = c.SpillOut(tl);
                    }
                if (cell.Package != null) c.P.Forget(cell.Package);
                c.World.Clear(); c.Ids.Clear(); c.SocketResolved.Clear();
                MapTiming.Add("cell tag and spill", tf);
            }
        }
        if (c.CutAway > 0) log?.Invoke($"map: {c.CutAway:N0} things of large cells left out, too far from the section");
        MapTiming.Mem("after the cells", log);
        // the cells' package JSON is garbage now: compacted and given back before the persistent levels are read
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        MapTiming.Mem("after the cells, collected", log);
        long tp = MapTiming.Now();

        // the persistent levels: the world's own (sky, sun / moon, fog, global post-process, the sea) and those of its
        // level-instanced worlds; always loaded with the world (an instanced world's behind the instance's data layers)
        var persistent = new List<(string world, string[] layers)> { (world, Array.Empty<string>()) };
        foreach (var li in w.LevelInstances) persistent.Add(((string)li["world"], li["data_layers"]?.ToObject<string[]>() ?? Array.Empty<string>()));
        var globalGi = new List<JObject>();
        var heightMaps = new JArray();
        var colourMaps = new JArray();
        foreach (var ((pw, layers), read) in ReadAhead(prov, persistent, x => x.world, cancel, 2))   // persistent levels are large: two at a time
        {
            cancel.ThrowIfCancellationRequested();
            c.P.Put(pw, read);
            string name = "persistent:" + Leaf(pw);
            var cj = new JObject { ["name"] = name, ["kind"] = "persistent_level", ["package"] = pw, ["data_layers"] = new JArray(layers), ["ring"] = "persistent" };
            cells.Add(cj);
            var before = Snapshot(c);
            try
            {
                var exports = c.P.Load(pw);
                var wo = exports?.OfType<JObject>().FirstOrDefault(o => (string)o["Type"] == "World");
                var level = c.P.Resolve(wo?["PersistentLevel"]);
                if (level == null) { cj["error"] = "no persistent level"; continue; }
                MapManifest.Level(c, pw, level, FTransform.Identity);
                foreach (var o in exports.OfType<JObject>().Where(o => (string)o["Type"] == "BP_GlobalGI_C")) globalGi.Add(o);
                // the shelter height map: BP_GlobalGI's height-map component names the settings asset this level uses
                foreach (var o in exports.OfType<JObject>().Where(o => (string)o["Type"] == "KuroGlobalHeightMapComponent"))
                    heightMaps.Add(HeightMapEntry(c, pw, o));
                // the landscape colour map: the colour map component names the tile list this level uses
                foreach (var o in exports.OfType<JObject>().Where(o => (string)o["Type"] == "KuroGlobalColorMapComponent"))
                    colourMaps.Add(ColorMapEntry(c, pw, o, box));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { cj["error"] = e.GetType().Name + ": " + e.Message; r.Errors.Add($"{name}: {e.GetType().Name}: {e.Message}"); }
            finally
            {
                Tag(c, before, name, "persistent", layers);
                c.P.Forget(pw);
                c.World.Clear(); c.Ids.Clear(); c.SocketResolved.Clear();
            }
        }
        MapTiming.Add("persistent levels", tp);
        if (MapTiming.On) log?.Invoke($"referenced packages: asked {imports.Asked:N0} times, opened {imports.Opened:N0}");
        imports.Dispose();
        tp = MapTiming.Now();
        c.Environment["time_of_day"] = TimeOfDay(prov, c, globalGi);
        c.Environment["height_map"] = heightMaps;
        c.Environment["colour_map"] = colourMaps;
        c.Environment["sea"] = Sea(prov, c);
        c.Engine = MapEngine.Build(prov);
        MapTiming.Add("time of day and sea", tp);
        tp = MapTiming.Now();

        // in_box on every placement
        void Flag(JArray list, string key = "world")
        {
            foreach (var e in list.OfType<JObject>())
            {
                if (e[key]?["location"] is JArray l) e["in_box"] = In((double)l[0], (double)l[1]);
                if (e["transforms"] is JArray tr)
                    e["instances_in_box"] = new JArray(tr.OfType<JObject>().Select(t => In((double)t["location"][0], (double)t["location"][1])));
            }
        }
        foreach (var list in new[] { c.Actors, c.Components, c.Instances, c.FastGeo, c.Lights, c.Decals, c.Effects, c.Landscape,
                                     (JArray)c.Environment["components"], (JArray)c.Environment["reflection_captures"], (JArray)c.Environment["post_process_volumes"] })
            Flag(list);

        MapTiming.Add("in_box flags", tp);
        tp = MapTiming.Now();
        string chunk = opt.Name ?? $"X{box[0]:F0}..{box[2]:F0}_Y{box[1]:F0}..{box[3]:F0}";
        foreach (var ch in Path.GetInvalidFileNameChars()) chunk = chunk.Replace(ch, '_');
        string path = Path.Combine(Folder(exportRoot, world), $"WW_Map_{Leaf(world)}_{chunk}.json");
        var skippedCells = new JObject();
        foreach (var (why, n) in left) skippedCells[why] = n;
        var header = new JObject
        {
            ["world"] = world, ["runtime_hash"] = w.RuntimeHashClass, ["map_ids"] = w.MapIds?.DeepClone() ?? new JArray(),
            ["level_instances"] = instanced,
            ["box"] = new JArray(box),
            // the name the map panel showed, and the section size in metres: the importer shows the same name
            ["place_name"] = string.IsNullOrWhiteSpace(opt.PlaceName) ? null : opt.PlaceName.Trim(),
            ["place_size_m"] = new JArray(Math.Round((box[2] - box[0]) / 100), Math.Round((box[3] - box[1]) / 100)),
            ["circle"] = opt.Radius > 0 ? new JObject { ["center"] = new JArray(cx, cy), ["radius"] = opt.Radius } : null, ["far_ring"] = opt.FarRing > 0 ? opt.FarRing : null,
            ["grids"] = new JArray(grids), ["max_cell_size"] = opt.MaxCellSize,
            ["data_layers"] = LayerBlock(c, w, near.Concat(far), activated, rules, allLayers ? "all" : chosen != null ? "chosen (+ cells without a layer)" :
                    "the game's start state (cells without a layer, or whose layers all start Activated)",
                    allLayers ? w.DataLayers.Select(d => (string)d["name"]) : chosen != null ? chosen.OrderBy(x => x) : activated.OrderBy(x => x)),
            ["states"] = States(w, activated, rules),
            ["note_bounds"] = "cells are selected by their bounds intersecting the box in X / Y, so placements reach beyond it; in_box marks those inside (X / Y)",
        };
        if (opt.Foliage != null) header["foliage_mode"] = opt.Foliage;
        if (opt.AllLods) header["lods"] = "all";
        if (opt.MaxTexture > 0) header["max_texture"] = opt.MaxTexture;
        if (LR > 0) header["landscape_ring"] = LR;
        if (opt.NoAnimated) { c.Animated.Clear(); c.Animations.Clear(); header["animated"] = "left out (--no-animated)"; }
        var blocks = new JObject
        {
            ["cells"] = cells, ["landscape"] = c.Landscape,
            ["cells_left_out"] = skippedCells,
        };
        var mapIds = MapExtras.MapIdsFor(prov, world);
        if (opt.Marks) blocks["marks"] = MapExtras.Marks(prov, mapIds, box);
        if (!opt.NoPlaceholders)
        {   // things not drawn as meshes; those listed elsewhere are referenced by their id
            var ph = new JArray();
            foreach (var e in c.Effects.OfType<JObject>()) ph.Add(new JObject { ["kind"] = "effect", ["ref"] = (string)e["actor"], ["listed_in"] = "effects" });
            foreach (var a in c.Animated.OfType<JObject>().Where(a => (string)a["kind"] == "swing"))
                ph.Add(new JObject { ["kind"] = "swing", ["ref"] = (string)a["actor"], ["listed_in"] = "animated" });
            foreach (var m in c.RuntimeMeshes ?? new JArray()) ph.Add(m);
            if (opt.Entities) foreach (var e in MapExtras.EntityPlaceholders(prov, mapIds, box)) ph.Add(e);
            blocks["placeholders"] = ph;
        }
        if (opt.RegionTerrain > 0)
        {   // one coarse heightmap per world that has landscape cells in the box (map 8: per level instance)
            var rt = new JArray();
            foreach (var g in w.Cells.Where(x => IsLandscapeGrid(x.Grid)).GroupBy(x => x.World ?? world))
                if (near.Any(x => IsLandscapeGrid(x.Grid) && (x.World ?? world) == g.Key))
                    if (MapExtras.RegionTerrain(prov, exportRoot, g, g.Key, opt.RegionTerrain, gameVersion, log, cancel) is { } doc) rt.Add(doc);
            header["region_terrain"] = rt;
        }
        MapTiming.Add("header, marks, placeholders, region terrain", tp);
        // landscape files (heights decoded to 16 bit, weightmaps, a mesh per component) with the other assets
        Action<ChainExtractor> extra = opt.NoAssets ? null : ex => { long tx = MapTiming.Now(); LandscapeAssets(prov, exportRoot, ex, landscapeObjs, r, log); MapTiming.Add("assets: landscape", tx); };
        c.Environment["character_lighting"] = MapCharacterLighting.Build(c);
        c.Environment.Remove("global_gi");
        var result = MapManifest.Finish(c, prov, exportRoot, world, path, opt.NoAssets, r, sw, gameVersion, log, cancel, header, blocks, counts =>
        {
            counts["cells"] = cells.Count; counts["cells_near"] = near.Count; counts["cells_far"] = far.Count;
            counts["cells_unreadable"] = cellsUnreadable;
            counts["fastgeo_components"] = c.FastGeo.Count; counts["fastgeo_containers_in_levels"] = embeddedContainers; counts["fastgeo_cells"] = fgContainers;
            counts["landscape_components"] = c.Landscape.Count;
            counts["static_mesh_actors"] = c.Actors.Count(a => (string)a["class"] == "StaticMeshActor");
            counts["decal_actors"] = c.Actors.Count(a => (string)a["class"] == "DecalActor");
            counts["unique_meshes_fastgeo_only"] = c.Meshes.Count - c.Components.Concat(c.Instances).Select(x => (int?)x["mesh"]).Where(x => x != null).Distinct().Count();
            counts["in_box_components"] = c.Components.Count(x => (bool?)x["in_box"] == true);
            if (c.FoliageMode != null) { counts["foliage_instances_before"] = c.FoliageTotal; counts["foliage_instances_kept"] = c.FoliageKept; counts["foliage_lists_left_out"] = c.FoliageListsDropped; }
            if (LR > 0) { counts["cells_terrain"] = terrain.Count; counts["landscape_components_terrain"] = c.Landscape.Count(x => (string)x["ring"] == "terrain"); }
            if (blocks["placeholders"] is JArray phs) foreach (var g in phs.GroupBy(x => (string)x["kind"])) counts["placeholders_" + g.Key] = g.Count();
            if (blocks["marks"] is JArray mks) counts["marks"] = mks.Count;
            counts["layer_only_entries"] = AllEntries(c).Count(e => (e["data_layers"] as JArray)?.Count > 0);
            counts["entries"] = AllEntries(c).Count();
            if (guard != null) { guard.Sample(); counts["peak_memory_gb"] = Math.Round(guard.PeakGb, 1); }
        }, extra);
        MapTiming.Add("total", tm);
        MapTiming.Dump(log);
        return result;
    }

    const long ReadAheadBytes = 24L << 20;

    /// <summary>Each item with its package read as JSON (MapManifest.Packages.Read), in order, the next few read ahead on other
    /// threads: at most ChainExtractor.BatchThreads + 2 at a time and, but for a single larger one, ReadAheadBytes of packages
    /// together (as JSON a package takes many times its size), which bounds the memory.</summary>
    static IEnumerable<(T item, JArray read)> ReadAhead<T>(IFileProvider prov, IReadOnlyList<T> items, Func<T, string> pkgOf, CancellationToken cancel, int ahead = 0)
    {
        if (ahead <= 0) ahead = ChainExtractor.BatchThreads + 2;
        var tasks = new Task<JArray>[items.Count];
        var size = new long[items.Count];
        int next = 0; long reading = 0;
        void Start(int i)
        {
            string p = pkgOf(items[i]);
            tasks[i] = p == null ? Task.FromResult<JArray>(null) : Task.Run(() => MapManifest.Packages.Read(prov, p), cancel);
        }
        long SizeOf(string p)
        {   // a package's data stands in the .uexp beside it
            if (p == null) return 0;
            long n = 0;
            foreach (var ext in new[] { ".umap", ".uasset", ".uexp" }) if (prov.TryGetGameFile(p + ext, out var gf)) n += gf.Size;
            return n;
        }
        void Fill(int from)
        {
            while (next < items.Count && next < from + ahead)
            {
                size[next] = SizeOf(pkgOf(items[next]));
                if (next > from && reading + size[next] > ReadAheadBytes) return;
                reading += size[next];
                Start(next++);
            }
        }
        for (int i = 0; i < items.Count; i++)
        {
            Fill(i);
            var a = tasks[i].GetAwaiter().GetResult();
            tasks[i] = null;
            reading -= size[i];
            yield return (items[i], a);
        }
    }

    /// <summary>The cells of the World Partition worlds this world places as level instances (AkiWorld_WP: the region worlds),
    /// added to w.Cells with the instance's data layers before their own and the instance transform; their data layers and
    /// landscapes too. Each instanced world is read from its index when that is current, else from the paks.</summary>
    static JArray AddLevelInstances(IFileProvider prov, string exportRoot, World w, Func<string, bool> fastGeoBounds, string gameVersion,
                                    Action<string> log, CancellationToken cancel)
    {
        var list = new JArray();
        foreach (var li in w.LevelInstances.ToList())
        {
            string sub = (string)li["world"];
            var sw = File.Exists(IndexPath(exportRoot, sub)) ? FromIndex(IndexPath(exportRoot, sub), gameVersion) : null;
            try { sw ??= Read(prov, sub, fastGeoBounds, log, cancel); }
            catch (InvalidOperationException e) { log?.Invoke($"map: a placed world was left out: {e.Message}"); continue; }   // one unreadable part does not stop the map
            var loc = li["location"].ToObject<double[]>(); var rot = li["rotation"].ToObject<float[]>(); var sc = li["scale"].ToObject<double[]>();
            bool identity = loc.All(v => Math.Abs(v) < 1e-3) && Math.Abs(rot[3]) > 0.999999 && sc.All(v => Math.Abs(v - 1) < 1e-6);
            FTransform? t = identity ? null : new FTransform(new FQuat(rot[0], rot[1], rot[2], rot[3]), new FVector(loc[0], loc[1], loc[2]), new FVector(sc[0], sc[1], sc[2]));
            var pre = li["data_layers"].ToObject<string[]>();
            foreach (var cell in sw.Cells)
            {
                cell.World = sub; cell.Transform = t;
                if (pre.Length > 0) cell.DataLayers = pre.Concat(cell.DataLayers).Distinct().ToArray();
                if (t is { } tt && cell.Min != null)
                {   // bounds in this world: the box of the moved corners
                    double[] mn = { double.MaxValue, double.MaxValue, double.MaxValue }, mx = { double.MinValue, double.MinValue, double.MinValue };
                    for (int k = 0; k < 8; k++)
                    {
                        var pt = tt.TransformPosition(new FVector((k & 1) == 0 ? cell.Min[0] : cell.Max[0], (k & 2) == 0 ? cell.Min[1] : cell.Max[1], (k & 4) == 0 ? cell.Min[2] : cell.Max[2]));
                        double[] v = { pt.X, pt.Y, pt.Z };
                        for (int j = 0; j < 3; j++) { mn[j] = Math.Min(mn[j], v[j]); mx[j] = Math.Max(mx[j], v[j]); }
                    }
                    cell.Min = mn; cell.Max = mx;
                }
                w.Cells.Add(cell);
            }
            var known = new HashSet<string>(w.DataLayers.Select(d => (string)d["name"]));
            foreach (var d in sw.DataLayers.Where(d => !known.Contains((string)d["name"])))
            {
                var dd = (JObject)d.DeepClone(); dd["world"] = sub; w.DataLayers.Add(dd);
            }
            foreach (var l in sw.Landscapes) { var ll = (JObject)l.DeepClone(); ll["world"] = sub; w.Landscapes.Add(ll); }
            var entry = (JObject)li.DeepClone();
            entry["cells"] = sw.Cells.Count; entry["identity_transform"] = identity;
            list.Add(entry);
            log?.Invoke($"map: level instance {sub}: {sw.Cells.Count:N0} cells{(pre.Length > 0 ? " under " + string.Join("+", pre) : "")}{(identity ? "" : ", moved")}");
        }
        return list;
    }

    /// <summary>environment.time_of_day: the base time of day of the world (BP_GlobalGI's TODDataAsset: the placed actor's, else
    /// the class default), its hour entries and weather assets (their package JSONs, with GISetting, are exported with the
    /// assets), the sun / moon timing of BP_GlobalGI, and the local overrides in the chunk (post-process volumes with a
    /// WeatherDataAsset or PPTODDataAsset, by reference).</summary>
    /// <summary>A level's height-map component: its settings asset (KuroHeightMapSettings), that asset's tile grid
    /// (KuroSplitTextureStreamerSettings) and the tiles loaded per side. A value absent on the component is its class
    /// default (BP_GlobalGI: 2 tiles per side).</summary>
    internal static JObject HeightMapEntry(MapManifest.Ctx c, string level, JObject comp)
    {
        var p = comp["Properties"] as JObject ?? new JObject();
        string settings = MapManifest.PackageOf(p["HeightMapSettings"]) is { } sp ? MapManifest.StripIndex(sp) : null;
        var o = new JObject
        {
            ["level"] = level, ["actor"] = (string)comp["Outer"]?["ObjectName"], ["component"] = (string)comp["Name"],
            ["settings"] = settings, ["load_num_per_side_pc"] = p["LoadNumPerSidePc"]?.DeepClone(),
        };
        if (settings == null) return o;
        try
        {
            var hs = c.P.Load(settings)?.OfType<JObject>().FirstOrDefault(x => (string)x["Type"] == "KuroHeightMapSettings")?["Properties"];
            string streamer = MapManifest.PackageOf(hs?["StreamerSettings"]) is { } st ? MapManifest.StripIndex(st) : null;
            o["shot_height"] = hs?["ShotHeight"]?.DeepClone();
            o["streamer_settings"] = streamer;
            var ss = streamer != null ? c.P.Load(streamer)?.OfType<JObject>().FirstOrDefault(x => (string)x["Type"] == "KuroSplitTextureStreamerSettings")?["Properties"] : null;
            if (ss != null)
            {
                o["side_cell_num"] = ss["SideCellNum"]?.DeepClone();
                o["size_per_cell_m"] = ss["SizePerCell"]?.DeepClone();
                o["start_world_position_m"] = ss["StartWorldPosition"]?.DeepClone();
                o["tiles"] = (ss["SplitTextureReferences"] as JArray)?.Count(x => (string)x?["AssetPathName"] is { } a && a != "None");
            }
        }
        catch (Exception e) { o["error"] = e.GetType().Name + ": " + e.Message; }
        return o;
    }

    /// <summary>environment.colour_map entry: the tile list the level's colour map component names. The tiles sit on a
    /// fixed grid of 504 m squares from the world origin; a key k covers grid index k - 1 when positive, k when negative
    /// (there is no key 0). Inside a tile, image columns follow +Y and rows, top to bottom, follow -X. box (centimetres,
    /// min X, min Y, max X, max Y): the tiles touching it and one tile around it are listed and exported; null = none.</summary>
    internal static JObject ColorMapEntry(MapManifest.Ctx c, string level, JObject comp, double[] box)
    {
        const double Tile = 50400;   // centimetres
        var p = comp["Properties"] as JObject ?? new JObject();
        string list = MapManifest.PackageOf(p["GlobalColorSplitTextures"]) is { } sp ? MapManifest.StripIndex(sp) : null;
        var o = new JObject
        {
            ["level"] = level, ["actor"] = (string)comp["Outer"]?["ObjectName"], ["component"] = (string)comp["Name"],
            ["split_textures"] = list,
        };
        if (list == null) { o["note"] = "the level sets no colour map tiles"; return o; }
        o["tile_size_m"] = 504;
        o["key_rule"] = "key k covers grid index k - 1 when k > 0 and k when k < 0 (no key 0); index i spans i * 504 m to (i + 1) * 504 m; key X along world X, key Y along world Y";
        o["orientation"] = "image columns, left to right, follow +Y; image rows, top to bottom, follow -X (row 0 is the tile's largest X)";
        o["srgb"] = true;
        try
        {
            var pairs = c.P.Load(list)?.OfType<JObject>().FirstOrDefault(x => (string)x["Type"] == "KuroGlobalColorSplitTextures")?["Properties"]?["CoordTexPair"] as JArray;
            o["tiles"] = pairs?.Count ?? 0;
            c.ExtraPackages.Add(list);
            if (box == null || pairs == null) return o;
            static int Index(int k) => k > 0 ? k - 1 : k;
            int ix0 = (int)Math.Floor(box[0] / Tile) - 1, ix1 = (int)Math.Floor((box[2] - 1e-3) / Tile) + 1;
            int iy0 = (int)Math.Floor(box[1] / Tile) - 1, iy1 = (int)Math.Floor((box[3] - 1e-3) / Tile) + 1;
            var near = new JArray();
            foreach (var e in pairs.OfType<JObject>())
            {
                int kx = (int?)e["Key"]?["X"] ?? 0, ky = (int?)e["Key"]?["Y"] ?? 0;
                int i = Index(kx), j = Index(ky);
                if (i < ix0 || i > ix1 || j < iy0 || j > iy1) continue;
                string tex = MapManifest.PackageOf(e["Value"]) is { } tp ? MapManifest.StripIndex(tp) : null;
                if (tex == null) continue;
                near.Add(new JObject { ["key"] = new JArray(kx, ky), ["texture"] = tex, ["world_min_m"] = new JArray(i * 504, j * 504) });
                c.ExtraTextures.Add(tex);
            }
            o["tiles_near"] = near;
        }
        catch (Exception e) { o["error"] = e.GetType().Name + ": " + e.Message; }
        return o;
    }

    /// <summary>environment.time_of_day. todOverride / sourceOverride: the time of day an interior uses when it is not
    /// BP_GlobalGI's (the post-process volume around the location, as character_lighting found it).</summary>
    internal static JObject TimeOfDay(IFileProvider prov, MapManifest.Ctx c, List<JObject> globalGi, string todOverride = null, string sourceOverride = null)
    {
        var o = new JObject();
        var gi = globalGi.FirstOrDefault();
        if (gi == null && todOverride == null) { o["note"] = "no BP_GlobalGI in the persistent levels"; return o; }
        var props = gi?["Properties"] as JObject ?? new JObject();
        JObject cdo = null;
        try
        {
            var bp = c.P.Load("Client/Content/Aki/Render/RuntimeBP/GI/BP_GlobalGI");
            cdo = bp?.OfType<JObject>().FirstOrDefault(x => ((string)x["Name"] ?? "").StartsWith("Default__BP_GlobalGI"))?["Properties"] as JObject;
        }
        catch (Exception) { }
        JToken P(string k) => props[k] ?? cdo?[k];
        string tod = todOverride ?? (MapManifest.PackageOf(P("TODDataAsset")) is { } tp ? MapManifest.StripIndex(tp) : null);
        o["source"] = todOverride != null && sourceOverride != null ? sourceOverride
                    : props["TODDataAsset"] != null ? "the placed BP_GlobalGI" : "BP_GlobalGI's class default";
        o["tod_data"] = tod;
        o["current_time"] = P("CurrTimeOfDay")?.DeepClone();
        o["day_length_seconds"] = P("TODCycleTime")?.DeepClone();
        o["sun_exists"] = P("SunLightExistTime")?.DeepClone(); o["moon_exists"] = P("MoonLightExistTime")?.DeepClone(); o["moon_visible"] = P("MoonVisibleTime")?.DeepClone();
        o["main_light_angle_limit"] = P("MainLightAngleLimit")?.DeepClone();
        // how far ahead the cached shadows take the time (x 0.05 h); the placed actor's value, else the class default
        o["main_direction_light_update_threshold"] = P("MainDirectionLightUpdateThreshold")?.DeepClone();
        o["sun_direction"] = "computed by BP_GlobalGI's script (CalculateLightDirection / GetLightDirectionFromVH) from the time of day; not stored as data";
        if (tod != null)
        {
            var tj = c.P.Load(tod)?.OfType<JObject>().FirstOrDefault(x => (string)x["Type"] == "KuroTODData")?["Properties"];
            var configs = (tj?["TODConfigs"] as JArray ?? new JArray()).Select(x => MapManifest.PackageOf(x) is { } wp ? MapManifest.StripIndex(wp) : null).ToList();
            o["sun_setting"] = MapCharacterLighting.TodSunSetting(tj as JObject);
            o["entries"] = new JArray((tj?["EntryDatas"] as JArray ?? new JArray()).OfType<JObject>().Select(e => new JObject
            {
                ["start"] = e["StartEndTime"]?["X"]?.DeepClone(), ["end"] = e["StartEndTime"]?["Y"]?.DeepClone(), ["index"] = e["DataIndex"]?.DeepClone(),
                ["weather"] = (int?)e["DataIndex"] is int i && i >= 0 && i < configs.Count ? configs[i] : null,
            }));
            o["weather_assets"] = new JArray(configs.Where(x => x != null));
            foreach (var wa in configs.Where(x => x != null)) c.ExtraPackages.Add(wa);
            c.ExtraPackages.Add(tod);
        }
        o["local_overrides"] = new JArray(((JArray)c.Environment["post_process_volumes"]).OfType<JObject>()
            .Where(v => v["properties"]?["WeatherDataAsset"] != null || v["properties"]?["PPTODDataAsset"] != null)
            .Select(v => new JObject
            {
                ["actor"] = v["actor"]?.DeepClone(), ["data_layers"] = v["data_layers"]?.DeepClone(),
                ["weather"] = MapManifest.PackageOf(v["properties"]?["WeatherDataAsset"]) is { } a ? MapManifest.StripIndex(a) : null,
                ["tod_data"] = MapManifest.PackageOf(v["properties"]?["PPTODDataAsset"]) is { } b ? MapManifest.StripIndex(b) : null,
            }));
        o["area_atmospheres"] = "db_area AreaAtmosphereInfo (an area's AtmosphereId -> a KuroTODData or weather asset blended in by the game): no area of this " +
                                "game version sets an AtmosphereId";
        o["runtime_overrides"] = "quests and plot sequences set other time-of-day / weather assets for a while (db_level_entity components, plot weather); not in the chunk";
        return o;
    }

    /// <summary>environment.sea: the sea surfaces of the chunk: flat ocean meshes (paths with /Ocean/ or OceanWave, or names ending
    /// _OC / _OW) placed as components (map 8: the persistent level) or as FastGeo components (other maps: the far grid
    /// CustomSSuperFar, so only with --far-ring), with the sea level (world Z of the surface), the rect (world X / Y) and the
    /// materials.</summary>
    static JArray Sea(IFileProvider prov, MapManifest.Ctx c)
    {
        var sea = new JArray();
        bool Ocean(string mp) => mp.Contains("/Ocean/", StringComparison.OrdinalIgnoreCase) || mp.Contains("OceanWave", StringComparison.OrdinalIgnoreCase)
            || mp.EndsWith("_OC", StringComparison.OrdinalIgnoreCase) || mp.EndsWith("_OW", StringComparison.OrdinalIgnoreCase)
            || mp.Contains("/HeiHaiAn/Water/", StringComparison.OrdinalIgnoreCase);
        var loaded = new Dictionary<string, CUE4Parse.UE4.Assets.Exports.StaticMesh.UStaticMesh>(StringComparer.OrdinalIgnoreCase);   // one ocean mesh is placed many times
        foreach (var e in c.Components.OfType<JObject>().Concat(c.FastGeo.OfType<JObject>()))
        {
            if (e["mesh"]?.Type != JTokenType.Integer) continue;
            string mp = (string)c.Meshes[(int)e["mesh"]]["package"];
            if (!Ocean(mp)) continue;
            try
            {
                if (!loaded.TryGetValue(mp, out var sm))
                    loaded[mp] = sm = prov.LoadPackageObject<CUE4Parse.UE4.Assets.Exports.StaticMesh.UStaticMesh>(mp + "." + Leaf(mp));
                var b = sm.RenderData?.Bounds;
                if (b == null || b.BoxExtent.Z > 1) continue;   // not flat: not a sea surface
                var loc = e["world"]["location"].ToObject<double[]>(); var sc = e["world"]["scale"].ToObject<double[]>();
                double cx = loc[0] + b.Origin.X * sc[0], cy = loc[1] + b.Origin.Y * sc[1];
                double ex = b.BoxExtent.X * Math.Abs(sc[0]), ey = b.BoxExtent.Y * Math.Abs(sc[1]);
                sea.Add(new JObject
                {
                    ["component"] = e["id"]?.DeepClone(), ["fastgeo"] = e["container"] != null, ["cell"] = e["cell"]?.DeepClone(), ["data_layers"] = e["data_layers"]?.DeepClone(),
                    ["mesh"] = mp, ["sea_level"] = Math.Round(loc[2] + b.Origin.Z * sc[2], 1),
                    ["rect"] = new JArray(Math.Round(cx - ex), Math.Round(cy - ey), Math.Round(cx + ex), Math.Round(cy + ey)),
                    ["materials"] = new JArray(sm.StaticMaterials?.Select(m => m.MaterialInterface?.ResolvedObject is { } ro ? Rules.Normalize(ro.GetPathName(), out _) ?? ro.GetPathName() : null) ?? Enumerable.Empty<string>()),
                    ["override_materials"] = e["override_materials"]?.DeepClone(),
                });
            }
            catch (Exception) { }
        }
        return sea;
    }

    static IEnumerable<JObject> AllEntries(MapManifest.Ctx c) =>
        new[] { c.Actors, c.Components, c.Instances, c.FastGeo, c.Lights, c.Decals, c.Effects, c.Landscape,
                (JArray)c.Environment["components"], (JArray)c.Environment["reflection_captures"], (JArray)c.Environment["post_process_volumes"] }
            .SelectMany(a => a.OfType<JObject>());

    /// <summary>The header's data-layer block: per layer of the world its kind, group, the game's table values and the
    /// counts in this chunk (cells, actors, components, instance lists and instances, FastGeo components, lights).</summary>
    static JObject LayerBlock(MapManifest.Ctx c, World w, IEnumerable<Cell> cells, HashSet<string> activated, DataLayerRules.Rules rules,
                              string mode, IEnumerable<string> included)
    {
        var cellCount = cells.SelectMany(x => x.DataLayers).GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());
        // one pass per list: layer -> its entries (an entry counts once per layer)
        static Dictionary<string, List<JObject>> ByLayer(JArray list)
        {
            var o = new Dictionary<string, List<JObject>>(StringComparer.Ordinal);
            foreach (var e in list.OfType<JObject>())
                foreach (var layer in (e["data_layers"] as JArray ?? new JArray()).Select(x => (string)x).Where(x => x != null).Distinct())
                {
                    if (!o.TryGetValue(layer, out var l)) o[layer] = l = new List<JObject>();
                    l.Add(e);
                }
            return o;
        }
        var actors = ByLayer(c.Actors); var components = ByLayer(c.Components); var instances = ByLayer(c.Instances);
        var fastGeo = ByLayer(c.FastGeo); var lights = ByLayer(c.Lights); var effects = ByLayer(c.Effects);
        static int N(Dictionary<string, List<JObject>> list, string layer) => list.TryGetValue(layer, out var l) ? l.Count : 0;
        var layers = new JArray();
        foreach (var d in w.DataLayers)
        {
            string name = (string)d["name"];
            var (kind, group, note) = DataLayerRules.Classify(name, activated.Contains(name), rules);
            rules.ByName.TryGetValue(DataLayerRules.ConfigName(name), out var info);
            var o = (JObject)d.DeepClone();
            o["short"] = DataLayerRules.Short(name);
            o["kind"] = kind; o["group"] = group;
            if (note != null) o["note"] = note;
            o["game_table"] = DataLayerRules.LayerJson(info);
            var inst = instances.GetValueOrDefault(name) ?? new List<JObject>();
            o["in_chunk"] = new JObject
            {
                ["cells"] = cellCount.GetValueOrDefault(name), ["actors"] = N(actors, name), ["components"] = N(components, name),
                ["instance_lists"] = inst.Count, ["instances"] = inst.Sum(e => MapManifest.Ctx.InstanceCount(e)),
                ["fastgeo"] = N(fastGeo, name), ["lights"] = N(lights, name), ["effects"] = N(effects, name),
            };
            layers.Add(o);
        }
        var groups = new JObject();
        foreach (var g in layers.OfType<JObject>().Where(l => (string)l["group"] != null).GroupBy(l => (string)l["group"]).OrderBy(g => g.Key, StringComparer.Ordinal))
            groups[g.Key] = new JArray(g.Select(l => (string)l["name"]));
        return new JObject
        {
            ["mode"] = mode, ["included"] = new JArray(included),
            ["rule"] = "an entry is present in a state when every layer in its data_layers is on in that state (an empty list: always)",
            ["layers"] = layers, ["groups"] = groups,
            ["sources"] = "kind and group from the layer names and the game's tables: db_datalayer.db (init_load) and the quest / level-play / entity " +
                          $"configs' SwitchDataLayers actions ({rules.Actions}; layers one action loads and unloads replace each other: one group)",
            ["notes"] = new JArray(rules.Notes),
        };
    }

    /// <summary>The states the add-on offers: default (the start state), day, night; layers named in neither list keep the
    /// default's choice.</summary>
    static JObject States(World w, HashSet<string> activated, DataLayerRules.Rules rules)
    {
        var start = new List<string>();
        foreach (var d in w.DataLayers)
        {
            string name = (string)d["name"];
            var (kind, _, _) = DataLayerRules.Classify(name, activated.Contains(name), rules);
            rules.ByName.TryGetValue(DataLayerRules.ConfigName(name), out var info);
            if (kind == "editor" || kind == "time_of_day") continue;
            if (activated.Contains(name) || kind == "quest" && info?.InitLoad == true) start.Add(name);
        }
        string night = w.DataLayers.Select(d => (string)d["name"]).FirstOrDefault(n => DataLayerRules.Short(n) == "Night");
        string day = w.DataLayers.Select(d => (string)d["name"]).FirstOrDefault(n => DataLayerRules.Short(n) == "DayTime");
        var o = new JObject
        {
            ["default"] = new JObject
            {
                ["include"] = new JArray(start),
                ["rule"] = "the start state: layers that start Activated in the world, plus the quest layers the game's data-layer table loads at " +
                           "the start (init_load), without editor layers; quest progress changes this per player (the server sends the loaded layers)",
            },
        };
        if (day != null || night != null)
        {
            o["day"] = new JObject { ["include"] = new JArray(start.Concat(day != null ? new[] { day } : Array.Empty<string>())), ["exclude"] = new JArray(night != null ? new[] { night } : Array.Empty<string>()) };
            o["night"] = new JObject { ["include"] = new JArray(start.Concat(night != null ? new[] { night } : Array.Empty<string>())), ["exclude"] = new JArray(day != null ? new[] { day } : Array.Empty<string>()) };
            o["time_of_day_note"] = "Night and DayTime are switched by native code by the time of day (day 6:00-18:00 in the game's time conditions); " +
                                    "they are never on together: day = default + DayTime, night = default + Night";
        }
        return o;
    }

    static (int actors, int comps, int inst, int fg, int lights, int decals, int effects, int landscape, int env, int rc, int ppv) Snapshot(MapManifest.Ctx c) =>
        (c.Actors.Count, c.Components.Count, c.Instances.Count, c.FastGeo.Count, c.Lights.Count, c.Decals.Count, c.Effects.Count, c.Landscape.Count,
         ((JArray)c.Environment["components"]).Count, ((JArray)c.Environment["reflection_captures"]).Count, ((JArray)c.Environment["post_process_volumes"]).Count);

    static void Tag(MapManifest.Ctx c, (int actors, int comps, int inst, int fg, int lights, int decals, int effects, int landscape, int env, int rc, int ppv) b, string cell, string ring,
                    string[] layers)
    {
        void T(JArray a, int from)
        {
            for (int i = from; i < a.Count; i++)
            {
                a[i]["cell"] = cell;
                if (ring == "far") a[i]["ring"] = "far";
                a[i]["data_layers"] = new JArray(layers);   // the cell's layers; empty = always there
            }
        }
        T(c.Actors, b.actors); T(c.Components, b.comps); T(c.Instances, b.inst); T(c.FastGeo, b.fg); T(c.Lights, b.lights); T(c.Decals, b.decals);
        T(c.Effects, b.effects); T(c.Landscape, b.landscape); T((JArray)c.Environment["components"], b.env);
        T((JArray)c.Environment["reflection_captures"], b.rc); T((JArray)c.Environment["post_process_volumes"], b.ppv);
    }

    // ------------------------------------------------------------------ the animated-object sweep (item 7.4)

    /// <summary>Over every level cell of a world: actor classes, movement / timeline / sequence components and the animated kinds
    /// of the manifest; then which blueprint classes tick (have a ReceiveTick function). Written to outFile.</summary>
    public static JObject Sweep(IFileProvider prov, string exportRoot, string worldArg, string gameVersion, string outFile, Action<string> log = null, CancellationToken cancel = default)
    {
        var sw = Stopwatch.StartNew();
        MapManifest.Packages.ClearReadErrors();
        string world = Normalize(worldArg);
        var w = File.Exists(IndexPath(exportRoot, world)) ? FromIndex(IndexPath(exportRoot, world), gameVersion) : null;
        w ??= Read(prov, world, null, log, cancel);
        var P = new MapManifest.Packages(prov);
        var classes = new Dictionary<string, (int n, string bp)>(StringComparer.Ordinal);
        var compTypes = new Dictionary<string, int>(StringComparer.Ordinal);
        int cells = 0, unreadable = 0, skeletalPosed = 0, skeletalWithAnim = 0;
        var levelCells = w.Cells.Where(c => c.Kind == "level" && c.Package != null).ToList();
        foreach (var cell in levelCells)
        {
            cancel.ThrowIfCancellationRequested();
            var arr = P.Load(cell.Package);
            P.Forget(cell.Package);
            if (arr == null) { unreadable++; continue; }
            cells++;
            foreach (var o in arr.OfType<JObject>())
            {
                string t = (string)o["Type"] ?? "";
                if (t.EndsWith("Component"))
                {
                    if (t.EndsWith("MovementComponent") || t.Contains("Timeline") || t.Contains("Rotating") || t.Contains("Sequence"))
                        compTypes[t] = compTypes.GetValueOrDefault(t) + 1;
                    if (t.EndsWith("SkeletalMeshComponent") && o["Properties"]?["AnimationData"] is JObject ad)
                    { skeletalPosed++; if (ad["AnimToPlay"] is JObject) skeletalWithAnim++; }
                    continue;
                }
                if ((string)o["Outer"]?["ObjectName"] is not { } outer || !outer.StartsWith("Level'")) continue;   // actors sit directly in the level
                string cls = (string)o["Class"] ?? "";
                string bp = cls.StartsWith("BlueprintGeneratedClass'") ? MapManifest.StripIndex(Rules.Normalize(cls.Substring(cls.IndexOf('\'') + 1).TrimEnd('\''), out _) ?? "") : null;
                var cur = classes.GetValueOrDefault(t);
                classes[t] = (cur.n + 1, bp ?? cur.bp);
            }
            if (cells % 2000 == 0) log?.Invoke($"sweep: {cells:N0} / {levelCells.Count:N0} cells");
        }
        // which blueprint classes tick
        var ticking = new JArray();
        foreach (var (t, (n, bp)) in classes.Where(x => x.Value.bp != null).OrderByDescending(x => x.Value.n))
        {
            var arr = P.Load(bp);
            P.Forget(bp);
            var fns = arr?.OfType<JObject>().Where(o => (string)o["Type"] == "Function").Select(o => (string)o["Name"]).ToList() ?? new List<string>();
            var cls = arr?.OfType<JObject>().FirstOrDefault(o => (string)o["Type"] == "BlueprintGeneratedClass");
            bool tick = fns.Contains("ReceiveTick");
            if (tick || t.Contains("Float") || t.Contains("Flick") || t.Contains("Swing") || t.Contains("Rotat") || t.Contains("Sequence"))
                ticking.Add(new JObject
                {
                    ["class"] = t, ["blueprint"] = bp, ["actors"] = n, ["receive_tick"] = tick,
                    ["native_parent"] = cls?["SuperStruct"]?["ObjectName"]?.DeepClone(),
                    ["covered_by_manifest"] = t.Contains("FloatingStaticMesh") || t.Contains("FlickLight") || t.Contains("FlickerLight") || t.Contains("Swing") && t.EndsWith("_C"),
                });
        }
        var doc = new JObject
        {
            ["format"] = "wuwa.map_animated_sweep", ["version"] = 1, ["game_version"] = gameVersion, ["world"] = world,
            ["level_cells_read"] = cells, ["level_cells_unreadable"] = unreadable, ["seconds"] = Math.Round(sw.Elapsed.TotalSeconds),
            ["posed_skeletal_components"] = skeletalPosed, ["posed_skeletal_with_animation"] = skeletalWithAnim,
            ["movement_timeline_sequence_components"] = JObject.FromObject(compTypes),
            ["sequence_actors"] = classes.Where(x => x.Key.Contains("Sequence")).Sum(x => x.Value.n),
            ["animated_and_ticking_classes"] = ticking,
            ["actor_classes"] = new JObject(classes.OrderByDescending(x => x.Value.n).Select(x => new JProperty(x.Key, x.Value.n))),
        };
        AtomicFile.WriteAllText(outFile, doc.ToString(Formatting.Indented));
        log?.Invoke($"sweep: {cells:N0} cells, {classes.Count} actor classes, {ticking.Count(x => (bool)x["receive_tick"])} blueprint classes with ReceiveTick -> {outFile} ({sw.Elapsed.TotalSeconds:F0} s)");
        return doc;
    }

    // ------------------------------------------------------------------ FastGeo

    internal static void AddFastGeo(MapManifest.Ctx c, JObject container, string pkg, string cell)
    {
        string cname = (string)container["Name"];
        foreach (var (comp, cluster, hlod) in FastGeoComponents(container))
        {
            if (c.KeepAt != null && comp["WorldBounds"] is JObject wb && wb["Origin"] is { } o0 && wb["BoxExtent"] is { } be
                && !c.KeepAt((double)o0["X"], (double)o0["Y"], Math.Max((double)be["X"], (double)be["Y"]))) { c.CutAway++; continue; }
            var smd = comp["SceneProxyDesc"]?["StaticMeshSceneProxyDesc"];
            var pd = comp["SceneProxyDesc"]?["PrimitiveSceneProxyDesc"];
            var wt = comp["WorldTransform"] as JObject; var lt = comp["LocalTransform"] as JObject;
            var mesh = MapManifest.AddMesh(c, smd?["StaticMesh"]);
            c.FastGeo.Add(new JObject
            {
                ["id"] = $"{cname}.{(string)cluster["Name"]}.{(int?)comp["ComponentIndex"]}", ["container"] = pkg, ["cluster"] = cluster["Name"]?.DeepClone(),
                ["cluster_index"] = cluster["ComponentClusterIndex"]?.DeepClone(), ["component_index"] = comp["ComponentIndex"]?.DeepClone(), ["hlod"] = hlod,
                ["type"] = "FastGeoStaticMeshComponent", ["mesh"] = mesh,
                ["world"] = wt != null ? MapManifest.T(MapManifest.FromJson(wt)) : null, ["local"] = lt != null ? MapManifest.T(MapManifest.FromJson(lt)) : null,
                ["override_materials"] = new JArray((comp["OverrideMaterials"] as JArray ?? new JArray()).Select(m => MapManifest.Material(c, m))),
                ["custom_primitive_data"] = comp["CustomPrimitiveData"]?.DeepClone(),
                ["visible"] = (bool?)comp["bVisible"] ?? true,
                ["cast_shadow"] = (bool?)pd?["CastShadow"] ?? true,
                ["cast_shadow_reading"] = "probable: word 0 of the scene proxy flags",
                ["detail_mode"] = comp["DetailMode"]?.DeepClone(),
                ["world_bounds"] = comp["WorldBounds"]?.DeepClone(),
            });
        }
    }

    // ------------------------------------------------------------------ landscape files

    /// <summary>The heightmap texel of a component vertex: each subsection stores its own edge row, so the subsection index is added.</summary>
    internal const string HeightTexel = "texel of vertex (x, y) of the component (0 .. component_size_quads) = (x + sx, y + sy) + heightmap_scale_bias.ZW * texture size, " +
        "with sx = min(floor(x / subsection_size_quads), num_subsections - 1) and sy likewise (each subsection stores its own edge row: " +
        "a component is (subsection_size_quads + 1) * num_subsections texels wide); heightmap_scale_bias.XY = 1 / texture size";

    static void LandscapeAssets(IFileProvider prov, string exportRoot, ChainExtractor ex, List<(JObject entry, string pkg, string comp)> list, MapManifest.Result r, Action<string> log)
    {
        int heights = 0, weights = 0, meshes = 0, indexes = 0;
        var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in list.GroupBy(x => x.pkg))
        {
            CUE4Parse.UE4.Assets.IPackage pkg;
            try { pkg = prov.LoadPackage(prov.TryGetGameFile(group.Key + ".umap", out var gf) ? gf : prov[group.Key]); }
            catch (Exception e) { r.Errors.Add($"landscape {group.Key}: {e.Message}"); continue; }
            var exports = pkg.GetExports().ToList();
            string dir = Path.Combine(exportRoot, group.Key.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(dir);
            string rel(string f) => Path.GetRelativePath(exportRoot, f).Replace(Path.DirectorySeparatorChar, '/');
            foreach (var (entry, _, compName) in group)
            {
                bool heightsOnly = (string)entry["ring"] == "terrain";
                // a cell package can hold several landscape proxies, each with its own LandscapeComponent_0.. and Texture2D_0..:
                // components and textures are found by their proxy and name, and each proxy's files go in a folder of its own
                string proxy = ((string)entry["actor"])?.Split(':').Last();
                var comp = exports.OfType<ULandscapeComponent>().FirstOrDefault(x => x.Name == compName && x.Outer?.Name == proxy);
                if (comp == null) { entry["files_error"] = "component not found in the package"; continue; }
                UTexture2D Tex(string objectName)
                {   // "Texture2D'World:PersistentLevel.<proxy>.Texture2D_16'"
                    var parts = objectName?.Trim('\'').Split('\'', '.', ':').Where(s => s.Length > 0).ToArray();
                    if (parts == null || parts.Length < 2) return null;
                    string name = parts[^1], outer = parts[^2];
                    return exports.OfType<UTexture2D>().FirstOrDefault(t => t.Name == name && t.Outer?.Name == outer);
                }
                string pdir = Path.Combine(dir, proxy ?? "");
                Directory.CreateDirectory(pdir);
                // heights: R = high byte, G = low byte (UE's heightmap texture layout); world z = (h - 32768) / 128 * proxy scale Z + proxy z
                if (Tex((string)entry["heightmap_texture"]) is { } ht)
                {
                    string f = Path.Combine(pdir, ht.Name + ".height16.png");
                    if (done.Add(f))
                    {
                        if (Decode(ht) is { } img && Channels(img) is { } ch)
                        {
                            var v = new ushort[img.Width * img.Height];
                            for (int i = 0; i < v.Length; i++) v[i] = (ushort)((img.Data[i * 4 + ch.r] << 8) | img.Data[i * 4 + ch.g]);
                            Png.WriteGray16(f, img.Width, img.Height, v);
                            heights++;
                        }
                        else r.Errors.Add($"heightmap {group.Key}.{ht.Name}: not decoded");
                    }
                    entry["heightmap_file"] = rel(f);
                    entry["heightmap_size"] = new JArray(ht.PlatformData?.SizeX, ht.PlatformData?.SizeY);
                }
                entry["height_formula"] = "h = 16-bit value of heightmap_file (R high byte, G low byte of the texture); local z = (h - 32768) / 128; " +
                                          "world = local quad (x, y, z) transformed by world (the proxy's scale gives cm per quad and the Z scale); " +
                                          HeightTexel;
                if (heightsOnly) continue;   // the terrain ring: heights and rect only
                // weightmaps: RGBA as stored (one layer per channel, see weightmap_layer_allocations)
                var wfiles = new JArray();
                foreach (var wn in entry["weightmap_textures"] as JArray ?? new JArray())
                {
                    var wt = Tex((string)wn);
                    if (wt == null) { wfiles.Add(null); continue; }
                    string f = Path.Combine(pdir, wt.Name + ".weight.png");
                    if (done.Add(f))
                    {
                        if (Decode(wt) is { } img && Channels(img) is { } ch)
                        {
                            var px = new byte[img.Width * img.Height * 4];
                            for (int i = 0; i < img.Width * img.Height; i++)
                            { px[i * 4] = img.Data[i * 4 + ch.r]; px[i * 4 + 1] = img.Data[i * 4 + ch.g]; px[i * 4 + 2] = img.Data[i * 4 + ch.b]; px[i * 4 + 3] = img.Data[i * 4 + 3]; }
                            Png.WriteRgba8(f, img.Width, img.Height, px);
                            weights++;
                        }
                        else r.Errors.Add($"weightmap {group.Key}.{wt.Name}: not decoded");
                    }
                    wfiles.Add(rel(f));
                }
                entry["weightmap_files"] = wfiles;
                // the index map (Kuro): RGBA as stored, 8 bit per channel, read with nearest filtering
                if (Tex((string)entry["indexmap_texture"]) is { } it)
                {
                    string f = Path.Combine(pdir, it.Name + ".index.png");
                    if (done.Add(f))
                    {
                        if (Decode(it) is { } img && Channels(img) is { } ch)
                        {
                            var px = new byte[img.Width * img.Height * 4];
                            for (int i = 0; i < img.Width * img.Height; i++)
                            { px[i * 4] = img.Data[i * 4 + ch.r]; px[i * 4 + 1] = img.Data[i * 4 + ch.g]; px[i * 4 + 2] = img.Data[i * 4 + ch.b]; px[i * 4 + 3] = img.Data[i * 4 + 3]; }
                            Png.WriteRgba8(f, img.Width, img.Height, px);
                            indexes++;
                        }
                        else r.Errors.Add($"index map {group.Key}.{it.Name}: not decoded");
                    }
                    entry["indexmap_file"] = rel(f);
                    entry["indexmap_size"] = new JArray(it.PlatformData?.SizeX, it.PlatformData?.SizeY);
                    entry["indexmap_format"] = $"{it.Format}, sRGB {(it.SRGB ? "on" : "off")}, filter {it.Filter}; RGBA written as stored";
                }
                // the component as a mesh (CUE4Parse's LandscapeMeshExporter2, UEFormat like the other meshes)
                try
                {
                    var files = ex.ExportObject(comp, group.Key + "." + compName);
                    entry["mesh_files"] = new JArray(files);
                    entry["mesh_format"] = files.Any(x => x.EndsWith(".uemodel")) ? "uemodel (UEFormat static mesh, LOD 0, in the component's local space)" : "not written";
                    if (files.Count > 0) meshes++;
                }
                catch (Exception e) { entry["mesh_error"] = e.GetType().Name + ": " + e.Message; }
            }
        }
        log?.Invoke($"map: landscape: {heights} heightmaps (16 bit), {weights} weightmaps, {indexes} index maps, {meshes} component meshes");
        r.Assets["landscape_indexmaps"] = (indexes, 0);
        r.Assets["landscape_heightmaps"] = (heights, 0); r.Assets["landscape_weightmaps"] = (weights, 0); r.Assets["landscape_meshes"] = (meshes, 0);
    }

    /// <summary>A heightmap texture as 16-bit values (R high byte, G low byte), or null.</summary>
    internal static (int w, int h, ushort[] v)? DecodeHeights(UTexture2D t)
    {
        if (Decode(t) is not { } img || Channels(img) is not { } ch) return null;
        var v = new ushort[img.Width * img.Height];
        for (int i = 0; i < v.Length; i++) v[i] = (ushort)((img.Data[i * 4 + ch.r] << 8) | img.Data[i * 4 + ch.g]);
        return (img.Width, img.Height, v);
    }

    static CTexture Decode(UTexture2D t)
    {
        try
        {
            var mip = t.GetFirstMip();
            return mip != null ? t.Decode(mip) : null;
        }
        catch (Exception) { return null; }
    }

    static (int r, int g, int b)? Channels(CTexture img)
    {
        if (img.Data.Length != img.Width * img.Height * 4) return null;
        return img.PixelFormat switch
        {
            CUE4Parse.UE4.Assets.Exports.Texture.EPixelFormat.PF_B8G8R8A8 => (2, 1, 0),
            CUE4Parse.UE4.Assets.Exports.Texture.EPixelFormat.PF_R8G8B8A8 => (0, 1, 2),
            _ => null,
        };
    }
}
