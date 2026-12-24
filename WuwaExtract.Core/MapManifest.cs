using System.Diagnostics;
using System.Text;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Assets.Exports.Animation;
using CUE4Parse.UE4.Assets.Exports.SkeletalMesh;
using CUE4Parse.UE4.Assets.Exports.StaticMesh;
using CUE4Parse.UE4.Objects.Core.Math;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>WW_Map_&lt;root level&gt;.json (format wuwa.map, version 1): what the add-on needs to rebuild
/// a map piece. The root level and its streaming levels are walked recursively, each level once. Every mesh placement, light,
/// decal, environment setting and effect actor is listed with its WORLD transform (attach parents and LevelTransform applied;
/// the local transform and parent id beside it). Units cm, UE axes, rotations as quaternions (x, y, z, w).
///
/// The level packages are read as the JSON export writes them, in memory. A property missing on an instance is taken from its
/// archetype chain (the "Template" of a cooked component: the blueprint class's _GEN_VARIABLE template or a CDO subobject),
/// which is how blueprint class defaults (a mesh, a light setting) are resolved. The meshes (.uemodel), their materials
/// (package JSON with the Parent chain) and textures are exported through ChainExtractor, files already present skipped.
/// No console I/O.</summary>
public static class MapManifest
{
    public const string Format = "wuwa.map";
    public const int Version = 1;

    /// <summary>What this exporter writes beyond the first version-1 manifests, by name; written in every manifest as
    /// "features". A feature listed here whose block is absent from a manifest did not apply to it (no landscape, no
    /// height-map settings, no texture cap ...). An added feature never changes the meaning of an existing field.</summary>
    public static readonly string[] Features =
    {
        "material_slots",      // landscape[]: material_slots, landscape / hole materials, mesh holes
        "instance_value",      // instances[]: the per-instance value of the packed foliage lists
        "texture_files",       // textures[]: the file used per texture (_max<N>), exr_json, layer_files
        "height_map",          // environment.height_map
        "instance_shadow_cull", // instances[]: cast_shadow, cast_shadow_cinematic, cast_far_shadow, render_in_main_pass, shadow_lod, cull_*_cm, kuro_cull_type, tags, foliage_type, density_lod
        "engine",              // engine: the game's shadow, LOD and foliage cull settings for the Windows PC (default and highest preset)
        "colour_map",          // environment.colour_map: the landscape colour map tiles near the box, exported with the chunk
        "sky_setting",         // character_lighting.weathers{}: sky_setting
        "sun_setting",         // weathers{}: sun_setting; time_of_day: sun_setting, main_direction_light_update_threshold; character_lighting: tod_sun_setting
        "interior_options",    // interiors: lods / max_texture honoured, time_of_day and height_map written
        "inner_objects",       // meshes[] / materials[] / textures[]: "object" for one stored inside another package (HLOD cells); files under <package>/<object>
        "mesh_errors",         // a mesh that could not be read or written is listed in errors[]
        "override_vertex_colors", // components[]: override_vertex_colors (the placement's own vertex colours per LOD) in the vertex_colors file
    };

    public sealed record Options(IReadOnlyCollection<string> Levels = null, bool NoAssets = false, string Name = null,   // Name: WW_Map_<root>_<Name>.json
                                 bool AllLods = false, int MaxTexture = 0);   // as for the world chunks: every LOD file, textures capped (_max<N>)

    public sealed class Result
    {
        public string Path;
        public double Seconds;
        public long Bytes;
        public int Levels, Actors, Components, Instances, Lights, Decals, Effects, Environment, Meshes, Materials;
        public readonly Dictionary<string, (int Fresh, int Present)> Assets = new();
        public readonly List<string> Errors = new();
        public readonly List<string> Limits = new();
        public JObject Counts;
    }

    // ------------------------------------------------------------------ package JSON in memory

    internal sealed class Packages
    {
        readonly IFileProvider prov;
        readonly Dictionary<string, JArray> cache = new(StringComparer.OrdinalIgnoreCase);
        public Packages(IFileProvider prov) => this.prov = prov;
        /// <summary>Drop a package from the cache (a world chunk reads ~1,000 cells, each once).</summary>
        public void Forget(string pkg) { if (pkg != null) cache.Remove(pkg); }

        public JArray Load(string pkg)
        {
            if (pkg == null) return null;
            if (cache.TryGetValue(pkg, out var a)) return a;
            return cache[pkg] = Read(prov, pkg);
        }

        /// <summary>Packages that are in the game files but threw while being read (package: error), since the last Clear: the
        /// map export reports them as errors, so a reader broken by a game update cannot pass as an empty cell. Any thread.</summary>
        public static readonly System.Collections.Concurrent.ConcurrentQueue<string> ReadErrors = new();
        public static void ClearReadErrors() { while (ReadErrors.TryDequeue(out _)) { } }

        /// <summary>A package's exports as JSON (null when it is not in the game files or does not load: the second case is
        /// recorded in ReadErrors); no cache, any thread.</summary>
        public static JArray Read(IFileProvider prov, string pkg)
        {
            if (pkg == null) return null;
            try
            {
                if (!(prov.TryGetGameFile(pkg, out var gf) || prov.TryGetGameFile(pkg + ".umap", out gf) || prov.TryGetGameFile(pkg + ".uasset", out gf)))
                    return null;
                long t0 = MapTiming.Now();
                var exports = prov.LoadPackage(gf).GetExports().ToList();
                MapTiming.Add("package: read", t0); long t1 = MapTiming.Now();
                string text = JsonConvert.SerializeObject(exports);
                MapTiming.Add("package: to JSON", t1); t1 = MapTiming.Now();
                var arr = JArray.Parse(text);
                AddOverrideColors(exports, arr);
                MapTiming.Add("package: parse JSON", t1);
                MapTiming.Slow(pkg, t0, exports.Count, text.Length);
                return arr;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { ReadErrors.Enqueue($"{pkg}: {e.GetType().Name}: {e.Message.Split('\n')[0]}"); return null; }
        }

        /// <summary>A package's exports of some types only, each as JSON; the others are null, so indexes stay valid. Export by
        /// export, for packages that need gigabytes as one JSON text (a large world's own package). Into the cache.</summary>
        public JArray LoadTypes(string pkg, Func<string, bool> keep)
        {
            if (pkg == null) return null;
            if (cache.TryGetValue(pkg, out var known)) return known;
            if (!(prov.TryGetGameFile(pkg, out var gf) || prov.TryGetGameFile(pkg + ".umap", out gf) || prov.TryGetGameFile(pkg + ".uasset", out gf)))
                return null;
            var package = prov.LoadPackage(gf);
            var arr = new JArray();
            for (int i = 0; i < package.ExportsLazy.Length; i++)
            {
                string type = package.ResolvePackageIndex(new CUE4Parse.UE4.Objects.UObject.FPackageIndex(package, i + 1))?.Class?.Name.Text;
                arr.Add(type != null && !keep(type) ? JValue.CreateNull() : JToken.Parse(JsonConvert.SerializeObject(package.ExportsLazy[i].Value)));
            }
            return cache[pkg] = arr;
        }

        /// <summary>A static mesh component's per-placement vertex colours (LODData[n].OverrideVertexColors, written by the
        /// component's own serializer; CUE4Parse's JSON keeps only their count): added to the JSON of each LOD that has them as
        /// "RGBA8", base64 of 4 bytes a vertex in R, G, B, A order, in the mesh LOD's vertex order.</summary>
        static void AddOverrideColors(List<CUE4Parse.UE4.Assets.Exports.UObject> exports, JArray arr)
        {
            for (int i = 0; i < exports.Count && i < arr.Count; i++)
            {
                if (exports[i] is not CUE4Parse.UE4.Assets.Exports.Component.StaticMesh.UStaticMeshComponent { LODData: { Length: > 0 } lods }) continue;
                if (arr[i]?["LODData"] is not JArray jl) continue;
                for (int l = 0; l < lods.Length && l < jl.Count; l++)
                {
                    var data = lods[l]?.OverrideVertexColors?.Data;
                    if (data is not { Length: > 0 } || jl[l]?["OverrideVertexColors"] is not JObject jo) continue;
                    var b = new byte[data.Length * 4];
                    for (int v = 0; v < data.Length; v++) { b[v * 4] = data[v].R; b[v * 4 + 1] = data[v].G; b[v * 4 + 2] = data[v].B; b[v * 4 + 3] = data[v].A; }
                    jo["RGBA8"] = Convert.ToBase64String(b);
                }
            }
        }

        /// <summary>Puts a package read ahead (Read) into the cache, unless it is there already.</summary>
        public void Put(string pkg, JArray a) { if (pkg != null) cache.TryAdd(pkg, a); }

        /// <summary>{ObjectName, ObjectPath: "pkg.N"} -> the export (N = its index in the package's export array).</summary>
        public JObject Resolve(JToken reference)
        {
            if (reference is not JObject r || (string)r["ObjectPath"] is not { } path) return null;
            int dot = path.LastIndexOf('.');
            if (dot < 0 || !int.TryParse(path.Substring(dot + 1), out int n)) return null;
            var arr = Load(path.Substring(0, dot));
            return arr != null && n >= 0 && n < arr.Count ? arr[n] as JObject : null;
        }
    }

    /// <summary>"pkg.N" / "/Game/x/y.y" -> "Client/Content/Aki/x/y"</summary>
    internal static string PackageOf(JToken reference)
    {
        string p = (string)reference?["ObjectPath"] ?? (string)reference?["AssetPathName"];
        if (string.IsNullOrEmpty(p) || p == "None") return null;
        return Rules.Normalize(p, out _) ?? p;
    }

    static string Leaf(string pkg) => pkg.Substring(pkg.LastIndexOf('/') + 1);

    // ------------------------------------------------------------------ the walk

