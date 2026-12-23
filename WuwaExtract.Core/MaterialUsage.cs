// --material-usage: which master materials the game's maps and locations place, and how often.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse.UE4.Assets.Exports.StaticMesh;
using CUE4Parse.UE4.Objects.Core.Math;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>Reads every cell of every open-world map (with its level-instanced worlds, every data layer) and every level of every
/// location in WW_MapLocations.json, as a map export reads them, and counts per master material (the root of the Parent chain):
/// placements per material slot (components, FastGeo components, instances; override materials applied), the same without
/// foliage instances, the material instances, the maps / locations, and the summed top-down bounds area of the placements.</summary>
public static class MaterialUsage
{
    static readonly string[] SkipGrids = { "GridAuto_Navigation", "Grid_Navigation", "Grid_VoxelPartition", "Grid_Audio", "Grid_Collision", "Grid_PVS", "ClientEntity", "Grid_LevelInstance" };
    static readonly string[] EnginePlaceholders = { "WorldGridMaterial", "BasicShapeMaterial", "DefaultMaterial", "DefaultDeferredDecalMaterial", "DefaultLightFunctionMaterial" };

    sealed class Tally
    {
        public long Placements, PlacementsNoFoliage, FoliageInstances, Components, FastGeo, Instances;
        public double AreaM2;
        public readonly HashSet<string> Mis = new(StringComparer.OrdinalIgnoreCase), Places = new(StringComparer.Ordinal);
        public void Add(Tally o)
        {
            Placements += o.Placements; PlacementsNoFoliage += o.PlacementsNoFoliage; FoliageInstances += o.FoliageInstances;
            Components += o.Components; FastGeo += o.FastGeo; Instances += o.Instances; AreaM2 += o.AreaM2;
            Mis.UnionWith(o.Mis); Places.UnionWith(o.Places);
        }
    }

    sealed class Run
    {
        public IFileProvider Prov;
        public readonly ConcurrentDictionary<string, (string[] slots, double area)> Meshes = new(StringComparer.OrdinalIgnoreCase);
        public readonly ConcurrentDictionary<string, string> Masters = new(StringComparer.OrdinalIgnoreCase);
        // the tallies being filled (one world at a time; then saved and merged into the totals)
        public Dictionary<string, Tally> Scene = new(StringComparer.OrdinalIgnoreCase), Landscape = new(StringComparer.OrdinalIgnoreCase),
                                         Persistent = new(StringComparer.OrdinalIgnoreCase);
        public long Cells, Failed, Levels;
    }

    const int PartCells = 3000;
    const int PartCellsByName = 500;   // small parts: a run that is stopped loses little
    const long LargestCell = 24L << 20;   // bytes of a cell's package
    static readonly bool Trace = Environment.GetEnvironmentVariable("WUWA_MU_TRACE") == "1";   // one log line per cell

    public static string Build(IFileProvider prov, string dataRoot, string outRoot, string gameVersion, int threads, Action<string> log = null, CancellationToken cancel = default,
                               Func<double> peakGb = null, string only = null)
    {
        var sw = Stopwatch.StartNew();
        var run = new Run { Prov = prov };
        var locations = MapPanelData.Load(MapPanelData.LocationsPath(dataRoot)) ?? throw new InvalidOperationException("no WW_MapLocations.json under " + dataRoot);
        var all = ((JArray)locations["locations"]).OfType<JObject>().ToList();
        threads = Math.Max(1, threads);

        // open-world maps: their worlds, each once (798 and 913 are also regions of map 8)
        var worldPlaces = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in all.Where(l => (string)l["group"] == "open_world_map"))
        {
            string place = "map " + string.Join("/", (m["map_ids"] as JArray ?? new JArray()).Select(x => (string)x)) + (m["title"] is { } t && t.Type == JTokenType.String ? " " + (string)t : "");
            var stack = new Stack<string>(); stack.Push((string)m["level"]);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (stack.Count > 0)
            {
                string wname = stack.Pop();
                if (!seen.Add(wname)) continue;
                (worldPlaces.TryGetValue(wname, out var ps) ? ps : worldPlaces[wname] = new HashSet<string>()).Add(place);
                string ip = MapWorld.IndexPath(dataRoot, wname);
                if (File.Exists(ip)) foreach (var li in MapWorld.FromIndex(ip, gameVersion).LevelInstances) stack.Push((string)li["world"]);
            }
        }
        if (only != null) worldPlaces = worldPlaces.Where(k => k.Key.Contains(only, StringComparison.OrdinalIgnoreCase)).ToDictionary(k => k.Key, k => k.Value, StringComparer.OrdinalIgnoreCase);

