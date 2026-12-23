using System.Diagnostics;
using System.Text;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Objects.Core.Math;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>Per-cell counts of a world: WW_MapCellStats_&lt;world&gt;.json beside the
/// index, built once by --map-cell-stats. Each cell is read as a chunk export reads it (MapManifest.Level / the FastGeo
/// container) and counted; the estimate of a selection adds the cells up (Estimate).</summary>
public static class MapCellStats
{
    public const string Format = "wuwa.map_cell_stats";
    public static string PathFor(string exportRoot, string world) =>
        Path.Combine(Path.GetDirectoryName(MapWorld.IndexPath(exportRoot, world))!, "WW_MapCellStats_" + world.Substring(world.LastIndexOf('/') + 1) + ".json");

    /// <summary>Peak memory of a chunk run (GB), from runs with assets: base (the provider and the world indexes) + per million
    /// instances + per thousand cells, times the safety margin.</summary>
    public static double MemBaseGb = 7.0, MemPerMInstancesGb = 0.5, MemPerKCellsGb = 0.2, MemMargin = 1.12;
    /// <summary>Manifest bytes: header constant + the cells' bytes times this factor (the cell bytes are measured on the cell's
    /// entries alone; the factor covers indentation inside the arrays and the per-file tables).</summary>
    public static double BytesFactor = 1.0, BytesHeader = 2_000_000;

    static readonly string[] SkipGrids = { "GridAuto_Navigation", "Grid_VoxelPartition", "Grid_Audio", "Grid_Collision", "Grid_PVS", "ClientEntity", "Grid_LevelInstance" };