    internal sealed class Ctx
    {
        public Packages P;
        public IFileProvider Prov;
        public readonly JArray Landscape = new();
        public readonly JArray Animated = new();
        public readonly SortedSet<string> Animations = new(StringComparer.OrdinalIgnoreCase);
        public readonly JArray Levels = new(), Meshes = new(), Materials = new(), Actors = new(), Components = new(), Instances = new(),
                               FastGeo = new(), Lights = new(), Decals = new(), Effects = new();
        public readonly JObject Environment = new()
        {
            ["post_process_volumes"] = new JArray(), ["components"] = new JArray(), ["reflection_captures"] = new JArray(), ["sky_actors"] = new JArray(),
        };
        public readonly Dictionary<string, int> MeshIndex = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, int> MaterialIndex = new(StringComparer.OrdinalIgnoreCase);
        public readonly SortedDictionary<string, (int n, string why, List<string> examples)> Skipped = new(StringComparer.Ordinal);
        public readonly Dictionary<JObject, FTransform> World = new(ReferenceEqualityComparer.Instance);
        public readonly Dictionary<JObject, string> Ids = new(ReferenceEqualityComparer.Instance);
        public int Absolute, Sockets, SocketsResolved;
        public readonly List<string> InstanceErrors = new(); // ISM components whose instance list could not be read
        /// <summary>The lighter path for large chunks: instance lists already written as compact JSON text, referred to from
        /// the entries by a marker value (null = off; interiors keep their lists as objects).</summary>
        public List<string> Spill;
        // chunk options; the defaults change nothing
        public string FoliageMode;                // null / "all": every instance; "thin" (1 in FoliageN by instance index); "near" (within FoliageRadius of FoliageCentre in X / Y); "none"
        public int FoliageN = 1;
        public double FoliageRadius;
        public double[] FoliageCentre;
        /// <summary>Set while a cell far larger than the section is walked: is a thing at (x, y), reaching this far around it, close
        /// enough to keep. Null: everything of the cell is kept.</summary>
        public Func<double, double, double, bool> KeepAt;
        public int CutAway;                       // things of such cells that were too far away
        public int FoliageKept, FoliageTotal, FoliageListsDropped;
        public bool AllLods;                      // meshes with every LOD file
        public int MaxTexture;                    // textures capped to this size (own _max<N> files)
        public JArray RuntimeMeshes;              // mesh components whose mesh is set at runtime (placeholders); null = not collected
        public JArray Textures;                   // with a texture cap: package -> file used
        public readonly List<string> ExtraPackages = new();   // data assets whose package JSON goes with the assets (time of day, weather)
        public JObject Engine;                    // the game's shadow, LOD and foliage cull settings (MapEngine)
        public readonly List<string> ExtraTextures = new();   // textures exported with the assets on their own (colour map tiles)
        public const string SpillMark = "\u0001spill:";
        /// <summary>Replaces an entry's list by a marker and keeps the list as compact JSON text.</summary>
        public JValue SpillOut(JToken list)
        {
            Spill.Add(list.ToString(Formatting.None));
            return new JValue(SpillMark + (Spill.Count - 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        /// <summary>The number of instances of an instance-list entry (kept or spilled).</summary>
        public static int InstanceCount(JToken e) => (e["transforms"] as JArray)?.Count ?? (int?)e["instance_count"] ?? 0;
        public readonly Dictionary<JObject, bool> SocketResolved = new(ReferenceEqualityComparer.Instance);

        public void Skip(string type, string why, string example)
        {
            Skipped.TryGetValue(type, out var s);
            var ex = s.examples ?? new List<string>();
            if (ex.Count < 5) ex.Add(example);
            Skipped[type] = (s.n + 1, why, ex);
        }
    }

    /// <summary>The levels an interior export would read (root first, then breadth first through StreamingLevels): path, name,
    /// streaming kind, the level that references it. Nothing else is read.</summary>
    public static JArray ListLevels(IFileProvider prov, string rootLevel)
    {
        var P = new Packages(prov);
        string root = Rules.Normalize(rootLevel, out _) ?? rootLevel.Trim('/');
        if (root.EndsWith(".umap", StringComparison.OrdinalIgnoreCase)) root = root.Substring(0, root.Length - 5);
        var list = new JArray();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<(string pkg, string kind, string from)>();
        queue.Enqueue((root, "root", null));
        while (queue.Count > 0)
        {
            var (pkg, kind, from) = queue.Dequeue();
            if (!seen.Add(pkg)) continue;
            var exports = P.Load(pkg);
            // size hints for the panel: the package's size in the game files, its object count and the distinct static meshes it places
            long bytes = prov.TryGetGameFile(pkg + ".umap", out var lgf) ? lgf.Size : 0;
            var meshes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var o in exports?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
                if (o["Properties"]?["StaticMesh"] is JToken sm && PackageOf(sm) is { } mp) meshes.Add(mp);
            list.Add(new JObject { ["path"] = pkg, ["name"] = Leaf(pkg), ["streaming"] = kind, ["referenced_by"] = from, ["exists"] = exports != null,
                                   ["bytes"] = bytes, ["objects"] = exports?.Count ?? 0, ["meshes"] = meshes.Count });
            var world = exports?.OfType<JObject>().FirstOrDefault(o => (string)o["Type"] == "World");
            foreach (var sref in world?["StreamingLevels"] as JArray ?? new JArray())
            {
                var s = P.Resolve(sref);
                string sub = s == null ? null : PackageOf(s["Properties"]?["WorldAsset"]);
                if (sub == null) continue;
                int dot = sub.LastIndexOf('.'); if (dot > sub.LastIndexOf('/')) sub = sub.Substring(0, dot);
                string k = (string)s["Type"] switch
                {
                    "LevelStreamingAlwaysLoaded" or "LevelStreamingPersistent" => "always_loaded",
                    "LevelStreamingDynamic" or "LevelStreamingKismet" => "dynamic",
                    var t => t,
                };
                queue.Enqueue((sub, k, pkg));
            }
            P.Forget(pkg);
        }
        return list;
    }

    public static Result Run(IFileProvider prov, string exportRoot, string rootLevel, Options opt, string gameVersion,
                             Action<string> log = null, CancellationToken cancel = default)
    {
        opt ??= new Options();
        var sw = Stopwatch.StartNew();
        var r = new Result();
        Packages.ClearReadErrors();
        var c = new Ctx { P = new Packages(prov), Prov = prov, AllLods = opt.AllLods, MaxTexture = opt.MaxTexture };
        string root = Rules.Normalize(rootLevel, out _) ?? rootLevel.Trim('/');
        if (root.EndsWith(".umap", StringComparison.OrdinalIgnoreCase)) root = root.Substring(0, root.Length - 5);

        using var imports = new ImportCache();   // the levels refer to the same meshes, materials and blueprints
        // levels: breadth first from the root, each once (a level reached twice lists every level that references it)
        var queue = new Queue<(string pkg, string streaming, FTransform levelTransform, string from)>();
        queue.Enqueue((root, "root", FTransform.Identity, null));
        var byPkg = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
        var order = new List<(string pkg, JObject level, FTransform t)>();
        while (queue.Count > 0)
        {
            cancel.ThrowIfCancellationRequested();
            var (pkg, streaming, lt, from) = queue.Dequeue();
            if (byPkg.TryGetValue(pkg, out var seen))
            {
                if (from != null) ((JArray)seen["referenced_by"]).Add(from);
                continue;
            }
            var exports = c.P.Load(pkg);
            var entry = new JObject
            {
                ["path"] = pkg, ["streaming"] = streaming, ["level_transform"] = T(lt),
                ["referenced_by"] = from == null ? new JArray() : new JArray(from),
            };
            byPkg[pkg] = entry;
            c.Levels.Add(entry);
            if (exports == null) { entry["error"] = "not in the game files"; r.Errors.Add(pkg + ": not in the game files"); continue; }
            var world = exports.OfType<JObject>().FirstOrDefault(o => (string)o["Type"] == "World");
            var level = c.P.Resolve(world?["PersistentLevel"]);
            if (level == null) { entry["error"] = "no World / PersistentLevel"; r.Errors.Add(pkg + ": no World / PersistentLevel"); continue; }
            bool wanted = opt.Levels == null || opt.Levels.Count == 0 || pkg == root ||
                          opt.Levels.Any(n => string.Equals(n, Leaf(pkg), StringComparison.OrdinalIgnoreCase) || string.Equals(n, pkg, StringComparison.OrdinalIgnoreCase));
            entry["included"] = wanted;
            if (wanted) order.Add((pkg, level, lt));
            foreach (var sref in world["StreamingLevels"] as JArray ?? new JArray())
            {
                var s = c.P.Resolve(sref);
                if (s == null) continue;
                string sub = PackageOf(s["Properties"]?["WorldAsset"]);
                if (sub == null) continue;
                int dot = sub.LastIndexOf('.'); if (dot > sub.LastIndexOf('/')) sub = sub.Substring(0, dot);
                var subT = s["Properties"]?["LevelTransform"] is JObject ltj ? FromJson(ltj) * lt : lt;
                string kind = (string)s["Type"] switch
                {
                    "LevelStreamingAlwaysLoaded" or "LevelStreamingPersistent" => "always_loaded",
                    "LevelStreamingDynamic" or "LevelStreamingKismet" => "dynamic",
                    var t => t,
                };
                queue.Enqueue((sub, kind, subT, pkg));
            }
        }

        var globalGi = new List<JObject>();
        var heightMaps = new JArray();
        var colourMaps = new JArray();
        foreach (var (pkg, level, lt) in order)
        {
            cancel.ThrowIfCancellationRequested();
            try
            {
                Level(c, pkg, level, lt);
                // BP_GlobalGI (time of day) and its height-map component, as the world chunks read them from their persistent levels
                var exports = c.P.Load(pkg) ?? new JArray();
                foreach (var o in exports.OfType<JObject>().Where(o => (string)o["Type"] == "BP_GlobalGI_C")) globalGi.Add(o);
                foreach (var o in exports.OfType<JObject>().Where(o => (string)o["Type"] == "KuroGlobalHeightMapComponent")) heightMaps.Add(MapWorld.HeightMapEntry(c, pkg, o));
                foreach (var o in exports.OfType<JObject>().Where(o => (string)o["Type"] == "KuroGlobalColorMapComponent")) colourMaps.Add(MapWorld.ColorMapEntry(c, pkg, o, null));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { r.Errors.Add($"{pkg}: {e.GetType().Name}: {e.Message}"); log?.Invoke($"map: {pkg}: {e.GetType().Name}: {e.Message}"); }
        }

        string path = Path.Combine(exportRoot, root.Replace('/', Path.DirectorySeparatorChar));
        string suffix = string.IsNullOrWhiteSpace(opt.Name) ? "" : "_" + System.Text.RegularExpressions.Regex.Replace(opt.Name.Trim(), @"[^A-Za-z0-9_\-]+", "_");
        path = Path.Combine(Path.GetDirectoryName(path)!, "WW_Map_" + Leaf(root) + suffix + ".json");
        var cl = MapCharacterLighting.Build(c, location: true);
        // the time of day: the one the character lighting found (in a location: the volume around it), else BP_GlobalGI's
        c.Environment["time_of_day"] = MapWorld.TimeOfDay(prov, c, globalGi, (string)cl["tod_data"], (string)cl["tod_source"]);
        c.Environment["height_map"] = heightMaps;
        c.Environment["colour_map"] = colourMaps;
        c.Environment["character_lighting"] = cl;
        c.Engine = MapEngine.Build(prov);
        c.Environment.Remove("global_gi");
        var header = new JObject();   // as the world chunks write them: only when set
        if (c.AllLods) header["lods"] = "all";
        if (c.MaxTexture > 0) header["max_texture"] = c.MaxTexture;
        return Finish(c, prov, exportRoot, root, path, opt.NoAssets, r, sw, gameVersion, log, cancel, header.Count > 0 ? header : null);
    }

    /// <summary>Meshes, assets, the document and its write; shared by the interiors (Run) and the world chunks (MapWorld).
    /// header / blocks / countsExtra add the world's own keys; null for an interior, whose file stays as it was.</summary>
    internal static Result Finish(Ctx c, IFileProvider prov, string exportRoot, string root, string path, bool noAssets, Result r, Stopwatch sw,
                                  string gameVersion, Action<string> log, CancellationToken cancel,
                                  JObject header = null, JObject blocks = null, Action<JObject> countsExtra = null,
                                  Action<ChainExtractor> extraAssets = null)
    {
        // meshes: LODs and own material slots from the mesh itself
        using var opened = new ImportCache();
        long tf = MapTiming.Now();
        // read on several threads (each mesh is loaded in full), applied in the mesh order so the material indices stay the same
        var meshList = c.Meshes.OfType<JObject>().ToList();
        var slotInfo = new (bool skeletal, int? lods, JArray slots, string error)[meshList.Count];
        var meshRadius = new double[meshList.Count];   // bounds sphere radius (cm) of each mesh, for the counts grid
        static string MatPath(CUE4Parse.UE4.Objects.UObject.FPackageIndex mi) =>
            mi?.ResolvedObject is { } ro ? Rules.PackageOfObjectPath(ro.GetPathName()) ?? ro.GetPathName() : null;
        static JObject Slot(string name, CUE4Parse.UE4.Objects.UObject.FPackageIndex mi)
        {   // a material instance inside another package (an HLOD cell's baked material) keeps its object name
            string mp = MatPath(mi);
            var s = new JObject { ["name"] = name, ["material"] = mp };
            string on = mi?.ResolvedObject?.Name.Text;
            if (mp != null && on != null && !string.Equals(on, Leaf(StripIndex(mp)), StringComparison.OrdinalIgnoreCase)) s["material_object"] = on;
            return s;
        }
        Parallel.For(0, meshList.Count, new ParallelOptions { MaxDegreeOfParallelism = ChainExtractor.BatchThreads, CancellationToken = cancel }, i =>
        {
            string mp = (string)meshList[i]["package"];
            try
            {
                // an object inside a cell package: the package is kept for its other objects
                var obj = meshList[i]["object"] != null ? opened.Object(prov, mp, (string)meshList[i]["object"]) : prov.LoadPackageObject(mp + "." + Leaf(mp));
                if (obj is USkeletalMesh skm)
                {
                    meshRadius[i] = skm.ImportedBounds.SphereRadius;
                    slotInfo[i] = (true, skm.LODModels?.Length, new JArray(skm.SkeletalMaterials?.Select(s => Slot(s.MaterialSlotName.Text, s.MaterialInterface)) ?? Enumerable.Empty<JObject>()), null);
                }
                else
                {
                    var sm = (UStaticMesh)obj;
                    meshRadius[i] = sm.RenderData?.Bounds?.SphereRadius ?? 0;
                    slotInfo[i] = (false, sm.RenderData?.LODs?.Length, new JArray(sm.StaticMaterials?.Select(s => Slot(s.MaterialSlotName.Text, s.MaterialInterface)) ?? Enumerable.Empty<JObject>()), null);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException) { slotInfo[i] = (false, null, null, e.GetType().Name + ": " + e.Message); }
        });
        for (int i = 0; i < meshList.Count; i++)
        {
            var m = meshList[i]; var (skeletal, lods, slots, error) = slotInfo[i];
            if (error != null && ((string)m["package"]).TrimStart('/').StartsWith("Engine/Editor", StringComparison.OrdinalIgnoreCase))
            {   // an editor helper's engine mesh (a landscape spline's editor mesh): not cooked into the game, skipped as the assets are
                m["error"] = error;
                c.Skip("editor-only engine asset", "not cooked into the game (referenced by an editor helper, e.g. a landscape spline's editor mesh)", (string)m["package"]);
                continue;
            }
            if (error != null)
            {   // also in errors[]: a mesh the run could not read has no file
                m["error"] = error;
                r.Errors.Add($"mesh {(string)m["package"]}{(m["object"] != null ? ":" + (string)m["object"] : "")}: {error}");
                continue;
            }
            if (skeletal) m["kind"] = "skeletal";
            m["lod_count"] = lods;
            m["slots"] = slots;
            foreach (var s in slots) AddMaterial(c, (string)s["material"], (string)s["material_object"]);
        }

        MapTiming.Add("mesh slots", tf);
        // the meshes were loaded in full for their slots: that garbage goes before the assets are written
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        MapTiming.Mem("before the assets", log);
        // assets
        if (!noAssets)
        {
            var ex = new ChainExtractor(prov, new ChainOptions { OutDir = exportRoot, MaxPackages = int.MaxValue, WriteNiagaraTransforms = false, Cancel = cancel, FollowBullets = false, WeaponPoses = false, ChainPhysics = false,
                                                                 AllLods = c.AllLods, MaxTexture = c.MaxTexture, Dds = c.MaxTexture > 0,
                                                                 BinaryBatch = 4 * ChainExtractor.BatchThreads, Packages = opened });
            int assetsTotal = c.Meshes.Count + c.Materials.Count, assetsDone = 0;
            tf = MapTiming.Now();
            // objects inside a cell package: all of one package together, so each of these large files is read once
            static IEnumerable<JObject> ByPackage(IEnumerable<JObject> list) =>
                list.GroupBy(x => x["object"] != null ? (string)x["package"] : "", StringComparer.OrdinalIgnoreCase).SelectMany(g => g);
            foreach (var m in ByPackage(c.Meshes.OfType<JObject>()))
            {
                MapWorld.Progress?.Invoke("assets", assetsDone, assetsTotal); if (assetsDone++ % 200 == 0) MapTiming.Mem($"asset {assetsDone}", log);
                if (m["object"] != null) ex.RunInner((string)m["package"], (string)m["object"], "<map>");   // inside a cell package
                else ex.Run((string)m["package"], "<map>");
            }
            MapTiming.Add("assets: meshes (and what they reach)", tf); tf = MapTiming.Now();
            foreach (var mat in ByPackage(c.Materials.OfType<JObject>().Where(x => x["package"] != null)))
            {
                MapWorld.Progress?.Invoke("assets", assetsDone++, assetsTotal);
                if (mat["object"] != null) ex.RunInner((string)mat["package"], (string)mat["object"], "<map>");
                else ex.Run((string)mat["package"], "<map>");
            }
            MapTiming.Add("assets: materials (and their textures)", tf); tf = MapTiming.Now();
            foreach (var a in c.Animations) ex.Run(a, "<map>");
            MapTiming.Add("assets: animations", tf);
            foreach (var x in c.ExtraPackages.Distinct(StringComparer.OrdinalIgnoreCase))
            {   // data assets (time of day, weather): their package JSON as is
                string jp = Path.Combine(exportRoot, x.Replace('/', Path.DirectorySeparatorChar) + ".json");
                if (File.Exists(jp)) { r.Assets.TryGetValue("data_assets", out var dv); r.Assets["data_assets"] = (dv.Fresh, dv.Present + 1); continue; }
                if (c.P.Load(x) is { } arr)
                {
                    AtomicFile.WriteAllText(jp, arr.ToString(Formatting.Indented));
                    r.Assets.TryGetValue("data_assets", out var dv); r.Assets["data_assets"] = (dv.Fresh + 1, dv.Present);
                }
            }
            foreach (var t in c.ExtraTextures.Distinct(StringComparer.OrdinalIgnoreCase)) ex.Run(t, "<map>");
            // posed skeletal meshes: their .ueanim (and a montage's sequences)
            extraAssets?.Invoke(ex);
            tf = MapTiming.Now();
            ex.Flush();
            MapTiming.Add("assets: last batch", tf);
            if (MapTiming.On) log?.Invoke($"packages for the assets: asked {opened.Asked:N0}, opened {opened.Opened:N0}");
            foreach (var e in ex.Exported)
            {
                string g = e.Type is "StaticMesh" or "SkeletalMesh" ? "meshes" : e.Type.StartsWith("Material") ? "materials" : e.Type.StartsWith("Texture") ? "textures"
                     : Notifies.IsAnimation(e.Type) ? "animations" : "other";
                bool present = e.Files.Count > 0 && e.Files.All(f => f.EndsWith("(already present)"));
                r.Assets.TryGetValue(g, out var v);
                r.Assets[g] = present ? (v.Fresh, v.Present + 1) : (v.Fresh + 1, v.Present);
            }
            foreach (var m in c.Meshes.OfType<JObject>())
            {   // an object inside a cell package: <package>/<object> (a folder named after the package)
                string stem = (string)m["package"] + (m["object"] != null ? "/" + (string)m["object"] : "");
                string f = Path.Combine(exportRoot, stem.Replace('/', Path.DirectorySeparatorChar) + ".uemodel");
                m["file"] = File.Exists(f) ? stem + ".uemodel" : null;
                if (c.AllLods)
                {   // every LOD in one file of its own (<mesh>_lods.uemodel); "file" stays the LOD0-only file
                    string fl = Path.Combine(exportRoot, stem.Replace('/', Path.DirectorySeparatorChar) + "_lods.uemodel");
                    m["file_all_lods"] = File.Exists(fl) ? stem + "_lods.uemodel" : null;
                }
                if (m["error"] == null && m["file"] == null && (string)m["file_all_lods"] == null && !stem.TrimStart('/').StartsWith("Engine/Editor", StringComparison.OrdinalIgnoreCase))
                    r.Errors.Add($"mesh {stem}: no file written");
            }
            {   // the files this run used per texture: with a size limit the _max<N> variant, or the full file when the texture is not larger
                c.Textures = new JArray();
                foreach (var e in ex.Exported.Where(e => e.Type.StartsWith("Texture", StringComparison.Ordinal)).GroupBy(e => e.Package, StringComparer.OrdinalIgnoreCase).Select(g => g.First()))
                {
                    var t = TextureFiles(exportRoot, e.Package, c.MaxTexture);
                    if (ex.InnerOf(e.Package) is { } io)
                    {   // a texture inside a cell package: "package" is the cell package (its JSON), "object" the texture, files under <package>/
                        t["package"] = io.Package; t["object"] = io.Object;
                    }
                    c.Textures.Add(t);
                }
            }
            foreach (var s in ex.Skipped.Where(s => s.Reason.StartsWith("package cap"))) r.Limits.Add(s.Reference + ": " + s.Reason);
            foreach (var e in ex.Errors) r.Errors.Add($"asset {e.Package}: {e.Error}");
            foreach (var m in ex.Missing)
                if (m.Reference.StartsWith("Engine/Editor", StringComparison.OrdinalIgnoreCase)) c.Skip("editor-only engine asset", "not cooked into the game (referenced by an editor helper, e.g. a landscape spline's editor mesh)", m.Reference);
                else r.Errors.Add($"asset {m.Reference}: {m.Reason}");
        }
        else foreach (var m in c.Meshes.OfType<JObject>()) m["file"] = (string)m["package"] + ".uemodel";

        var skipped = new JObject();
        foreach (var (type, s) in c.Skipped) skipped[type] = new JObject { ["count"] = s.n, ["reason"] = s.why, ["examples"] = new JArray(s.examples) };
        var counts = new JObject
        {
            ["levels"] = c.Levels.Count, ["actors"] = c.Actors.Count, ["components"] = c.Components.Count,
            ["mesh_components"] = c.Components.Count(x => x["mesh"]?.Type == JTokenType.Integer),
            ["bp_default_meshes"] = c.Components.Count(x => (string)x["mesh_source"] == "bp_class_default"),
            ["instance_components"] = c.Instances.Count, ["instances"] = c.Instances.Sum(x => Ctx.InstanceCount(x)),
            ["lights"] = c.Lights.Count, ["decals"] = c.Decals.Count, ["effects"] = c.Effects.Count,
            ["post_process_volumes"] = ((JArray)c.Environment["post_process_volumes"]).Count,
            ["reflection_captures"] = ((JArray)c.Environment["reflection_captures"]).Count,
            ["environment_components"] = ((JArray)c.Environment["components"]).Count,
            ["meshes"] = c.Meshes.Count, ["materials"] = c.Materials.Count,
            ["absolute_transforms"] = c.Absolute, ["socket_attachments"] = c.Sockets,
        };
        foreach (var g in c.Lights.GroupBy(l => (string)l["type"])) counts["lights_" + g.Key] = g.Count();
        if (c.InstanceErrors.Count > 0) { counts["instance_errors"] = c.InstanceErrors.Count; r.Errors.AddRange(c.InstanceErrors); }
        var readErrors = Packages.ReadErrors.ToArray();
        if (readErrors.Length > 0)
        {
            counts["package_read_errors"] = readErrors.Length;
            r.Errors.AddRange(readErrors.Distinct().OrderBy(x => x, StringComparer.Ordinal).Select(x => "package could not be read: " + x));
        }
        if (c.Sockets > 0) counts["socket_attachments_resolved"] = c.SocketsResolved;
        if (c.Animated.Count > 0)
            foreach (var g in c.Animated.GroupBy(a => (string)a["kind"])) counts["animated_" + g.Key] = g.Count();
        countsExtra?.Invoke(counts);
        var doc = new JObject
        {
            ["format"] = Format, ["version"] = Version, ["features"] = new JArray(Features), ["game_version"] = gameVersion, ["tool"] = "wuwa_extract",
            ["generated"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
            ["root_level"] = root,
            ["units"] = "cm, UE axes (X forward, Y right, Z up); rotation = quaternion [x, y, z, w]; every 'world' is the world transform " +
                        "(attach parents and LevelTransform applied), 'local' the component's own Relative* values; colours as stored (FColor 0-255 or FLinearColor)",
            ["counts"] = counts,
            ["levels"] = c.Levels, ["meshes"] = c.Meshes, ["materials"] = c.Materials, ["actors"] = c.Actors, ["components"] = c.Components,
            ["instances"] = c.Instances, ["fastgeo"] = c.FastGeo, ["lights"] = c.Lights, ["decals"] = c.Decals,
            ["environment"] = c.Environment, ["engine"] = c.Engine, ["effects"] = c.Effects, ["skipped"] = skipped,
            ["errors"] = new JArray(r.Errors), ["limits"] = new JArray(r.Limits),
        };
        if (c.Animated.Count > 0)
        {   // animated scene objects: before skipped (absent when there are none, so a file without them is as before)
            var tail = doc.Properties().SkipWhile(x => x.Name != "skipped").ToList();
            foreach (var x in tail) x.Remove();
            doc["animated"] = c.Animated;
            foreach (var x in tail) doc.Add(x);
        }
        if (header != null)
        {   // world keys after root_level, in their order
            var tail = doc.Properties().SkipWhile(x => x.Name != "units").ToList();
            foreach (var x in tail) x.Remove();
            foreach (var x in header.Properties()) doc[x.Name] = x.Value;
            foreach (var x in tail) doc.Add(x);   // moved, not copied: these are the large lists
        }
        if (c.Textures != null) { blocks ??= new JObject(); blocks["textures"] = c.Textures; }
        if (blocks != null)
        {   // world blocks before skipped
            var tail = doc.Properties().SkipWhile(x => x.Name != "skipped").ToList();
            foreach (var x in tail) x.Remove();
            foreach (var x in blocks.Properties()) doc[x.Name] = x.Value;
            foreach (var x in tail) doc.Add(x);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (VertexColorFile(doc["components"] as JArray ?? c.Components, path) is { } vc)   // doc's own list: the reordering above copies values
        {   // before skipped
            var tail = doc.Properties().SkipWhile(x => x.Name != "skipped").ToList();
            foreach (var x in tail) x.Remove();
            doc["vertex_colors"] = vc;
            foreach (var x in tail) doc.Add(x);
        }
        tf = MapTiming.Now();
        string tmp = path + ".tmp";
        AtomicFile.Making(tmp); AtomicFile.Making(path);
        using (var fs = new StreamWriter(tmp, false, new UTF8Encoding(false), 1 << 20))
        using (var jw = new JsonTextWriter(fs) { Formatting = Formatting.Indented })
            Write(doc, jw, c.Spill);   // streamed (the same text as doc.ToString(Formatting.Indented)), spilled lists put back
        File.Move(tmp, path, true);
        MapTiming.Add("manifest write", tf);
        tf = MapTiming.Now();
        try { MapGrid.Write(doc, c.Spill, meshRadius, path, log); }   // the counts grid beside it, for the importer's area picker
        catch (Exception e) when (e is not OperationCanceledException) { r.Errors.Add("counts grid: " + e.GetType().Name + ": " + e.Message); log?.Invoke("map: ERROR counts grid: " + e.Message); }
        MapTiming.Add("counts grid", tf);
        tf = MapTiming.Now();
        try { MapMedia.Run(prov, exportRoot, path, doc, log, cancel); }   // video screens + what animates, beside it
        catch (Exception e) when (e is not OperationCanceledException) { r.Errors.Add("media: " + e.GetType().Name + ": " + e.Message); log?.Invoke("map: ERROR media: " + e.Message); }
        MapTiming.Add("media sidecars", tf);
        if (!noAssets)
        {   // the scene effects (light beams, waterfalls, dust): what each one draws, and its files
            tf = MapTiming.Now();
            doc = null; c.Spill?.Clear();   // written: a large area's lists are not needed any more
            try { MapEffects.Run(prov, exportRoot, path, c.Effects, log, cancel, opened); }
            catch (Exception e) when (e is not OperationCanceledException) { r.Errors.Add("effects: " + e.GetType().Name + ": " + e.Message); log?.Invoke("map: ERROR effects: " + e.Message); }
            MapTiming.Add("effects sidecar", tf);
        }

        r.Path = path; r.Bytes = new FileInfo(path).Length; r.Seconds = sw.Elapsed.TotalSeconds; r.Counts = counts;
        r.Levels = c.Levels.Count; r.Actors = c.Actors.Count; r.Components = c.Components.Count; r.Instances = c.Instances.Count;
        r.Lights = c.Lights.Count; r.Decals = c.Decals.Count; r.Effects = c.Effects.Count; r.Meshes = c.Meshes.Count; r.Materials = c.Materials.Count;
        log?.Invoke($"map: {r.Levels} levels, {r.Actors} actors, {r.Components} components ({counts["mesh_components"]} with a mesh), " +
                    $"{counts["instances"]} instances in {r.Instances} ISM, {r.Lights} lights, {r.Decals} decals, {r.Effects} effects, " +
                    $"{counts["post_process_volumes"]} post-process volumes, {counts["reflection_captures"]} reflection captures, " +
                    $"{r.Meshes} meshes, {r.Materials} materials -> {path} ({r.Bytes / 1024} KB, {r.Seconds:F0} s)");
        foreach (var (g, v) in r.Assets) log?.Invoke($"map: {g}: {v.Fresh} exported, {v.Present} already present");
        foreach (var e in r.Errors.Take(20)) log?.Invoke("map: ERROR " + e);
        foreach (var l in r.Limits.Take(5)) log?.Invoke("map: LIMIT " + l);
        return r;
    }

    /// <summary>Moves the components' override vertex colours into one binary file beside the manifest,
    /// &lt;manifest stem&gt;_VertexColors.bin: the RGBA8 buffers one after another, each distinct buffer stored once. In each
    /// override_vertex_colors entry "rgba8" becomes "offset" (bytes from the file start; length = vertices x 4). Returns the
    /// manifest's vertex_colors block, or null (and no file, an old one removed) when no component has any.</summary>
    static JObject VertexColorFile(JArray components, string manifestPath)
    {
        string file = Path.Combine(Path.GetDirectoryName(manifestPath)!, Path.GetFileNameWithoutExtension(manifestPath) + "_VertexColors.bin");
        var seen = new Dictionary<string, long>(StringComparer.Ordinal);
        int entries = 0, placements = 0;
        string tmp = file + ".tmp";
        long size = 0;
        AtomicFile.Making(tmp); AtomicFile.Making(file);
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
        {
            foreach (var comp in components.OfType<JObject>())
            {
                if (comp["override_vertex_colors"] is not JArray ov) continue;
                placements++;
                foreach (var e in ov.OfType<JObject>())
                {
                    if ((string)e["rgba8"] is not { } b64) continue;
                    if (!seen.TryGetValue(b64, out long off))
                    {
                        var bytes = Convert.FromBase64String(b64);
                        off = fs.Position;
                        fs.Write(bytes, 0, bytes.Length);
                        seen[b64] = off;
                    }
                    e.Remove("rgba8");
                    e["offset"] = off;
                    entries++;
                }
            }
            size = fs.Length;
        }
        if (entries == 0)
        {
            File.Delete(tmp);
            if (File.Exists(file)) File.Delete(file);
            return null;
        }
        File.Move(tmp, file, true);
        return new JObject
        {
            ["file"] = Path.GetFileName(file),
            ["layout"] = "raw bytes, no header: 4 bytes a vertex in R, G, B, A order (0-255, as stored), in the mesh LOD's vertex order; " +
                         "components[].override_vertex_colors[]: lod, vertices, offset (bytes from the file start; length = vertices x 4), distinct (different colours)",
            ["placements"] = placements, ["entries"] = entries, ["buffers"] = seen.Count, ["bytes"] = size,
        };
    }

    /// <summary>Writes a token as JToken.WriteTo does, but a spill marker value is written as its stored JSON text.</summary>
    static void Write(JToken t, JsonWriter w, List<string> spill)
    {
        switch (t)
        {
            case JObject o:
                w.WriteStartObject();
                foreach (var p in o.Properties()) { w.WritePropertyName(p.Name); Write(p.Value, w, spill); }
                w.WriteEndObject();
                break;
            case JArray a:
                w.WriteStartArray();
                foreach (var x in a) Write(x, w, spill);
                w.WriteEndArray();
                break;
            case JValue { Value: string sv } when spill != null && sv.StartsWith(Ctx.SpillMark, StringComparison.Ordinal):
                w.WriteRawValue(spill[int.Parse(sv.Substring(Ctx.SpillMark.Length), System.Globalization.CultureInfo.InvariantCulture)]);
                break;
            default:
                t.WriteTo(w);
                break;
        }
    }

    // ------------------------------------------------------------------ one level

    internal static void Level(Ctx c, string pkg, JObject level, FTransform lt)
    {
        var exports = c.P.Load(pkg);
        string leaf = Leaf(pkg);
        // components by owner (Outer = the actor's export)
        var byOuter = new Dictionary<string, List<JObject>>(StringComparer.Ordinal);
        foreach (var o in exports.OfType<JObject>())
            if ((string)o["Outer"]?["ObjectPath"] is { } op) (byOuter.TryGetValue(op, out var l) ? l : byOuter[op] = new List<JObject>()).Add(o);

        int idx = -1;
        var actorIndex = new Dictionary<JObject, int>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < exports.Count; i++) if (exports[i] is JObject o) actorIndex[o] = i;

        foreach (var aref in level["Actors"] as JArray ?? new JArray())
        {
            idx++;
            var actor = c.P.Resolve(aref);
            if (actor == null) continue;
            string type = (string)actor["Type"];
            string actorId = leaf + ":" + (string)actor["Name"];
            c.Ids[actor] = actorId;
            string bpClass = BpClass(actor);
            var comps = actorIndex.TryGetValue(actor, out int ai) && byOuter.TryGetValue(pkg + "." + ai, out var l) ? l.Where(IsComponent).ToList() : new List<JObject>();
            foreach (var comp in comps) c.Ids[comp] = actorId + "." + (string)comp["Name"];

            var rootComp = c.P.Resolve(Prop(c, actor, "RootComponent"));
            if (rootComp == null || !comps.Contains(rootComp)) rootComp = comps.FirstOrDefault(x => Prop(c, x, "AttachParent") == null);
            FTransform? actorWorld = rootComp != null ? World(c, rootComp, lt) : null;
            if (c.KeepAt != null && comps.Count > 0 && !ActsEverywhere(type, comps) && !comps.Any(x => InstanceTypes.Contains((string)x["Type"])
                    || World(c, x, lt).Translation is var at && c.KeepAt(at.X, at.Y, 0)))
            {   // a large cell's actor, all of it far from the section
                c.CutAway++;
                continue;
            }

            if (comps.Count == 0)
            {
                c.Skip(type, SkipReason(type) ?? "actor without scene components (settings, nav, audio or gameplay data)", actorId);
                continue;
            }
            string parentActor = null;
            if (rootComp != null && c.P.Resolve(Prop(c, rootComp, "AttachParent")) is { } ap && (string)ap["Type"] == "ChildActorComponent")
                parentActor = c.Ids.TryGetValue(ap, out var pid) ? pid.Substring(0, pid.LastIndexOf('.')) : (string)ap["Outer"]?["ObjectName"];
            c.Actors.Add(new JObject
            {
                ["id"] = actorId, ["class"] = type, ["bp_class"] = bpClass, ["level"] = pkg,
                ["world"] = actorWorld is { } aw ? T(aw) : null, ["root_component"] = rootComp != null ? c.Ids[rootComp] : null,
                ["parent_actor"] = parentActor, ["tags"] = Prop(c, actor, "Tags")?.DeepClone(),
            });

            if (type is "KuroPostProcessVolume" or "PostProcessVolume")
            {
                var brush = comps.FirstOrDefault(x => (string)x["Type"] == "BrushComponent");
                var props = Merged(c, actor);
                ((JArray)c.Environment["post_process_volumes"]).Add(new JObject
                {
                    ["actor"] = actorId, ["class"] = type, ["world"] = actorWorld is { } w2 ? T(w2) : null,
                    ["pptod_data_asset"] = PackageOf(props["PPTODDataAsset"]) is { } da ? StripIndex(da) : null,
                    ["priority"] = props["Priority"]?.DeepClone(), ["blend_radius"] = props["BlendRadius"]?.DeepClone(),
                    ["blend_weight"] = props["BlendWeight"]?.DeepClone(), ["unbound"] = props["bUnbound"]?.DeepClone(),
                    ["brush"] = brush == null ? null : new JObject
                    {
                        ["component"] = c.Ids[brush], ["world"] = T(World(c, brush, lt)),
                        ["body_setup"] = Merged(c, c.P.Resolve(Prop(c, brush, "BrushBodySetup")))?["AggGeom"]?.DeepClone(),
                    },
                    ["properties"] = props,
                });
            }
            if (type.Contains("EffectActor", StringComparison.OrdinalIgnoreCase))
                c.Effects.Add(new JObject
                {
                    ["actor"] = actorId, ["class"] = type, ["bp_class"] = bpClass, ["world"] = actorWorld is { } w3 ? T(w3) : null,
                    ["refs"] = new JArray(Refs(Merged(c, actor)).Concat(comps.SelectMany(x => Refs(Merged(c, x)))).Where(x => !x.StartsWith(pkg + ".")).Distinct()),
                    ["properties"] = Merged(c, actor),
                });
            if (type is "BP_KuroDynamicSky_C" or "BP_KuroVolumeCloud_Global_C" or "BP_GlobalGI_C" || type.Contains("Sky") || type.Contains("Cloud"))
                ((JArray)c.Environment["sky_actors"]).Add(new JObject { ["actor"] = actorId, ["class"] = type, ["bp_class"] = bpClass, ["world"] = actorWorld is { } w4 ? T(w4) : null });
            if (type == "BP_GlobalGI_C")
            {   // its time of day and the character values saved on its sky light (environment.character_lighting)
                var gp = Merged(c, actor);
                if (c.Environment["global_gi"] is not JArray gl) c.Environment["global_gi"] = gl = new JArray();
                gl.Add(new JObject
                {
                    ["actor"] = actorId, ["level"] = pkg,
                    ["tod_data"] = PackageOf(gp?["TODDataAsset"]) is { } gtd ? StripIndex(gtd) : null,
                    ["sky_light_character"] = MapCharacterLighting.SkyLightCharacter(comps.Select(x => Merged(c, x))),
                });
            }

            foreach (var comp in comps) Component(c, pkg, comp, actorId, type, bpClass, lt);
            Animated(c, actor, actorId, type, bpClass, comps, actorWorld);
        }
    }

    /// <summary>"BlueprintGeneratedClass'Client/.../BP_X.BP_X_C'" -> "Client/.../BP_X" (null for a native class)</summary>
    static string BpClass(JObject actor)
    {
        string cls = (string)actor["Class"];
        if (cls == null || !cls.StartsWith("BlueprintGeneratedClass'")) return null;
        string inner = cls.Substring(cls.IndexOf('\'') + 1).TrimEnd('\'');
        return StripIndex(Rules.Normalize(inner, out _) ?? inner);
    }

    /// <summary>The files a texture was written to: the capped PNG (maxTexture 0: no limit, so none), else the full PNG, else the
    /// float .exr (float textures and cubes, with their mips in the .exr.json); a texture array lists one file per layer in
    /// layer_files.</summary>
    internal static JObject TextureFiles(string exportRoot, string package, int maxTexture)
    {
        bool Has(string rel) => File.Exists(Path.Combine(exportRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
        string Pick(string stem) => new[] { maxTexture > 0 ? stem + $"_max{maxTexture}.png" : null, stem + ".png", stem + ".exr" }.FirstOrDefault(f => f != null && Has(f));
        string file = Pick(package);
        var o = new JObject { ["package"] = package, ["file"] = file };
        if (maxTexture > 0) o["max_texture"] = maxTexture;
        if (file == null && Pick(package + "_LAYER0") != null)
        {
            var layers = new JArray();
            for (int i = 0; Pick(package + $"_LAYER{i}") is { } f; i++) layers.Add(f);
            o["layer_files"] = layers;
        }
        if (((string)o["file"])?.EndsWith(".exr") == true && Has(package + ".exr.json")) o["exr_json"] = package + ".exr.json";
        return o;
    }

    internal static string StripIndex(string p) { int d = p.LastIndexOf('.'); return d > p.LastIndexOf('/') ? p.Substring(0, d) : p; }

    static readonly HashSet<string> InstanceTypes = new(StringComparer.Ordinal)
        { "InstancedStaticMeshComponent", "HierarchicalInstancedStaticMeshComponent", "FoliageInstancedStaticMeshComponent" };

    /// <summary>An actor whose effect does not depend on where it stands: volumes, sky, fog, sun and sky light, landscape.</summary>
    static bool ActsEverywhere(string type, List<JObject> comps) =>
        type.Contains("Volume") || type.Contains("Sky") || type.Contains("Cloud") || type.Contains("GlobalGI") || type.Contains("Landscape")
        || comps.Any(x => (string)x["Type"] is { } t && (EnvTypes.Contains(t) || t is "DirectionalLightComponent" or "SkyLightComponent"));

    static bool IsComponent(JObject o)
    {
        string t = (string)o["Type"] ?? "";
        return t.EndsWith("Component") || t.EndsWith("Component_C");
    }

    static string SkipReason(string type) => type switch
    {
        _ when type.Contains("Audio") || type.Contains("Ak") && type.Contains("Component") => "audio",
        _ when type.StartsWith("Nav") || type.Contains("NavMesh") || type.Contains("Navigation") => "navigation",
        "BoxComponent" or "SphereComponent" or "CapsuleComponent" => "collision / trigger shape (not drawn)",
        "BrushComponent" => "volume brush (post-process volumes: in environment)",
        "BillboardComponent" or "ArrowComponent" or "TextRenderComponent" or "DrawFrustumComponent" or "SplineComponent" => "editor-only or helper component",
        "LandscapeHeightfieldCollisionComponent" => "landscape collision (the heights are in landscape[])",
        "LandscapeSplinesComponent" => "landscape splines (their meshes are separate components; the spline data is not decoded)",
        "WorldSettings" or "Brush" or "Model" => "level settings",
        _ => null,
    };

    static readonly HashSet<string> EnvTypes = new(StringComparer.Ordinal)
    {
        "ExponentialHeightFogComponent", "SkyAtmosphereComponent", "VolumetricCloudComponent", "PostProcessComponent", "KuroPostProcessComponent",
    };

    static void Component(Ctx c, string pkg, JObject comp, string actorId, string actorType, string bpClass, FTransform lt)
    {
        string type = (string)comp["Type"];
        string id = c.Ids[comp];
        var world = World(c, comp, lt);
        var parent = c.P.Resolve(Prop(c, comp, "AttachParent"));
        var common = new JObject
        {
            ["id"] = id, ["actor"] = actorId, ["actor_class"] = actorType, ["bp_class"] = bpClass, ["type"] = type,
            ["world"] = T(world), ["local"] = T(Local(c, comp)),
            ["parent"] = parent != null && c.Ids.TryGetValue(parent, out var pid) ? pid : (string)Prop(c, comp, "AttachParent")?["ObjectName"],
            ["socket"] = Prop(c, comp, "AttachSocketName")?.DeepClone(),
        };
        if (c.SocketResolved.TryGetValue(comp, out bool sockOk)) common["socket_resolved"] = sockOk;
        if (type is "InstancedStaticMeshComponent" or "HierarchicalInstancedStaticMeshComponent" or "FoliageInstancedStaticMeshComponent")
        {
            var meshRef = Prop(c, comp, "StaticMesh");
            bool foliage = type == "FoliageInstancedStaticMeshComponent" || actorType == "InstancedFoliageActor";
            string fmode = foliage && c.FoliageMode is { } fm && fm != "all" ? fm : null;
            var src = comp["PerInstanceSMData"] as JArray ?? new JArray();
            if (fmode == "none")
            {   // the foliage option leaves the list out, and its mesh (unless something else uses it)
                c.FoliageTotal += src.Count; c.FoliageListsDropped++;
                c.Skip("foliage instance list (left out by --foliage none)", "the foliage option", id);
                return;
            }
            var tr = new JArray();
            var keep = new List<int>();
            for (int i = 0; i < src.Count; i++)
                if (src[i]["TransformData"] is JObject td)
                {   // a mirrored instance (negative scale, the foliage reflect options) goes through matrices in the product: unit again
                    var it = FromJson(td) * world;
                    it.Rotation = Unit(it.Rotation);
                    if (fmode == "thin" && i % c.FoliageN != 0) continue;
                    if (fmode == "near")
                    {
                        double dx = it.Translation.X - c.FoliageCentre[0], dy = it.Translation.Y - c.FoliageCentre[1];
                        if (dx * dx + dy * dy > c.FoliageRadius * c.FoliageRadius) continue;
                    }
                    if (c.KeepAt != null && !c.KeepAt(it.Translation.X, it.Translation.Y, 0)) continue;
                    keep.Add(i);
                    tr.Add(T(it));
                }
            if (fmode != null)
            {
                c.FoliageTotal += src.Count; c.FoliageKept += tr.Count;
                common["instances_before_foliage_option"] = src.Count;
                if (tr.Count == 0 && src.Count > 0) { c.FoliageListsDropped++; c.Skip("foliage instance list (no instance kept by the foliage option)", "the foliage option", id); return; }
            }
            if (c.KeepAt != null && tr.Count == 0 && src.Count > 0) { c.CutAway++; return; }
            common["mesh"] = AddMesh(c, meshRef);
            common["override_materials"] = Overrides(c, comp);
            common["transforms"] = tr;
            common["custom_data"] = Prop(c, comp, "PerInstanceSMCustomData")?.DeepClone() ?? comp["PerInstanceSMCustomData"]?.DeepClone();
            if ((fmode != null || c.KeepAt != null) && common["custom_data"] is JArray cd && src.Count > 0 && cd.Count % src.Count == 0 && cd.Count > 0)
            {   // the custom floats of the kept instances
                int per = cd.Count / src.Count;
                common["custom_data"] = new JArray(keep.SelectMany(i => cd.Skip(i * per).Take(per)));
            }
            common["num_custom_data_floats"] = Prop(c, comp, "NumCustomDataFloats")?.DeepClone();
            // the packed (foliage) list's per-instance float, one per kept instance, in the order of transforms: not a 0..1
            // random value (whole numbers in the thousands, -1 for none, often one value for a whole list); meaning not known
            if (comp["PerInstanceValue"] is JArray pv && pv.Count == src.Count && src.Count > 0)
                common["instance_value"] = new JArray(keep.Select(i => pv[i].DeepClone()));
            InstanceShadowCull(c, comp, common);
            if ((string)comp["InstanceError"] is { } ie)
            {   // the reader could not read the list: said so, not an empty list
                common["transforms"] = "InstanceError";
                common["instance_error"] = ie;
                c.InstanceErrors.Add($"{pkg}: {id}: {ie}");
            }
            c.Instances.Add(common);
            return;
        }
        if (type.EndsWith("StaticMeshComponent") || type is "SplineMeshComponent" || type.EndsWith("SkeletalMeshComponent"))
        {
            bool skeletal = type.EndsWith("SkeletalMeshComponent");
            var (meshRef, source) = PropWithSource(c, comp, skeletal ? "SkeletalMesh" : "StaticMesh");
            if (skeletal && meshRef == null) (meshRef, source) = PropWithSource(c, comp, "SkinnedAsset");
            if (meshRef == null)
            {
                if (bpClass != null) c.Skip($"{type} without a mesh in {bpClass}", "no mesh on the instance or on its blueprint template (set at runtime by the blueprint's script)", id);
                if (bpClass != null && c.RuntimeMeshes != null)
                    c.RuntimeMeshes.Add(new JObject { ["kind"] = "runtime_mesh", ["id"] = id, ["actor"] = actorId, ["type"] = type, ["bp_class"] = bpClass, ["world"] = T(world) });
                else c.Skip(type + " without a mesh", "no mesh set", id);
                return;
            }
            common["mesh"] = AddMesh(c, meshRef);
            common["mesh_source"] = source;
            common["override_materials"] = Overrides(c, comp);
            common["custom_primitive_data"] = Prop(c, comp, "CustomPrimitiveData")?["Data"]?.DeepClone() ?? Prop(c, comp, "CustomPrimitiveData")?.DeepClone();
            common["visible"] = (bool?)Prop(c, comp, "bVisible") ?? true;
            common["hidden_in_game"] = (bool?)Prop(c, comp, "bHiddenInGame") ?? false;
            common["cast_shadow"] = (bool?)Prop(c, comp, "CastShadow") ?? true;
            common["forced_lod_model"] = Prop(c, comp, "ForcedLodModel")?.DeepClone();
            common["min_lod"] = Prop(c, comp, "MinLOD")?.DeepClone();
            if (!skeletal && OverrideColors(comp) is { } oc) common["override_vertex_colors"] = oc;
            common["source"] = comp["Template"] != null && source == "bp_class_default" ? "bp_class_default" : "level";
            c.Components.Add(common);
            return;
        }
        if (type.EndsWith("LightComponent") && type != "LightComponent")
        {
            var p = Merged(c, comp);
            common["type"] = type switch
            {
                "PointLightComponent" => "point", "SpotLightComponent" => "spot", "RectLightComponent" => "rect",
                "DirectionalLightComponent" => "directional", "SkyLightComponent" => "sky", _ => type,
            };
            common["component_type"] = type;
            common["color"] = p["LightColor"]?.DeepClone();
            common["intensity"] = p["Intensity"]?.DeepClone();
            common["intensity_units"] = (string)p["IntensityUnits"] ?? "unitless";
            common["attenuation_radius"] = p["AttenuationRadius"]?.DeepClone();
            common["inner_cone_angle"] = p["InnerConeAngle"]?.DeepClone();
            common["outer_cone_angle"] = p["OuterConeAngle"]?.DeepClone();
            common["source_radius"] = p["SourceRadius"]?.DeepClone();
            common["soft_source_radius"] = p["SoftSourceRadius"]?.DeepClone();
            common["source_length"] = p["SourceLength"]?.DeepClone();
            common["temperature"] = (bool?)p["bUseTemperature"] == true ? p["Temperature"]?.DeepClone() : null;
            common["cast_shadow"] = (bool?)p["CastShadows"] ?? true;
            common["visible"] = (bool?)p["bVisible"] ?? true;
            common["defaults_note"] = "a value absent here is absent on the instance and its archetype chain: the class default applies";
            common["properties"] = p;
            c.Lights.Add(common);
            return;
        }
        if (type == "DecalComponent")
        {
            var p = Merged(c, comp);
            common["material"] = Material(c, Prop(c, comp, "DecalMaterial"));
            common["decal_size"] = p["DecalSize"]?.DeepClone() ?? new JObject { ["X"] = 128.0, ["Y"] = 256.0, ["Z"] = 256.0, ["defaulted"] = true };
            common["sort_order"] = p["SortOrder"]?.DeepClone();
            common["fade_screen_size"] = p["FadeScreenSize"]?.DeepClone();
            common["properties"] = p;
            c.Decals.Add(common);
            return;
        }
        if (type.EndsWith("ReflectionCaptureComponent"))
        {
            common["properties"] = Merged(c, comp);
            common["cubemap"] = null;
            common["cubemap_note"] = "the captured cubemap is baked into the map build data, not stored on the component";
            ((JArray)c.Environment["reflection_captures"]).Add(common);
            return;
        }
        if (EnvTypes.Contains(type))
        {
            common["properties"] = Merged(c, comp);
            ((JArray)c.Environment["components"]).Add(common);
            return;
        }
        if (type is "NiagaraComponent" or "ParticleSystemComponent")
        {
            var p = Merged(c, comp);
            common["asset"] = PackageOf(p["Asset"] ?? p["Template"]) is { } a ? StripIndex(a) : null;
            common["refs"] = new JArray(Refs(p).Where(x => !x.StartsWith(pkg + ".")).Distinct());
            c.Effects.Add(common);
            return;
        }
        if (type == "LandscapeComponent")
        {   // the heightmap / weightmap files and the per-component mesh are added by MapWorld (open-world chunks)
            var p = Merged(c, comp);
            common["section_base"] = new JArray(p["SectionBaseX"]?.DeepClone(), p["SectionBaseY"]?.DeepClone());
            common["component_size_quads"] = p["ComponentSizeQuads"]?.DeepClone();
            common["subsection_size_quads"] = p["SubsectionSizeQuads"]?.DeepClone();
            common["num_subsections"] = p["NumSubsections"]?.DeepClone();
            common["heightmap_scale_bias"] = p["HeightmapScaleBias"]?.DeepClone();
            common["weightmap_scale_bias"] = p["WeightmapScaleBias"]?.DeepClone();
            common["weightmap_subsection_offset"] = p["WeightmapSubsectionOffset"]?.DeepClone();
            common["heightmap_texture"] = (string)p["HeightmapTexture"]?["ObjectName"];
            common["weightmap_textures"] = new JArray((p["WeightmapTextures"] as JArray ?? new JArray()).Select(x => (string)x?["ObjectName"]));
            common["indexmap_texture"] = (string)p["IndexmapTexture"]?["ObjectName"];   // Kuro's per-region layer index map (not every component has one)
            common["weightmap_layer_allocations"] = new JArray((p["WeightmapLayerAllocations"] as JArray ?? new JArray()).OfType<JObject>().Select(x => new JObject
            {
                ["layer_info"] = PackageOf(x["LayerInfo"]) is { } li ? StripIndex(li) : null,
                ["texture_index"] = x["WeightmapTextureIndex"]?.DeepClone(), ["channel"] = x["WeightmapTextureChannel"]?.DeepClone(),
            }));
            common["materials_per_lod"] = new JArray((p["MaterialInstances"] as JArray ?? new JArray()).Select(m => Material(c, m)));
            common["lod_to_material"] = p["LODIndexToMaterialIndex"]?.DeepClone();
            // the component's own material instances (stored inside the cell package), followed to the game material: the
            // blend mode (Masked for a component with holes) and the visibility mask they were built with
            common["material_slots"] = new JArray((p["MaterialInstances"] as JArray ?? new JArray()).Select(m => LandscapeSlot(c, m)));
            common["lod_to_disabled_tessellation_slot"] = p["MaterialIndexToDisabledTessellationMaterial"]?.DeepClone();
            // the proxy's materials: a component with a visibility layer uses hole_material when the proxy has one, else
            // landscape_material switched to Masked
            var proxyObj = c.P.Resolve(comp["Outer"]);
            var pp = proxyObj != null ? Merged(c, proxyObj) : null;
            common["landscape_material"] = PackageOf(pp?["LandscapeMaterial"]) is { } lm ? StripIndex(lm) : null;
            common["hole_material"] = PackageOf(pp?["LandscapeHoleMaterial"]) is { } hm ? StripIndex(hm) : null;
            common["mesh_holes"] = (bool?)pp?["bMeshHoles"] ?? false;
            common["mesh_holes_max_lod"] = pp?["MeshHolesMaxLod"]?.DeepClone();   // null: not set, the engine default applies
            common["cached_local_box"] = p["CachedLocalBox"]?.DeepClone();
            common["cast_shadow"] = (bool?)p["CastShadow"] ?? true;
            c.Landscape.Add(common);
            return;
        }
        if (type is "SceneComponent" or "ChildActorComponent")
        {
            common["child_actor"] = type == "ChildActorComponent" ? (string)Prop(c, comp, "ChildActor")?["ObjectName"] : null;
            c.Components.Add(common);
            return;
        }
        if (type is "KuroGlobalColorMapComponent" or "KuroGlobalHeightMapComponent")
        {   // read from the level package into environment.colour_map / height_map; listed here only when the level sets no source
            if (Prop(c, comp, type == "KuroGlobalColorMapComponent" ? "GlobalColorSplitTextures" : "HeightMapSettings") == null)
                c.Skip(type, "no source set on this level", id);
            return;
        }
        c.Skip(type, SkipReason(type) ?? "component kind not placed by the add-on", id);
    }

    // ------------------------------------------------------------------ animated scene objects

    static void Animated(Ctx c, JObject actor, string actorId, string type, string bpClass, List<JObject> comps, FTransform? actorWorld)
    {
        JObject Entry(string kind) => new()
        {
            ["kind"] = kind, ["actor"] = actorId, ["class"] = type, ["bp_class"] = bpClass,
            ["world"] = actorWorld is { } aw ? T(aw) : null,
            ["components"] = new JArray(comps.Where(x => c.Ids.ContainsKey(x)).Select(x => c.Ids[x])),
        };
        var own = actor["Properties"] as JObject ?? new JObject();
        JArray FromClass(JObject merged, params string[] keys) => new(keys.Where(k => merged[k] != null && own[k] == null));
        if (type.Contains("FloatingStaticMesh"))
        {
            var p = Merged(c, actor);
            var e = Entry("floating");
            e["movement"] = p["Movement"]?.DeepClone(); e["frequency"] = p["Frequency"]?.DeepClone(); e["rotation"] = p["Rotation"]?.DeepClone();
            e["defaults_from_class"] = FromClass(p, "Movement", "Frequency", "Rotation");
            e["absent_note"] = "a value absent here is absent on the actor and on its class default object";
            e["mesh_components"] = new JArray(comps.Where(x => ((string)x["Type"] ?? "").EndsWith("StaticMeshComponent") && c.Ids.ContainsKey(x)).Select(x => c.Ids[x]));
            e["properties"] = p;
            c.Animated.Add(e);
        }
        else if (type.Contains("FlickLight") || type.Contains("FlickerLight"))
        {
            var p = Merged(c, actor);
            var e = Entry("flicker");
            e["preset"] = PackageOf(p["Preset"]) is { } pp ? StripIndex(pp) : null;
            foreach (var (k, n) in new[] { ("BaseIntensityScale", "base_intensity_scale"), ("IntensityCurveScale", "intensity_curve_scale"), ("FlickSpeedScale", "flick_speed_scale"), ("CurrentBaseIntensity", "current_base_intensity") })
                e[n] = p[k]?.DeepClone();
            e["defaults_from_class"] = FromClass(p, "BaseIntensityScale", "IntensityCurveScale", "FlickSpeedScale", "CurrentBaseIntensity", "Preset");
            e["preset_data"] = Preset(c, (string)e["preset"]);
            e["light"] = comps.FirstOrDefault(x => ((string)x["Type"] ?? "").EndsWith("LightComponent")) is { } lc && c.Ids.ContainsKey(lc) ? c.Ids[lc] : null;
            e["properties"] = p;
            c.Animated.Add(e);
        }
        else if (type.Contains("Swing") && type.EndsWith("_C"))
        {
            var e = Entry("swing");
            e["reproducible"] = false;
            e["note"] = "rope / swing simulation in the blueprint's ReceiveTick, reacting to the player";
            e["properties"] = Merged(c, actor);
            c.Animated.Add(e);
        }
        else if (type.Contains("LevelSequenceActor"))
        {
            var e = Entry("sequence");
            e["properties"] = Merged(c, actor);
            c.Animated.Add(e);
        }
        foreach (var comp in comps)
        {
            string ct = (string)comp["Type"] ?? "";
            if (ct.EndsWith("SkeletalMeshComponent") && (type == "SkeletalMeshActor" || Prop(c, comp, "AnimationData") != null))
            {
                var p = Merged(c, comp);
                var ad = p["AnimationData"] as JObject;
                string animPkg = PackageOf(ad?["AnimToPlay"]) is { } ap ? StripIndex(ap) : null;
                if (animPkg != null) c.Animations.Add(animPkg);
                var e = Entry("posed_skeletal");
                e["component"] = c.Ids.TryGetValue(comp, out var cid) ? cid : null;
                e["mesh"] = PackageOf(p["SkeletalMesh"] ?? p["SkinnedAsset"]) is { } mp ? StripIndex(mp) : null;
                e["animation_mode"] = p["AnimationMode"]?.DeepClone();
                e["animation"] = animPkg;
                e["animation_file"] = animPkg != null ? animPkg + ".ueanim" : null;
                e["saved_position"] = ad?["SavedPosition"]?.DeepClone();
                e["playing"] = (bool?)ad?["bSavedPlaying"];
                e["looping"] = (bool?)ad?["bSavedLooping"];
                e["note"] = animPkg == null ? "no animation: the reference pose" : (bool?)ad?["bSavedPlaying"] == true ? "plays in game" : "a pose frozen at saved_position (s)";
                c.Animated.Add(e);
            }
            else if (ct.EndsWith("MovementComponent") || ct is "TimelineComponent" || ct.Contains("Rotating"))
            {
                var e = Entry("movement");
                e["component"] = (string)comp["Name"]; e["component_type"] = ct;
                e["properties"] = Merged(c, comp);
                c.Animated.Add(e);
            }
        }
    }

    /// <summary>A flicker preset (KuroFlickerLightPreset): its properties, and the keys of every float curve it points at
    /// or holds inline.</summary>
    static JObject Preset(Ctx c, string pkg)
    {
        var arr = c.P.Load(pkg);
        var o = arr?.OfType<JObject>().FirstOrDefault();
        if (o == null) return null;
        var props = o["Properties"] as JObject ?? new JObject();
        var curves = new JObject();
        foreach (var prop in props.Properties())
        {
            // a curve property holds its keys inline (FRuntimeFloatCurve: {bUseCurve, Curve: {EditorCurveData: {Keys}, ExternalCurve}})
            // or points at a CurveFloat asset; any depth
            var entry = new JObject();
            if (prop.Value is JObject po && po["bUseCurve"] != null) entry["use_curve"] = po["bUseCurve"].DeepClone();
            foreach (var t in (prop.Value as JContainer)?.DescendantsAndSelf().OfType<JProperty>() ?? Enumerable.Empty<JProperty>())
            {
                if (t.Name == "Keys" && t.Value is JArray keys && entry["keys"] == null) { entry["keys"] = keys.DeepClone(); entry["path"] = t.Path; }
                else if (t.Value is JObject r && ((string)r["ObjectName"] ?? "").StartsWith("CurveFloat'") && PackageOf(r) is { } cp && entry["curve"] == null)
                {
                    var co = c.P.Load(StripIndex(cp))?.OfType<JObject>().FirstOrDefault(x => (string)x["Type"] == "CurveFloat");
                    entry["curve"] = StripIndex(cp);
                    entry["curve_keys"] = co?["Properties"]?["FloatCurve"]?["Keys"]?.DeepClone();
                }
            }
            if (prop.Value is JObject r0 && ((string)r0["ObjectName"] ?? "").StartsWith("CurveFloat'") && PackageOf(r0) is { } cp0 && entry["curve"] == null)
            {
                var co = c.P.Load(StripIndex(cp0))?.OfType<JObject>().FirstOrDefault(x => (string)x["Type"] == "CurveFloat");
                entry["curve"] = StripIndex(cp0);
                entry["curve_keys"] = co?["Properties"]?["FloatCurve"]?["Keys"]?.DeepClone();
            }
            if (entry.Count > 0) curves[prop.Name] = entry;
        }
        return new JObject { ["type"] = o["Type"]?.DeepClone(), ["properties"] = props.DeepClone(), ["curves"] = curves };
    }

    // ------------------------------------------------------------------ properties through the archetype chain

    /// <summary>instances[]: the shadow and cull values the game uses for the list. A value the asset does not store is the
    /// engine default (a mesh component casts shadow; no cull distance; drawn in the main pass).</summary>
    static void InstanceShadowCull(Ctx c, JObject comp, JObject common)
    {
        bool B(string n, bool d) => (bool?)Prop(c, comp, n) ?? d;
        double D(string n) => (double?)Prop(c, comp, n) ?? 0;
        common["cast_shadow"] = B("CastShadow", true);
        common["cast_shadow_cinematic"] = B("bCastShadowInCinematicQuality", false);   // shadow only at the cinematic setting
        common["cast_far_shadow"] = B("bCastFarShadow", false);
        common["render_in_main_pass"] = B("bRenderInMainPass", true);                   // false: drawn into shadows only
        common["shadow_lod"] = Prop(c, comp, "KuroFoliageForceShadowLOD")?.DeepClone();   // the mesh LOD its shadow uses
        common["cull_start_cm"] = D("InstanceStartCullDistance");
        common["cull_end_cm"] = D("InstanceEndCullDistance");                             // 0: no cull distance of its own
        common["kuro_cull_type"] = (string)Prop(c, comp, "KuroCullingType") is { } ct ? ct.Substring(ct.LastIndexOf(':') + 1) : null;   // engine.foliage_cull_cm band
        common["tags"] = Prop(c, comp, "ComponentTags")?.DeepClone() ?? new JArray();
        common["foliage_type"] = FoliageTypeOf(c, comp);
        if (B("bEnableDensityScalingLOD", false))
        {
            JToken V(string n) => Prop(c, comp, n) is JObject o ? o["Value"]?.DeepClone() : null;
            common["density_lod"] = new JObject { ["high"] = V("FoliageDensityHighLOD"), ["middle"] = V("FoliageDensityMiddleLOD"), ["low"] = V("FoliageDensityLowLOD") };
        }
    }

    /// <summary>The foliage type a foliage list was painted with: the owning foliage actor maps each type to its list.</summary>
    static string FoliageTypeOf(Ctx c, JObject comp)
    {
        if (c.P.Resolve(comp["Outer"]) is not JObject actor || actor["FoliageInfos"] is not JObject infos) return null;
        string tail = "." + (string)comp["Name"] + "'";
        foreach (var kv in infos)
        {
            string co = (string)kv.Value?["Implementation"]?["Component"]?["ObjectName"];
            if (co == null || !co.EndsWith(tail, StringComparison.Ordinal)) continue;
            int a = kv.Key.IndexOf('\''), b = kv.Key.LastIndexOf('\'');
            string path = a >= 0 && b > a ? kv.Key.Substring(a + 1, b - a - 1) : kv.Key;
            return StripIndex(path);
        }
        return null;
    }

    static IEnumerable<JObject> Chain(Ctx c, JObject o)
    {
        for (int i = 0; o != null && i < 8; i++)
        {
            yield return o;
            o = c.P.Resolve(o["Template"]);
        }
    }

    static JToken Prop(Ctx c, JObject o, string name) => PropWithSource(c, o, name).value;

    static (JToken value, string source) PropWithSource(Ctx c, JObject o, string name)
    {
        int k = 0;
        foreach (var x in Chain(c, o))
        {
            var v = x["Properties"]?[name];
            if (v != null && v.Type != JTokenType.Null) return (v, k == 0 ? "level" : "bp_class_default");
            k++;
        }
        return (null, null);
    }

    /// <summary>The properties of o with its archetype chain under them (an instance value wins).</summary>
    static JObject Merged(Ctx c, JObject o)
    {
        if (o == null) return null;
        var list = Chain(c, o).ToList();
        var m = new JObject();
        for (int i = list.Count - 1; i >= 0; i--)
            if (list[i]["Properties"] is JObject p)
                foreach (var prop in p.Properties()) m[prop.Name] = prop.Value.DeepClone();
        return m;
    }

    static IEnumerable<string> Refs(JToken t)
    {
        if (t is JObject o)
        {
            if ((string)o["ObjectPath"] is { } op) yield return op;
            if ((string)o["AssetPathName"] is { } ap && ap != "None") yield return Rules.Normalize(ap, out _) ?? ap;
            foreach (var p in o.Properties()) foreach (var r in Refs(p.Value)) yield return r;
        }
        else if (t is JArray a) foreach (var x in a) foreach (var r in Refs(x)) yield return r;
    }

    // ------------------------------------------------------------------ meshes and materials

    /// <summary>The object's own name when a reference points at an object that is not its package's main asset (an HLOD
    /// cell's baked mesh, material instance or texture, stored inside the cell package); null for an ordinary asset.</summary>
    internal static string InnerName(JToken reference, string package)
    {
        string on = (string)reference?["ObjectName"];
        if (string.IsNullOrEmpty(on) || package == null) return null;
        int q = on.IndexOf('\'');
        if (q >= 0) { int q2 = on.LastIndexOf('\''); on = on.Substring(q + 1, (q2 > q ? q2 : on.Length) - q - 1); }
        on = on.Substring(Math.Max(on.LastIndexOf('.'), on.LastIndexOf(':')) + 1);
        return on.Length == 0 || string.Equals(on, Leaf(package), StringComparison.OrdinalIgnoreCase) ? null : on;
    }

    internal static JToken AddMesh(Ctx c, JToken meshRef)
    {
        string p = PackageOf(meshRef);
        if (p == null) return null;
        p = StripIndex(p);
        string inner = InnerName(meshRef, p);
        string key = inner == null ? p : p + ":" + inner;
        if (!c.MeshIndex.TryGetValue(key, out int i))
        {
            i = c.Meshes.Count; c.MeshIndex[key] = i;
            var m = new JObject { ["package"] = p };
            if (inner != null) m["object"] = inner;   // inside the package: its files are <package>/<object>.uemodel
            m["file"] = null; m["lod_count"] = null; m["slots"] = new JArray();
            c.Meshes.Add(m);
        }
        return i;
    }

    internal static int? AddMaterial(Ctx c, string p, string inner = null)
    {
        if (p == null) return null;
        p = StripIndex(p);
        string key = inner == null ? p : p + ":" + inner;
        if (!c.MaterialIndex.TryGetValue(key, out int i))
        {
            i = c.Materials.Count; c.MaterialIndex[key] = i;
            var m = new JObject { ["package"] = p };
            if (inner != null) m["object"] = inner;   // a material instance inside another package (its JSON is that package's)
            c.Materials.Add(m);
        }
        return i;
    }

    /// <summary>The placement's own vertex colours, one entry per LOD that has them: lod, vertices, rgba8 (base64, 4 bytes a
    /// vertex, R G B A, in the mesh LOD's vertex order), distinct (how many different colours); null when it has none.</summary>
    static JArray OverrideColors(JObject comp)
    {
        if (comp["LODData"] is not JArray lods) return null;
        var arr = new JArray();
        for (int l = 0; l < lods.Count; l++)
        {
            if (lods[l]?["OverrideVertexColors"] is not JObject o || (string)o["RGBA8"] is not { Length: > 0 } b64) continue;
            var bytes = Convert.FromBase64String(b64);
            var distinct = new HashSet<int>();
            for (int v = 0; v + 3 < bytes.Length; v += 4) distinct.Add(BitConverter.ToInt32(bytes, v));
            arr.Add(new JObject { ["lod"] = l, ["vertices"] = bytes.Length / 4, ["rgba8"] = b64, ["distinct"] = distinct.Count });
        }
        return arr.Count > 0 ? arr : null;
    }

    static JArray Overrides(Ctx c, JObject comp)
    {
        var arr = new JArray();
        foreach (var m in Prop(c, comp, "OverrideMaterials") as JArray ?? new JArray()) arr.Add(Material(c, m));
        return arr;
    }

    /// <summary>One material slot of a landscape component: its material instance chain inside the cell package, followed to
    /// the first material outside it (root_material, added to materials[]). blend_mode is the nearest override (null: the
    /// root's own); visibility_mask = the chain was built with the visibility (hole) layer; parameters = the chain's own
    /// values, the nearest instance winning; terrain_layers = the weightmap layers the chain was built for.</summary>
    static JObject LandscapeSlot(Ctx c, JToken r)
    {
        if (r == null || r.Type != JTokenType.Object) return null;   // an empty slot (null in MaterialInstances)
        string blend = null; bool vis = false, noTess = false;
        var scalar = new JObject(); var vector = new JObject(); var texture = new JObject(); var layers = new JArray();
        JToken rootRef = r; int depth = 0;
        for (var o = c.P.Resolve(r); o != null && (string)o["Type"] == "LandscapeMaterialInstanceConstant" && depth < 16; depth++)
        {
            var p = o["Properties"] as JObject ?? new JObject();
            if (depth == 0) noTess = (bool?)p["bDisableTessellation"] ?? false;
            blend ??= (string)p["BasePropertyOverrides"]?["BlendMode"];
            foreach (var v in p["ScalarParameterValues"] as JArray ?? new JArray())
                if ((string)v["ParameterInfo"]?["Name"] is { } nm && scalar[nm] == null) scalar[nm] = v["ParameterValue"]?.DeepClone();
            foreach (var v in p["VectorParameterValues"] as JArray ?? new JArray())
                if ((string)v["ParameterInfo"]?["Name"] is { } nm && vector[nm] == null) vector[nm] = v["ParameterValue"]?.DeepClone();
            foreach (var v in p["TextureParameterValues"] as JArray ?? new JArray())
                if ((string)v["ParameterInfo"]?["Name"] is { } nm && texture[nm] == null)
                    texture[nm] = PackageOf(v["ParameterValue"]) is { } tp ? StripIndex(tp) : (string)v["ParameterValue"]?["ObjectName"];
            foreach (var t in p["StaticParameters"]?["TerrainLayerWeightParameters"] as JArray ?? new JArray())
                if ((string)t["ParameterInfo"]?["Name"] is { } ln)
                {
                    if (ln == "__LANDSCAPE_VISIBILITY__") vis = true;
                    if (!layers.Any(x => (string)x == ln)) layers.Add(ln);
                }
            rootRef = p["Parent"];
            o = c.P.Resolve(rootRef);
        }
        string root = PackageOf(rootRef) is { } rp ? StripIndex(rp) : null;
        return new JObject
        {
            ["instance"] = (string)r?["ObjectName"], ["root_material"] = root, ["root_material_index"] = AddMaterial(c, root),
            ["blend_mode"] = blend, ["visibility_mask"] = vis, ["disable_tessellation"] = noTess, ["terrain_layers"] = layers,
            ["parameters"] = new JObject { ["scalar"] = scalar, ["vector"] = vector, ["texture"] = texture },
        };
    }

    /// <summary>A material reference -> its materials[] index, or for a MaterialInstanceDynamic in the level: {dynamic, parent, parameters}.</summary>
    internal static JToken Material(Ctx c, JToken r)
    {
        if (r == null || r.Type == JTokenType.Null) return null;
        var o = c.P.Resolve(r);
        if (o != null && (string)o["Type"] == "MaterialInstanceDynamic")
        {
            var p = o["Properties"] as JObject ?? new JObject();
            string parent = PackageOf(p["Parent"]) is { } pp ? StripIndex(pp) : null;
            // a dynamic instance is not exported as a package: its own texture values go with the assets on their own
            foreach (var tv in (p["TextureParameterValues"] as JArray ?? new JArray()).OfType<JObject>())
                if (PackageOf(tv["ParameterValue"] as JObject) is { } tp) c.ExtraTextures.Add(StripIndex(tp));
            return new JObject
            {
                ["dynamic"] = (string)r["ObjectName"], ["parent"] = AddMaterial(c, parent), ["parent_path"] = parent,
                ["scalar"] = p["ScalarParameterValues"]?.DeepClone(), ["vector"] = p["VectorParameterValues"]?.DeepClone(),
                ["texture"] = p["TextureParameterValues"]?.DeepClone(),
            };
        }
        string mp = PackageOf(r);
        return AddMaterial(c, mp, InnerName(r, mp != null ? StripIndex(mp) : null));
    }

    // ------------------------------------------------------------------ transforms

    static FTransform Local(Ctx c, JObject comp)
    {
        var l = Prop(c, comp, "RelativeLocation"); var rr = Prop(c, comp, "RelativeRotation"); var s = Prop(c, comp, "RelativeScale3D");
        var loc = l is JObject lo ? new FVector((float)lo["X"], (float)lo["Y"], (float)lo["Z"]) : FVector.ZeroVector;
        var q = rr is JObject ro ? Quat((double)ro["Pitch"], (double)ro["Yaw"], (double)ro["Roll"]) : FQuat.Identity;
        var sc = s is JObject so ? new FVector((float)so["X"], (float)so["Y"], (float)so["Z"]) : FVector.OneVector;
        return new FTransform(q, loc, sc);
    }

    static FTransform World(Ctx c, JObject comp, FTransform lt)
    {
        if (c.World.TryGetValue(comp, out var w)) return w;
        c.World[comp] = FTransform.Identity;   // a cycle stops here
        var local = Local(c, comp);
        var parent = c.P.Resolve(Prop(c, comp, "AttachParent"));
        if (Prop(c, comp, "AttachSocketName") is JValue sv && (string)sv is { } sn && sn != "None") c.Sockets++;
        FTransform result;
        if (parent == null) result = local * lt;
        else
        {
            var pw = World(c, parent, lt);
            string socket = Prop(c, comp, "AttachSocketName") is JValue sv2 && (string)sv2 is { } sn2 && sn2 != "None" ? sn2 : null;
            if (socket != null && SocketTransform(c, parent, socket) is { } st)
            {
                result = local * st * pw;
                c.SocketResolved[comp] = true; c.SocketsResolved++;
            }
            else
            {
                if (socket != null) c.SocketResolved[comp] = false;
                result = local * pw;
            }
            bool absL = (bool?)Prop(c, comp, "bAbsoluteLocation") == true, absR = (bool?)Prop(c, comp, "bAbsoluteRotation") == true, absS = (bool?)Prop(c, comp, "bAbsoluteScale") == true;
            if (absL || absR || absS)
            {
                c.Absolute++;
                if (absL) result.Translation = local.Translation;
                if (absR) result.Rotation = local.Rotation;
                if (absS) result.Scale3D = local.Scale3D;
            }
        }
        result.Rotation = Unit(result.Rotation);
        return c.World[comp] = result;
    }

    /// <summary>FRotator::Quaternion of UE 4.26 in double precision (CUE4Parse's is approximate: |q| = 0.9983 for a 90 degree
    /// yaw, which its own Normalize tolerates), then made unit length.</summary>
    internal static FQuat Quat(double pitch, double yaw, double roll)
    {
        const double d = Math.PI / 360.0;
        double sp = Math.Sin(pitch * d), cp = Math.Cos(pitch * d), sy = Math.Sin(yaw * d), cy = Math.Cos(yaw * d), sr = Math.Sin(roll * d), cr = Math.Cos(roll * d);
        return Unit(new FQuat((float)(cr * sp * sy - sr * cp * cy), (float)(-cr * sp * cy - sr * cp * sy),
                              (float)(cr * cp * sy - sr * sp * cy), (float)(cr * cp * cy + sr * sp * sy)));
    }

    /// <summary>Exactly unit length (FQuat.Normalize skips a quaternion within its tolerance).</summary>
    internal static FQuat Unit(FQuat q)
    {
        double n = Math.Sqrt((double)q.X * q.X + (double)q.Y * q.Y + (double)q.Z * q.Z + (double)q.W * q.W);
        return n > 1e-12 ? new FQuat((float)(q.X / n), (float)(q.Y / n), (float)(q.Z / n), (float)(q.W / n)) : FQuat.Identity;
    }

    // ------------------------------------------------------------------ sockets

    static readonly Dictionary<string, FTransform?> SocketCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The socket's transform in its mesh's component space: a static mesh socket from the mesh; on a skeletal mesh a
    /// socket of the mesh or of its skeleton (relative to its bone), else a bone of that name; bones in the REFERENCE pose
    /// (an animated pose in game may differ). Null when the socket cannot be found.</summary>
    static FTransform? SocketTransform(Ctx c, JObject parentComp, string socket)
    {
        string type = (string)parentComp["Type"] ?? "";
        bool skeletal = type.EndsWith("SkeletalMeshComponent") || type.EndsWith("PoseableMeshComponent");
        var meshRef = skeletal ? Prop(c, parentComp, "SkeletalMesh") ?? Prop(c, parentComp, "SkinnedAsset") : Prop(c, parentComp, "StaticMesh");
        string mesh = PackageOf(meshRef) is { } mp ? StripIndex(mp) : null;
        if (mesh == null || c.Prov == null) return null;
        string key = mesh + "|" + socket;
        lock (SocketCache)
            if (SocketCache.TryGetValue(key, out var hit)) return hit;
        FTransform? result = null;
        try
        {
            string obj = mesh + "." + Leaf(mesh);
            if (!skeletal)
            {
                var sm = c.Prov.LoadPackageObject<UStaticMesh>(obj);
                foreach (var sp in sm.Sockets ?? Array.Empty<CUE4Parse.UE4.Objects.UObject.FPackageIndex>())
                    if (sp.TryLoad<UStaticMeshSocket>(out var so) && string.Equals(so.SocketName.Text, socket, StringComparison.OrdinalIgnoreCase))
                    { result = new FTransform(Quat(so.RelativeRotation.Pitch, so.RelativeRotation.Yaw, so.RelativeRotation.Roll), so.RelativeLocation, so.RelativeScale); break; }
            }
            else
            {
                var skm = c.Prov.LoadPackageObject<USkeletalMesh>(obj);
                var refSkel = skm.ReferenceSkeleton;
                var sockets = (skm.Sockets ?? Array.Empty<CUE4Parse.UE4.Objects.UObject.FPackageIndex>()).ToList();
                if (skm.Skeleton.TryLoad<USkeleton>(out var skel)) sockets.AddRange(skel.Sockets ?? Array.Empty<CUE4Parse.UE4.Objects.UObject.FPackageIndex>());
                FTransform? Bone(string name)
                {
                    if (refSkel == null || !refSkel.FinalNameToIndexMap.TryGetValue(name, out int i)) return null;
                    var t = refSkel.FinalRefBonePose[i];
                    var g = new FTransform(Unit(t.Rotation), t.Translation, t.Scale3D);
                    for (int p2 = refSkel.FinalRefBoneInfo[i].ParentIndex; p2 >= 0; p2 = refSkel.FinalRefBoneInfo[p2].ParentIndex)
                    {
                        var pt = refSkel.FinalRefBonePose[p2];
                        g = g * new FTransform(Unit(pt.Rotation), pt.Translation, pt.Scale3D);
                        g.Rotation = Unit(g.Rotation);
                    }
                    return g;
                }
                foreach (var sp in sockets)
                    if (sp.TryLoad<USkeletalMeshSocket>(out var so) && string.Equals(so.SocketName.Text, socket, StringComparison.OrdinalIgnoreCase))
                    {
                        if (Bone(so.BoneName.Text) is { } b)
                            result = new FTransform(Quat(so.RelativeRotation.Pitch, so.RelativeRotation.Yaw, so.RelativeRotation.Roll), so.RelativeLocation, so.RelativeScale) * b;
                        break;
                    }
                result ??= Bone(socket);
            }
            if (result is { } r0) { r0.Rotation = Unit(r0.Rotation); result = r0; }
        }
        catch (Exception) { result = null; }
        lock (SocketCache) SocketCache[key] = result;
        return result;
    }

    internal static FTransform FromJson(JObject t)
    {
        var r = t["Rotation"]; var tr = t["Translation"]; var s = t["Scale3D"];
        var q = r != null ? Unit(new FQuat((float)r["X"], (float)r["Y"], (float)r["Z"], (float)r["W"])) : FQuat.Identity;
        return new FTransform(q, tr != null ? new FVector((float)tr["X"], (float)tr["Y"], (float)tr["Z"]) : FVector.ZeroVector,
                              s != null ? new FVector((float)s["X"], (float)s["Y"], (float)s["Z"]) : FVector.OneVector);
    }

    internal static JObject T(FTransform t) => new()
    {
        ["location"] = new JArray(R(t.Translation.X), R(t.Translation.Y), R(t.Translation.Z)),
        ["rotation"] = new JArray(R(t.Rotation.X, 7), R(t.Rotation.Y, 7), R(t.Rotation.Z, 7), R(t.Rotation.W, 7)),
        ["scale"] = new JArray(R(t.Scale3D.X), R(t.Scale3D.Y), R(t.Scale3D.Z)),
    };

    static double R(float v, int digits = 4) => Math.Round(v, digits);
}