        // a finished world's tallies are saved, so a run that stops (the memory guard) goes on from there
        string partDir = Path.Combine(outRoot, ".material_usage");
        Directory.CreateDirectory(partDir);
        var total = (scene: run.Scene, land: run.Landscape, pers: run.Persistent);
        void Begin() { run.Scene = new(StringComparer.OrdinalIgnoreCase); run.Landscape = new(StringComparer.OrdinalIgnoreCase); run.Persistent = new(StringComparer.OrdinalIgnoreCase); }
        void End(string part)
        {
            var doc = new JObject { ["scene"] = Save(run.Scene), ["landscape"] = Save(run.Landscape), ["persistent"] = Save(run.Persistent) };
            AtomicFile.WriteAllText(Path.Combine(partDir, part + ".json"), doc.ToString(Formatting.None));
            Merge(total.scene, run.Scene); Merge(total.land, run.Landscape); Merge(total.pers, run.Persistent);
        }
        bool Resume(string part)
        {
            string f = Path.Combine(partDir, part + ".json");
            if (!File.Exists(f)) return false;
            var doc = JObject.Parse(File.ReadAllText(f));
            Merge(total.scene, Load(doc["scene"])); Merge(total.land, Load(doc["landscape"])); Merge(total.pers, Load(doc["persistent"]));
            log?.Invoke($"material usage: {part}: saved before, taken from {f}");
            return true;
        }