    public static string Build(IFileProvider prov, string exportRoot, string worldArg, string gameVersion, Action<string> log = null, CancellationToken cancel = default)
    {
        var sw = Stopwatch.StartNew();
        string world = MapWorld.Normalize(worldArg);
        var w = File.Exists(MapWorld.IndexPath(exportRoot, world)) ? MapWorld.FromIndex(MapWorld.IndexPath(exportRoot, world), gameVersion) : null;
        w ??= MapWorld.Read(prov, world, _ => true, log, cancel);
        var meshTable = new List<string>(); var meshIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var cells = new JArray();
        var P = new MapManifest.Packages(prov);
        int i = 0, read = 0, failed = 0;
        var todo = w.Cells.Where(c => !SkipGrids.Contains(c.Grid)).ToList();
        foreach (var cell in todo)
        {
            cancel.ThrowIfCancellationRequested();
            var c = new MapManifest.Ctx { P = P, Prov = prov, Spill = new List<string>() };
            var o = new JObject { ["name"] = cell.Name, ["grid"] = cell.Grid };
            try
            {
                if (cell.Kind == "level")
                {
                    var exports = P.Load(cell.Package);
                    var wo = exports?.OfType<JObject>().FirstOrDefault(x => (string)x["Type"] == "World");
                    var level = P.Resolve(wo?["PersistentLevel"]);
                    if (level == null) { o["error"] = "no level"; failed++; }
                    else
                    {
                        MapManifest.Level(c, cell.Package, level, FTransform.Identity);
                        foreach (var ud in level["Properties"]?["AssetUserData"] as JArray ?? new JArray())
                            if (P.Resolve(ud) is { } cont && (string)cont["Type"] is "FastGeoContainer" or "SPFastGeoContainer") MapWorld.AddFastGeo(c, cont, cell.Package, cell.Name);
                        read++;
                    }
                    P.Forget(cell.Package);
                }
                else
                {
                    var arr = P.Load(cell.Container);
                    var cont = arr?.OfType<JObject>().FirstOrDefault(x => (string)x["Type"] is "FastGeoContainer" or "SPFastGeoContainer");
                    if (cont == null) { o["error"] = "container not readable"; failed++; }
                    else { MapWorld.AddFastGeo(c, cont, cell.Container, cell.Name); read++; }
                    P.Forget(cell.Container);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { o["error"] = e.GetType().Name + ": " + e.Message; failed++; }
            // counts
            int instances = c.Instances.Sum(x => MapManifest.Ctx.InstanceCount(x));
            o["actors"] = c.Actors.Count; o["components"] = c.Components.Count; o["fastgeo"] = c.FastGeo.Count;
            o["instance_lists"] = c.Instances.Count; o["instances"] = instances;
            o["lights"] = c.Lights.Count; o["effects"] = c.Effects.Count; o["decals"] = c.Decals.Count;
            o["landscape_components"] = c.Landscape.Count;
            var ids = new SortedSet<int>();
            foreach (var m in c.Meshes.OfType<JObject>())
            {
                string pk = (string)m["package"];
                if (!meshIndex.TryGetValue(pk, out int k)) { k = meshTable.Count; meshTable.Add(pk); meshIndex[pk] = k; }
                ids.Add(k);
            }
            o["meshes"] = new JArray(ids);
            o["bytes"] = Bytes(c);
            cells.Add(o);
            if (++i % 2000 == 0) log?.Invoke($"map cell stats: {i:N0} / {todo.Count:N0} cells ({sw.Elapsed.TotalSeconds:F0} s)");
        }
        string path = PathFor(exportRoot, world);
        var doc = new JObject
        {
            ["format"] = Format, ["version"] = 1, ["game_version"] = gameVersion, ["tool"] = "wuwa_extract",
            ["generated"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
            ["world"] = world, ["build_seconds"] = Math.Round(sw.Elapsed.TotalSeconds, 1),
            ["cells_read"] = read, ["cells_failed"] = failed,
            ["grids_left_out"] = new JArray(SkipGrids),
            ["level_instances"] = new JArray(w.LevelInstances.Select(l => new JObject
            {
                ["world"] = (string)l["world"], ["data_layers"] = l["data_layers"]?.DeepClone(),
                ["stats_file"] = Path.GetRelativePath(exportRoot, PathFor(exportRoot, (string)l["world"])).Replace('\\', '/'),
            })),
            ["estimate"] = new JObject
            {
                ["selection"] = "a cell counts when it would be read by --map --box: its bounds intersect the box in X / Y, its grid is selected, its data " +
                                "layers are in the chosen state (join with the index by cell name); the cells of level-instanced worlds come from their own files",
                ["counts"] = "every count adds up over the selected cells; unique meshes = the size of the union of their mesh ids",
                ["manifest_bytes"] = $"{BytesHeader:F0} + {BytesFactor} x the sum of the cells' bytes",
                ["peak_memory_gb"] = $"({MemBaseGb} + {MemPerMInstancesGb} x instances / 1e6 + {MemPerKCellsGb} x cells / 1000) x {MemMargin} (a run with assets; " +
                                     "never below the measured peak in the calibration runs)",
                ["constants"] = new JObject
                {
                    ["bytes_header"] = BytesHeader, ["bytes_factor"] = BytesFactor, ["mem_base_gb"] = MemBaseGb,
                    ["mem_per_million_instances_gb"] = MemPerMInstancesGb, ["mem_per_thousand_cells_gb"] = MemPerKCellsGb, ["mem_margin"] = MemMargin,
                },
                ["per_state"] = "the counts of a cell all belong to its data layers (in the index): a cell is in a state when all its layers are on",
            },
            ["meshes"] = new JArray(meshTable),
            ["cells"] = cells,
        };
        string tmp = path + ".tmp";
        using (var fs = new StreamWriter(tmp, false, new UTF8Encoding(false), 1 << 20))
        using (var jw = new JsonTextWriter(fs) { Formatting = Formatting.None })
            doc.WriteTo(jw);
        File.Move(tmp, path, true);
        log?.Invoke($"map cell stats: {todo.Count:N0} cells ({read:N0} read, {failed} failed), {meshTable.Count:N0} meshes -> {path} " +
                    $"({new FileInfo(path).Length / 1024} KB, {sw.Elapsed.TotalSeconds:F0} s)");
        return path;
    }

    /// <summary>Bytes the cell's entries take in a manifest: each entry as indented JSON (instance lists compact, as written).</summary>
    static long Bytes(MapManifest.Ctx c)
    {
        long n = 0;
        foreach (var e in c.Instances.OfType<JObject>())
            if (e["transforms"] is JArray tr)
            {
                n += tr.ToString(Formatting.None).Length + tr.Count * 6;   // + the in-box flags
                var copy = (JObject)e.DeepClone(); copy.Remove("transforms"); n += copy.ToString(Formatting.Indented).Length;
            }
        foreach (var list in new[] { c.Actors, c.Components, c.FastGeo, c.Lights, c.Decals, c.Effects, c.Landscape, c.Animated,
                                     (JArray)c.Environment["components"], (JArray)c.Environment["reflection_captures"], (JArray)c.Environment["post_process_volumes"] })
            foreach (var e in list) n += e.ToString(Formatting.Indented).Length * 3 / 2;   // nested two levels deeper in the file
        return n;
    }

    // ------------------------------------------------------------------ the estimate

    public sealed class Estimate
    {
        public int Cells; public long Actors, Components, FastGeo, InstanceLists, Instances, Lights, Effects, Decals, Bytes;
        public int UniqueMeshes; public double PeakGb, ManifestMb;
        public Dictionary<string, long> LightsByState = new();       // with states: the lights of the cells in each state
        [JsonIgnore] public List<string> MeshList = new();
        public List<string> Notes = new();
        public JObject ToJson() => JObject.FromObject(this);
    }

    /// <summary>The estimate of a chunk run from the stats files of the world and its level-instanced worlds (missing files are
    /// noted, their cells not counted). state: null = every layer; else the layers that are on (a cell counts when all its
    /// layers are on).</summary>
    static readonly Dictionary<string, (DateTime time, JObject doc)> cache = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, (DateTime time, string version, MapWorld.World world)> indexCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Drops the indexes and stats read for estimates (they are large; read again on the next estimate).</summary>
    public static void Forget()
    {
        lock (indexCache) indexCache.Clear();
        lock (cache) cache.Clear();
    }

    /// <summary>A world index, read once per change on disk (an estimate is asked for on every change of a selection).</summary>
    static MapWorld.World Index(string path, string gameVersion)
    {
        lock (indexCache)
        {
            if (!File.Exists(path)) return null;
            var t = File.GetLastWriteTimeUtc(path);
            if (indexCache.TryGetValue(path, out var hit) && hit.time == t && hit.version == gameVersion) return hit.world;
            var w = MapWorld.FromIndex(path, gameVersion);
            indexCache[path] = (t, gameVersion, w);
            return w;
        }
    }

    /// <summary>A stats file, parsed once per change on disk.</summary>
    static JObject Stats(string path)
    {
        lock (cache)
        {
            var t = File.GetLastWriteTimeUtc(path);
            if (cache.TryGetValue(path, out var hit) && hit.time == t) return hit.doc;
            var doc = JObject.Parse(File.ReadAllText(path));
            cache[path] = (t, doc);
            return doc;
        }
    }

    public static Estimate For(string exportRoot, string worldArg, string gameVersion, double[] box, string[] grids, HashSet<string> state,
                               Dictionary<string, HashSet<string>> states = null, double radius = 0)
    {
        string world = MapWorld.Normalize(worldArg);
        grids ??= MapWorld.DefaultGrids;
        var est = new Estimate();
        var meshes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var worlds = new List<(string world, string[] pre)> { (world, Array.Empty<string>()) };
        var top = Index(MapWorld.IndexPath(exportRoot, world), gameVersion);
        if (top == null) { est.Notes.Add("no current index for " + world); return est; }
        foreach (var li in top.LevelInstances) worlds.Add(((string)li["world"], li["data_layers"]?.ToObject<string[]>() ?? Array.Empty<string>()));
        foreach (var (wpk, pre) in worlds)
        {
            var w = wpk == world ? top : Index(MapWorld.IndexPath(exportRoot, wpk), gameVersion);
            string sp = PathFor(exportRoot, wpk);
            if (w == null || !File.Exists(sp)) { est.Notes.Add($"no index or stats for {wpk}: not counted"); continue; }
            var stats = Stats(sp);
            var table = stats["meshes"].ToObject<string[]>();
            var byName = stats["cells"].OfType<JObject>().ToDictionary(x => (string)x["name"], x => x);
            foreach (var cell in w.Cells)
            {
                if (!grids.Any(t => MapWorld.GridMatches(t, cell.Grid))) continue;
                if (!cell.Intersects(box[0], box[1], box[2], box[3])) continue;
                if (radius > 0 && !cell.TouchesCircle((box[0] + box[2]) / 2, (box[1] + box[3]) / 2, radius)) continue;
                var layers = pre.Concat(cell.DataLayers);
                if (state != null && !layers.All(state.Contains)) continue;
                if (!byName.TryGetValue(cell.Name, out var s)) continue;
                est.Cells++;
                est.Actors += (long)s["actors"]; est.Components += (long)s["components"]; est.FastGeo += (long)s["fastgeo"];
                est.InstanceLists += (long)s["instance_lists"]; est.Instances += (long)s["instances"]; est.Lights += (long)s["lights"];
                est.Effects += (long)s["effects"]; est.Decals += (long)s["decals"]; est.Bytes += (long)s["bytes"];
                foreach (var k in s["meshes"]) meshes.Add(table[(int)k]);
                if (states != null)
                    foreach (var (sn, on) in states)
                        if (layers.All(on.Contains)) est.LightsByState[sn] = est.LightsByState.GetValueOrDefault(sn) + (long)s["lights"];
            }
        }
        est.UniqueMeshes = meshes.Count;
        est.MeshList = meshes.ToList();
        est.ManifestMb = Math.Round((BytesHeader + BytesFactor * est.Bytes) / 1e6, 1);
        est.PeakGb = Math.Round((MemBaseGb + MemPerMInstancesGb * est.Instances / 1e6 + MemPerKCellsGb * est.Cells / 1000.0) * MemMargin, 1);
        return est;
    }
}