        foreach (var (world, places) in worldPlaces.OrderBy(k => k.Key))
        {
            cancel.ThrowIfCancellationRequested();
            string persistentPart = "world_" + Leaf(world) + "_persistent";
            if (File.Exists(Path.Combine(partDir, persistentPart + ".json")) && Resume("world_" + Leaf(world))) { Resume(persistentPart); continue; }
            string ip = MapWorld.IndexPath(dataRoot, world);
            var w = File.Exists(ip) ? MapWorld.FromIndex(ip, gameVersion) : CellsByName(prov, world, log);
            string placeKey = string.Join(", ", places.OrderBy(x => x));
            var allCells = w.Cells.Where(c => !SkipGrids.Contains(c.Grid)).ToList();
            // the largest worlds in saved parts of PartCells cells: memory grows over a whole world, and a run the memory guard
            // stops goes on from the last saved part
            int partCells = File.Exists(ip) ? PartCells : PartCellsByName;
            int parts = allCells.Count > 2 * partCells ? (allCells.Count + partCells - 1) / partCells : 1;
            for (int part = 0; part < parts; part++)
            {
            string partName = "world_" + Leaf(world) + (parts > 1 ? $"_part{part + 1}of{parts}" : "");
            if (Resume(partName)) continue;
            Begin();
            var cells = allCells.Skip(part * partCells).Take(partCells).ToList();
            int th = allCells.Count > 20000 ? Math.Max(1, threads / 2) : threads;   // the largest worlds with fewer readers (memory)
            var t0 = sw.Elapsed;
            // small slices (at most 256 cells): each reader drops its package cache often, so memory stays flat
            Parallel.ForEach(Partitioner.Create(0, cells.Count, Math.Clamp(cells.Count / (threads * 8) + 1, 16, 256)),
                new ParallelOptions { MaxDegreeOfParallelism = th, CancellationToken = cancel },
                () => new Dictionary<string, Tally>[] { new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase) },
                (range, _, local) =>
                {
                    var P = new MapManifest.Packages(prov);
                    for (int i = range.Item1; i < range.Item2; i++)
                    {
                        cancel.ThrowIfCancellationRequested();
                        var cell = cells[i];
                        if (Trace) log?.Invoke($"material usage: cell {cell.Name} ({cell.Kind}, {cell.Package ?? cell.Container}), {(peakGb != null ? peakGb() : 0):F1} GB");
                        var c = new MapManifest.Ctx { P = P, Prov = prov };
                        try
                        {
                            if (cell.Kind == "level")
                            {
                                var exports = P.Load(cell.Package);
                                var level = P.Resolve(exports?.OfType<JObject>().FirstOrDefault(x => (string)x["Type"] == "World")?["PersistentLevel"]);
                                if (level == null) { Interlocked.Increment(ref run.Failed); P.Forget(cell.Package); continue; }
                                MapManifest.Level(c, cell.Package, level, FTransform.Identity);
                                foreach (var ud in level["Properties"]?["AssetUserData"] as JArray ?? new JArray())
                                    if (P.Resolve(ud) is { } cont && (string)cont["Type"] is "FastGeoContainer" or "SPFastGeoContainer") MapWorld.AddFastGeo(c, cont, cell.Package, cell.Name);
                                P.Forget(cell.Package);
                            }
                            else
                            {
                                var cont = P.Load(cell.Container)?.OfType<JObject>().FirstOrDefault(x => (string)x["Type"] is "FastGeoContainer" or "SPFastGeoContainer");
                                if (cont == null) { Interlocked.Increment(ref run.Failed); P.Forget(cell.Container); continue; }
                                MapWorld.AddFastGeo(c, cont, cell.Container, cell.Name);
                                P.Forget(cell.Container);
                            }
                            Count(run, c, placeKey, local[0], local[1]);
                            Interlocked.Increment(ref run.Cells);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception) { Interlocked.Increment(ref run.Failed); }
                    }
                    return local;
                },
                local => { lock (run) { Merge(run.Scene, local[0]); Merge(run.Landscape, local[1]); } });
            End(partName);
            FreeMemory();
            log?.Invoke($"material usage: {Leaf(world)}{(parts > 1 ? $" part {part + 1} of {parts}" : "")}: {cells.Count:N0} cells in {(sw.Elapsed - t0).TotalSeconds:F0} s ({run.Meshes.Count:N0} meshes, {run.Masters.Count:N0} materials so far" +
                        (peakGb != null ? $", peak {peakGb():F1} GB" : "") + ")");
            }
            // the persistent level (sky, sea, the always-loaded actors) last and saved on its own: its package is the largest read
            if (!Resume(persistentPart))
            {
                Begin();
                ReadLevel(run, world, placeKey, persistent: true, cancel);
                End(persistentPart);
                FreeMemory();
            }
        }

        // locations: every level they read, one location at a time, each saved (a run the memory guard stops goes on from the
        // next one). A location that was being read when a run stopped is marked; the next run skips it and lists it.
        var tooBig = new List<string>();
        if (only == null && !Resume("locations"))
        {
            var locs = all.Where(l => (string)l["group"] is "location" or "ui_scene" && (string)l["kind"] != "not_in_game_files")
                          .Select(l => (string)l["level"]).Where(l => l != null).Distinct(StringComparer.OrdinalIgnoreCase)
                          .OrderBy(l => l, StringComparer.OrdinalIgnoreCase).ToList();
            var byLevel = all.Where(l => (string)l["group"] is "location" or "ui_scene").GroupBy(l => (string)l["level"] ?? "", StringComparer.OrdinalIgnoreCase)
                             .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var t1 = sw.Elapsed;
            for (int li = 0; li < locs.Count; li++)
            {
                cancel.ThrowIfCancellationRequested();
                string lvl = locs[li], name = "location_" + Leaf(lvl), marker = Path.Combine(partDir, name + ".reading");
                if (Resume(name)) continue;
                if (File.Exists(marker)) { tooBig.Add(lvl); log?.Invoke($"material usage: {Leaf(lvl)}: skipped (a run stopped while reading it)"); continue; }
                var loc = byLevel[lvl];
                string place = ((string)loc["group"] == "ui_scene" ? "ui scene " : "location ") + ((string)loc["title"] ?? Leaf(lvl));
                File.WriteAllText(marker, "");
                Begin();
                try
                {
                    var levels = MapManifest.ListLevels(prov, lvl);
                    var paths = levels.OfType<JObject>().Where(l => (bool?)l["exists"] == true).Select(l => (string)l["path"]).ToList();
                    Parallel.ForEach(paths, new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = cancel },
                                     path => ReadLevel(run, path, place, persistent: false, cancel));
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { Interlocked.Increment(ref run.Failed); }
                End(name);
                File.Delete(marker);
                GC.Collect(); GC.WaitForPendingFinalizers();
                if (Trace || li % 20 == 0)
                    log?.Invoke($"material usage: location {li + 1} of {locs.Count} ({Leaf(lvl)}) at {(sw.Elapsed - t1).TotalSeconds:F0} s" +
                                (peakGb != null ? $", peak {peakGb():F1} GB" : ""));
            }
            log?.Invoke($"material usage: {locs.Count} locations in {(sw.Elapsed - t1).TotalSeconds:F0} s" + (tooBig.Count > 0 ? $", {tooBig.Count} skipped" : ""));
        }
        run.Scene = total.scene; run.Landscape = total.land; run.Persistent = total.pers;

        // the report
        JArray Rank(Dictionary<string, Tally> d, Func<Tally, long> key) => new(d.OrderByDescending(k => key(k.Value)).ThenBy(k => k.Key).Select(k => new JObject
        {
            ["master"] = k.Key, ["placements"] = k.Value.Placements, ["placements_without_foliage"] = k.Value.PlacementsNoFoliage,
            ["foliage_instances"] = k.Value.FoliageInstances, ["components"] = k.Value.Components, ["fastgeo"] = k.Value.FastGeo, ["instances"] = k.Value.Instances,
            ["material_instances"] = k.Value.Mis.Count, ["bounds_area_m2"] = Math.Round(k.Value.AreaM2),
            ["places"] = new JArray(k.Value.Places.OrderBy(x => x)),
        }));
        bool Engine(string m) => m.StartsWith("Engine/", StringComparison.OrdinalIgnoreCase) || EnginePlaceholders.Any(e => m.EndsWith("/" + e, StringComparison.OrdinalIgnoreCase));
        var scene = run.Scene.Where(k => !Engine(k.Key)).ToDictionary(k => k.Key, k => k.Value);
        var engine = run.Scene.Concat(run.Persistent).Where(k => Engine(k.Key)).GroupBy(k => k.Key).ToDictionary(g => g.Key, g => { var t = new Tally(); foreach (var x in g) t.Add(x.Value); return t; });
        var doc = new JObject
        {
            ["format"] = "wuwa.material_usage", ["version"] = 1, ["game_version"] = gameVersion, ["tool"] = "wuwa_extract",
            ["locations_skipped"] = new JArray(tooBig),   // each stopped a run (memory limit) while it was read
            ["generated"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
            ["seconds"] = Math.Round(sw.Elapsed.TotalSeconds), ["peak_memory_gb"] = peakGb != null ? Math.Round(peakGb(), 1) : null,
            ["scope"] = new JObject
            {
                ["worlds"] = new JArray(worldPlaces.Keys.OrderBy(x => x)), ["cells_read"] = run.Cells, ["levels_read"] = run.Levels, ["failed"] = run.Failed,
                ["meshes"] = run.Meshes.Count, ["materials"] = run.Masters.Count, ["masters"] = run.Scene.Count,
                ["notes"] = "placements count per material slot (a mesh with 3 slots placed once adds 1 to each of its 3 masters' counts); instances count one each; " +
                            "foliage = instance lists of foliage components / InstancedFoliageActor; bounds_area_m2 = the sum of each placement's top-down bounds " +
                            "area (mesh bounds x scale), a rough screen-cover measure that ignores overlap and height; every data layer is included",
            },
            ["masters"] = Rank(scene, t => t.Placements),
            ["masters_without_foliage"] = new JArray(scene.OrderByDescending(k => k.Value.PlacementsNoFoliage).Select(k => k.Key)),
            ["landscape"] = Rank(run.Landscape, t => t.Placements),
            ["sky_and_sea"] = Rank(run.Persistent.Where(k => !Engine(k.Key)).ToDictionary(k => k.Key, k => k.Value), t => t.Placements),
            ["engine_placeholders"] = Rank(engine, t => t.Placements),
        };
        string path = Path.Combine(outRoot, "Client", "Content", "Aki", "Map", "WW_MaterialUsage.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        AtomicFile.WriteAllText(path, doc.ToString(Formatting.Indented));
        log?.Invoke($"material usage: {run.Cells:N0} cells, {run.Levels:N0} location levels, {run.Failed} failed, {run.Scene.Count:N0} masters -> {path} ({sw.Elapsed.TotalSeconds:F0} s)");
        return path;
    }

    /// <summary>A world's cells from the file names in its _Generated_ folder, without reading the world's own package (as JSON
    /// it can need gigabytes). A name is WP_&lt;grid&gt; and a 25-character id (containers have a _ between them).</summary>
    static MapWorld.World CellsByName(IFileProvider prov, string world, Action<string> log)
    {
        var w = new MapWorld.World { Package = world };
        int large = 0;
        string folder = world + "/_Generated_/";
        foreach (var file in prov.Files.Keys.Where(k => k.StartsWith(folder, StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase)
                                 .OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            string ext = Path.GetExtension(file).ToLowerInvariant();
            if (ext is not (".umap" or ".uasset")) continue;
            string pkg = file.Substring(0, file.Length - ext.Length), name = Leaf(pkg);
            string grid = name.StartsWith("WP_") && name.Length > 28 ? name.Substring(3, name.Length - 28).TrimEnd('_') : "";
            if (SkipGrids.Contains(grid)) continue;
            // a very large package needs gigabytes as JSON: left out and named in the log
            long size = (prov.TryGetGameFile(file, out var head) ? head.Size : 0) + (prov.TryGetGameFile(pkg + ".uexp", out var body) ? body.Size : 0);
            if (size > LargestCell) { large++; log?.Invoke($"material usage: {name} ({ext.Substring(1)}, {size / 1048576.0:F0} MB) is too large, left out"); continue; }
            w.Cells.Add(ext == ".umap"
                ? new MapWorld.Cell { Name = name, Kind = "level", Grid = grid, Package = pkg, DataLayers = Array.Empty<string>() }
                : new MapWorld.Cell { Name = name, Kind = "fastgeo", Grid = grid, Container = pkg, DataLayers = Array.Empty<string>() });
        }
        // the containers first: they hold most of the scene's meshes and are read quickly
        var ordered = w.Cells.OrderBy(c => c.Kind == "fastgeo" ? 0 : 1).ToList();
        w.Cells.Clear(); w.Cells.AddRange(ordered);
        if (w.Cells.Count == 0) throw new InvalidOperationException(world + ": no cells in a _Generated_ folder (not a World Partition world?)");
        log?.Invoke($"material usage: {Leaf(world)}: {w.Cells.Count(c => c.Kind == "level"):N0} level cells and {w.Cells.Count(c => c.Kind == "fastgeo"):N0} containers by their file names, {large} left out as too large");
        return w;
    }

    static void FreeMemory()
    {
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);
        GC.WaitForPendingFinalizers();
    }

    /// <summary>A whole level (a persistent level or a location's level): its actors and FastGeo.</summary>
    static void ReadLevel(Run run, string pkg, string place, bool persistent, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var P = new MapManifest.Packages(run.Prov);
        var c = new MapManifest.Ctx { P = P, Prov = run.Prov };
        try
        {
            var exports = P.Load(pkg);
            var level = P.Resolve(exports?.OfType<JObject>().FirstOrDefault(x => (string)x["Type"] == "World")?["PersistentLevel"]);
            if (level == null) { Interlocked.Increment(ref run.Failed); return; }
            MapManifest.Level(c, pkg, level, FTransform.Identity);
            foreach (var ud in level["Properties"]?["AssetUserData"] as JArray ?? new JArray())
                if (P.Resolve(ud) is { } cont && (string)cont["Type"] is "FastGeoContainer" or "SPFastGeoContainer") MapWorld.AddFastGeo(c, cont, pkg, Leaf(pkg));
            var scene = new Dictionary<string, Tally>(StringComparer.OrdinalIgnoreCase); var land = new Dictionary<string, Tally>(StringComparer.OrdinalIgnoreCase);
            Count(run, c, place, scene, land);
            lock (run) { Merge(persistent ? run.Persistent : run.Scene, scene); Merge(run.Landscape, land); if (!persistent) run.Levels++; }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { Interlocked.Increment(ref run.Failed); }
        finally { P.Forget(pkg); }
    }

    static JObject Save(Dictionary<string, Tally> d) => new(d.Select(k => new JProperty(k.Key, new JArray(
        k.Value.Placements, k.Value.PlacementsNoFoliage, k.Value.FoliageInstances, k.Value.Components, k.Value.FastGeo, k.Value.Instances,
        Math.Round(k.Value.AreaM2, 1), new JArray(k.Value.Mis), new JArray(k.Value.Places)))));

    static Dictionary<string, Tally> Load(JToken t)
    {
        var d = new Dictionary<string, Tally>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in (t as JObject ?? new JObject()).Properties())
        {
            var a = (JArray)p.Value;
            var x = new Tally { Placements = (long)a[0], PlacementsNoFoliage = (long)a[1], FoliageInstances = (long)a[2], Components = (long)a[3],
                                FastGeo = (long)a[4], Instances = (long)a[5], AreaM2 = (double)a[6] };
            foreach (var m in (JArray)a[7]) x.Mis.Add((string)m);
            foreach (var m in (JArray)a[8]) x.Places.Add((string)m);
            d[p.Name] = x;
        }
        return d;
    }

    static void Merge(Dictionary<string, Tally> into, Dictionary<string, Tally> from)
    {
        foreach (var (k, v) in from) { if (!into.TryGetValue(k, out var t)) into[k] = t = new Tally(); t.Add(v); }
        from.Clear();
    }

    /// <summary>Every placement of a read level / cell into the tallies.</summary>
    static void Count(Run run, MapManifest.Ctx c, string place, Dictionary<string, Tally> scene, Dictionary<string, Tally> land)
    {
        string MatPath(JToken m) => m switch
        {
            null => null,
            JValue { Type: JTokenType.Integer } v => (string)c.Materials[(int)v]["package"],
            JObject d => (string)d["parent"],
            _ => null,
        };
        void Place(JToken meshIdx, JArray overrides, long count, bool foliage, string kind, IEnumerable<double> scaleXY)
        {
            if (meshIdx?.Type != JTokenType.Integer || count <= 0) return;
            string mesh = (string)c.Meshes[(int)meshIdx]["package"];
            var (slots, area) = MeshInfo(run, mesh);
            double a = area * scaleXY.Sum() / 1e4;   // cm² -> m²
            int n = Math.Max(slots.Length, overrides?.Count ?? 0);
            for (int i = 0; i < n; i++)
            {
                string mat = (overrides != null && i < overrides.Count ? MatPath(overrides[i]) : null) ?? (i < slots.Length ? slots[i] : null);
                if (mat == null || !mat.Contains('/')) continue;   // a dynamic material without a known parent
                string master = Master(run, mat);
                if (!scene.TryGetValue(master, out var t)) scene[master] = t = new Tally();
                t.Placements += count; if (!foliage) t.PlacementsNoFoliage += count; else t.FoliageInstances += count;
                if (kind == "component") t.Components += count; else if (kind == "fastgeo") t.FastGeo += count; else t.Instances += count;
                t.AreaM2 += a;
                if (!string.Equals(mat, master, StringComparison.OrdinalIgnoreCase)) t.Mis.Add(mat);
                t.Places.Add(place);
            }
        }
        static double SXY(JToken tr) => tr?["scale"] is JArray s && s.Count >= 2 ? Math.Abs((double)s[0] * (double)s[1]) : 1.0;
        foreach (var e in c.Components.OfType<JObject>())
            Place(e["mesh"], e["override_materials"] as JArray, 1, false, "component", new[] { SXY(e["world"]) });
        foreach (var e in c.FastGeo.OfType<JObject>())
            Place(e["mesh"], e["override_materials"] as JArray, 1, false, "fastgeo", new[] { SXY(e["world"]) });
        foreach (var e in c.Instances.OfType<JObject>())
        {
            bool foliage = (string)e["type"] == "FoliageInstancedStaticMeshComponent" || (string)e["actor_class"] == "InstancedFoliageActor";
            var tr = e["transforms"] as JArray;
            long n = MapManifest.Ctx.InstanceCount(e);
            Place(e["mesh"], e["override_materials"] as JArray, n, foliage, "instance", tr != null ? tr.Select(SXY) : Enumerable.Repeat(1.0, (int)Math.Min(n, int.MaxValue)));
        }
        foreach (var e in c.Landscape.OfType<JObject>())
        {
            string mat = MatPath((e["materials_per_lod"] as JArray)?.FirstOrDefault());
            if (mat == null || !mat.Contains('/')) continue;   // a dynamic material without a known parent
            string master = Master(run, mat);
            if (!land.TryGetValue(master, out var t)) land[master] = t = new Tally();
            t.Placements++; t.Components++; t.PlacementsNoFoliage++; t.Places.Add(place);
            if (!string.Equals(mat, master, StringComparison.OrdinalIgnoreCase)) t.Mis.Add(mat);
        }
    }

    /// <summary>Repairs the landscape ranking of a finished report: each landscape entry named a level (its components' material
    /// instances live inside the level), so the level's landscape components are read again and each is counted under the
    /// root of its material's Parent chain. Only the levels in the landscape list are read.</summary>
    public static string FixLandscape(IFileProvider prov, string reportPath, int threads, Action<string> log = null, CancellationToken cancel = default)
    {
        var doc = JObject.Parse(File.ReadAllText(reportPath));
        var old = (doc["landscape"] as JArray ?? new JArray()).OfType<JObject>().ToList();
        var run = new Run { Prov = prov };
        var land = new Dictionary<string, Tally>(StringComparer.OrdinalIgnoreCase);
        int unresolved = 0, done = 0;
        Parallel.ForEach(old, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, threads), CancellationToken = cancel }, e =>
        {
            string pkg = (string)e["master"];
            var places = (e["places"] as JArray ?? new JArray()).Select(x => (string)x).ToList();
            var local = new Dictionary<string, Tally>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var P = new MapManifest.Packages(prov);
                var exports = P.Load(pkg);
                foreach (var comp in exports?.OfType<JObject>().Where(x => (string)x["Type"] == "LandscapeComponent") ?? Enumerable.Empty<JObject>())
                {
                    // the component's instance, then its parents while they sit in the same level, to the first one outside it
                    var mic = P.Resolve((comp["Properties"]?["MaterialInstances"] as JArray)?.FirstOrDefault());
                    string parent = null;
                    for (int depth = 0; mic != null && depth < 8; depth++)
                    {
                        var pref = mic["Properties"]?["Parent"];
                        string pp = MapManifest.PackageOf(pref) is { } x ? MapManifest.StripIndex(x) : null;
                        if (pp == null) break;
                        if (!string.Equals(pp, pkg, StringComparison.OrdinalIgnoreCase)) { parent = pp; break; }
                        mic = P.Resolve(pref);
                    }
                    if (parent == null) continue;
                    string master = Master(run, parent);
                    if (!local.TryGetValue(master, out var t)) local[master] = t = new Tally();
                    t.Placements++; t.Components++; t.PlacementsNoFoliage++; t.Places.UnionWith(places);
                    if (!string.Equals(parent, master, StringComparison.OrdinalIgnoreCase)) t.Mis.Add(parent);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { }
            lock (land)
            {
                if (local.Count == 0) { unresolved++; var t = new Tally { Placements = (long)e["placements"], Components = (long)e["placements"], PlacementsNoFoliage = (long)e["placements"] }; t.Places.UnionWith(places); Merge(land, new() { ["(not read) " + pkg] = t }); }
                else Merge(land, local);
                if (++done % 500 == 0) log?.Invoke($"landscape: {done} / {old.Count} levels");
            }
        });
        doc["landscape"] = new JArray(land.OrderByDescending(k => k.Value.Placements).ThenBy(k => k.Key).Select(k => new JObject
        {
            ["master"] = k.Key, ["components"] = k.Value.Components, ["material_instances"] = k.Value.Mis.Count,
            ["places"] = new JArray(k.Value.Places.OrderBy(x => x)),
        }));
        doc["landscape_note"] = "per landscape component, the root of its landscape material instance's Parent chain; a level shared by several locations is counted once" +
                                (unresolved > 0 ? $"; {unresolved} levels could not be read again and keep their level name" : "");
        AtomicFile.WriteAllText(reportPath, doc.ToString(Formatting.Indented));
        return $"landscape: {old.Count} levels read again, {land.Count} masters, {unresolved} not read";
    }

    /// <summary>A static mesh's material slots and its top-down bounds area (cm²), read once.</summary>
    static (string[] slots, double area) MeshInfo(Run run, string mesh) => run.Meshes.GetOrAdd(mesh, m =>
    {
        try
        {
            if (run.Prov.TryLoadPackageObject<UStaticMesh>(m + "." + Leaf(m), out var sm))
            {
                var slots = sm.StaticMaterials?.Select(x => x.MaterialInterface?.ResolvedObject is { } ro ? Pkg(ro.GetPathName()) : null).ToArray() ?? Array.Empty<string>();
                var b = sm.RenderData?.Bounds;
                double area = b != null ? 4.0 * b.BoxExtent.X * b.BoxExtent.Y : 0;
                return (slots, area);
            }
        }
        catch (Exception) { }
        return (Array.Empty<string>(), 0);
    });

    /// <summary>The root of a material's Parent chain (the master), read once per material.</summary>
    static string Master(Run run, string mat) => run.Masters.GetOrAdd(mat, m =>
    {
        string cur = m;
        for (int depth = 0; depth < 24; depth++)
        {
            try
            {
                if (!run.Prov.TryLoadPackageObject<UMaterialInterface>(cur + "." + Leaf(cur), out var mi)) return cur;
                if (mi is UMaterialInstance inst && inst.Parent?.ResolvedObject is { } parent && Pkg(parent.GetPathName()) is { } pp && !string.Equals(pp, cur, StringComparison.OrdinalIgnoreCase))
                {
                    if (run.Masters.TryGetValue(pp, out var known)) return known;
                    cur = pp; continue;
                }
                return cur;
            }
            catch (Exception) { return cur; }
        }
        return cur;
    });

    static string Pkg(string objectPath)
    {
        if (objectPath == null) return null;
        string p = Rules.Normalize(objectPath, out _) ?? objectPath;
        int dot = p.LastIndexOf('.'); if (dot > p.LastIndexOf('/')) p = p.Substring(0, dot);
        return p;
    }

    static string Leaf(string p) => p == null ? null : p.Substring(p.LastIndexOf('/') + 1);
}
