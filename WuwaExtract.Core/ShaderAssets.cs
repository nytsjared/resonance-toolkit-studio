using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse_Conversion.Options;
using CUE4Parse_Conversion.Textures;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>"Export Shader Assets": the textures the addon's shaders need that no character
/// export brings, read from the addon's data/shader_assets.json (folders, packages, defaults, template_only), exported with
/// their .json, plus the atlases built from them and a manifest (Client/Content/Aki/WW_ShaderAssets.json).
/// - Textures below CharacterCubeMaps get every mip (_MIP&lt;n&gt;.png; cubes: .exr + .mip&lt;n&gt;.exr).
/// - Matcap atlas per T_MC_premake*_D (WW_Matcap.md 6.2, Build/build_matcap_atlas.py): 1104 x 528 RGBA8, 8-px gutter, mips
///   0-5, from the exported _MIP0 .. _MIP5 PNGs, bytes as stored (unassociated alpha) -> &lt;texture&gt;_Atlas.png.
/// - Cube atlas per T_Env_*_CUBE (Build/build_cube_atlas.py, CubeAtlas/atlas_manifest.json): 462 x 396 OpenEXR half RGB,
///   cell 66, 7 levels, faces +X -X +Y -Y +Z -Z (D3D order, rows top-down as stored), clamp-to-edge gutters, from the cube
///   texture's own faces -> &lt;texture&gt;_Atlas.exr.
/// - Volume atlas per VolumeTexture in the list, any folder (M_VlomeCloud_VFX
///   vlomecloud_cases.py atlas_from_volume): mip 0 slices in C = S / 8 columns x 8 rows of (S + 2)-texel tiles with a wrap
///   gutter, 8-bit as stored (grey R for an SDF, else RGB) -> &lt;texture&gt;_atlas.png.
/// - Cube face strip per `atlases` key of the list ending in _FaceAtlas.png / _FaceAtlas.exr (M_Stars FORK_CUBE_ATLAS.md): the
///   TextureCube named by the key minus that suffix, first mip with data, faces +X -X +Y -Y +Z -Z left to right, rows as
///   stored, no gutter; 8-bit RGB PNG for 8-bit sources, half RGB EXR for float -> the key's path, plus a .json sidecar.
/// - Scene textures (list sections `scene` and `scene_defaults`: what the world shaders and the map import read that a map
///   export does not write) go through the map export's capped path: &lt;texture&gt;_max&lt;N&gt;.png + &lt;texture&gt;_max&lt;N&gt;.json with
///   the effective `srgb` (N = the list's `scene_max_texture`, default 2048). Cubes and float textures are written as the
///   map export writes them: equirect float &lt;texture&gt;.exr + .mip&lt;n&gt;.exr + .exr.json; data assets as their JSON.
/// - `optional_folders` (large sets, e.g. the rain-shelter height tiles) are exported whole only when asked
///   (withOptional), plain, float textures as .exr.
/// - Weathers (Weathers.cs): every weather a weather library offers, its data asset as package JSON, plus the index
///   Client/Content/Aki/WW_Weathers.json.</summary>
public static class ShaderAssets
{
    public const string ManifestFile = "Client/Content/Aki/WW_ShaderAssets.json";
    public const string Format = "wuwa.shader_assets";
    public const int Version = 2;   // 2: per-block records (blocks{}), blocksRun
    /// <summary>Folders the list may name that are not exported whole (the request: Render/Common is 475 MB; its textures come
    /// through `defaults` / `packages`).</summary>
    public static readonly string[] NotWhole = { "Client/Content/Aki/Render/Common" };
    const string CubeMapsFolder = "/CharacterCubeMaps/";
    const int MatcapW = 1104, MatcapH = 528, MatcapGutter = 8, MatcapLevels = 6;
    const int CubeCell = 66, CubeLevels = 7, CubeFaces = 6;

    public record Result(int Packages, int Exported, List<string> Missing, Dictionary<string, (string from, string md5)> Atlases,
                         List<string> AtlasProblems, string Manifest, int Errors, int Warnings, int Scene = 0, List<string> OptionalFolders = null,
                         List<string> BlocksRun = null);

    /// <summary>The list's scene packages (`scene`, `scene_defaults`), written through the capped path.</summary>
    public static List<string> ScenePackages(JObject list)
    {
        var set = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in new[] { "scene", "scene_defaults" })
            foreach (var p in Keys(list[key]))
                set.Add(Rules.Normalize(p, out _) ?? p.Trim('/'));
        return set.ToList();
    }

    /// <summary>The list's optional folders (exported whole only when asked).</summary>
    public static List<string> OptionalFolders(JObject list) => Keys(list["optional_folders"]).Select(f => f.Trim('/')).ToList();

    /// <summary>The optional folders of a list file, with what the list says of each; empty when it has none or cannot be read.</summary>
    public static List<(string folder, string note)> OptionalFoldersOf(string listPath)
    {
        try
        {
            var list = JObject.Parse(File.ReadAllText(listPath, Encoding.UTF8));
            return list["optional_folders"] is JObject o ? o.Properties().Select(p => (p.Name.Trim('/'), (string)p.Value)).ToList()
                : OptionalFolders(list).Select(f => (f, (string)null)).ToList();
        }
        catch (Exception) { return new(); }
    }

    /// <summary>Every package below a folder (no NotWhole check).</summary>
    static IEnumerable<string> FolderPackages(IFileProvider prov, string folder)
    {
        string prefix = folder.Trim('/') + "/";
        return prov.Files.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase))
            .Select(k => k.Substring(0, k.Length - ".uasset".Length)).Distinct(StringComparer.OrdinalIgnoreCase);   // a package a patch archive replaces is listed once per archive
    }

    /// <summary>The packages a list names: folders (whole, minus NotWhole), packages, defaults, template_only.</summary>
    public static (List<string> packages, List<string> skippedFolders, JObject list) Packages(IFileProvider prov, string listPath)
    {
        var list = JObject.Parse(File.ReadAllText(listPath, Encoding.UTF8));
        var set = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var skipped = new List<string>();
        foreach (var folder in Keys(list["folders"]))
        {
            string f = folder.Trim('/');
            if (NotWhole.Any(n => n.Equals(f, StringComparison.OrdinalIgnoreCase))) { skipped.Add(f); continue; }
            string prefix = f + "/";
            foreach (var k in prov.Files.Keys)
                if (k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase))
                    set.Add(k.Substring(0, k.Length - ".uasset".Length));
        }
        foreach (var key in new[] { "packages", "defaults", "template_only" })
            foreach (var p in Keys(list[key]))
                set.Add(Rules.Normalize(p, out _) ?? p.Trim('/'));
        return (set.ToList(), skipped, list);
    }

    /// <summary>A list section's package names: an object's keys, an array's strings (or its objects' "package").</summary>
    static IEnumerable<string> Keys(JToken t) => t switch
    {
        JObject o => o.Properties().Select(p => p.Name),
        JArray a => a.Select(x => x.Type == JTokenType.String ? (string)x : (string)x["package"]).Where(x => !string.IsNullOrEmpty(x)),
        _ => Enumerable.Empty<string>(),
    };

    /// <summary>The list's `icons`: the game's own icons the add-on shows on its panels, one PNG per package at the package's path.
    /// Always written again, so a game update is picked up. One that cannot be read costs only the picture (the add-on shows
    /// Blender's icon there), so it is logged and recorded but is no error of the run.</summary>
    static (int written, List<string> notRead) WriteIcons(IFileProvider prov, string exportRoot, IEnumerable<string> icons, Action<string> log, CancellationToken cancel, Action<string> step)
    {
        int written = 0;
        var notRead = new List<string>();
        foreach (var icon in icons)
        {
            cancel.ThrowIfCancellationRequested();
            step(icon);
            string p = icon.Replace('\\', '/').Trim('/'), why = "not a readable picture";
            GameIcons.Picture pic = null;
            try { pic = GameIcons.ReadPackage(prov, p); }
            catch (Exception x) { why = x.Message.Split('\n')[0].Trim(); }
            if (pic == null) { notRead.Add(p); log?.Invoke($"shader assets: icon {p}: {why}"); continue; }
            string target = Path.Combine(exportRoot, (p + ".png").Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            Png.WriteRgba8(target, pic.Width, pic.Height, pic.Rgba);
            written++;
        }
        log?.Invoke($"shader assets: {written} add-on icons written, {notRead.Count} not read");
        return (written, notRead);
    }

    // ------------------------------------------------------------------ blocks

    /// <summary>The parts of an export run, each chosen on its own:
    /// - character: the list's folders / packages / defaults / template_only, with the matcap, cube and volume atlases;
    /// - world: the list's scene / scene_defaults (capped path), with the cube face strips of the list's atlases;
    /// - lighting: the game's weathers (Weathers.cs, WW_Weathers.json) and every data asset below LightingFolders, as JSON;
    /// - icons: the list's icons, one PNG each (the game's own icons the add-on's panels show);
    /// - optional: the list's optional_folders, whole, plus the scene entries that sit inside them.
    /// A run keeps the manifest records of the blocks it did not run.</summary>
    public static class Blocks
    {
        public const string Character = "character", World = "world", Lighting = "lighting", Luts = "luts", Icons = "icons", Optional = "optional";
        public static readonly string[] All = { Character, World, Lighting, Luts, Icons, Optional };
        public static readonly string[] Default = { Character, World, Lighting, Luts, Icons };
        public static readonly Dictionary<string, string> Labels = new()
        {
            [Character] = "Character shaders", [World] = "World shaders", [Lighting] = "Lighting and weather data", [Luts] = "Colour grading LUTs", [Icons] = "Add-on icons", [Optional] = "Optional folders",
        };
    }

    /// <summary>Folders exported whole by the lighting block, data assets only (no textures): the per-region time-of-day hour
    /// assets and their configs, overrides and regional weathers.</summary>
    public static readonly string[] LightingFolders = { "Client/Content/Aki/Render/DefaultGI/LevelGIData" };

    /// <summary>Colour grading look-up tables (the luts block): every texture of these folders whose texture group is the colour
    /// look-up table group, plus the single tables below (the game's default and neutral tables, the character shadow table).</summary>
    public static readonly string[] LutFolders = { "Client/Content/Aki/Scene/LUT", "Client/Content/Aki/Scene/UIRes/CameraFilter" };
    public static readonly string[] LutPackages =
    {
        "Client/Content/Aki/Render/Common/KurolLut_01", "Client/Content/Aki/Render/Common/UENeutralLut",
        "Client/Content/Aki/Character/Textures/LUT/LUT_Common_Default_Shadow",
    };

    /// <summary>The luts block's candidates (folders and single tables that exist); each is checked for the texture group when exported.</summary>
    static List<string> LutCandidates(IFileProvider prov) =>
        LutFolders.SelectMany(f => FolderPackages(prov, f)).Concat(LutPackages.Where(p => prov.TryGetGameFile(p, out _)))
                  .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>True when the package holds a 2D texture in the colour look-up table texture group.</summary>
    static bool IsLutTexture(IFileProvider prov, string pkg)
    {
        try { return prov.LoadPackage(pkg).GetExports().OfType<UTexture2D>().Any(t => t.LODGroup == TextureGroup.TEXTUREGROUP_ColorLookupTable); }
        catch (Exception) { return false; }
    }

    static bool InFolder(string pkg, IEnumerable<string> folders) => folders.Any(f => pkg.StartsWith(f.Trim('/') + "/", StringComparison.OrdinalIgnoreCase));

    /// <summary>How many packages each block would export for a list (the dialog's counts); lighting counts its folders'
    /// non-texture packages, not the weathers.</summary>
    public static Dictionary<string, int> BlockCounts(IFileProvider prov, string listPath)
    {
        var (packages, _, list) = Packages(prov, listPath);
        var optional = OptionalFolders(list);
        var scene = ScenePackages(list);
        return new Dictionary<string, int>
        {
            [Blocks.Character] = packages.Count,
            [Blocks.Icons] = Keys(list["icons"]).Count(),
            [Blocks.World] = scene.Count(p => !InFolder(p, optional)),
            [Blocks.Lighting] = LightingFolders.Sum(f => FolderPackages(prov, f).Count(p => !IsTextureName(p))),
            [Blocks.Luts] = LutCandidates(prov).Count,
            [Blocks.Optional] = optional.Sum(f => FolderPackages(prov, f).Count()) + scene.Count(p => InFolder(p, optional)),
        };
    }

    /// <summary>Texture packages by name (T_ / TC_ / RT_): left out of the lighting block's whole-folder export.</summary>
    static bool IsTextureName(string pkg)
    {
        string leaf = pkg.Substring(pkg.LastIndexOf('/') + 1);
        return leaf.StartsWith("T_", StringComparison.OrdinalIgnoreCase) || leaf.StartsWith("TC_", StringComparison.OrdinalIgnoreCase) || leaf.StartsWith("RT_", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The block of an atlas entry of an older manifest (no per-block records): face strips are world, the rest character.</summary>
    static string LegacyAtlasBlock(string key) => (key.Contains("_FaceAtlas", StringComparison.OrdinalIgnoreCase) || key.Contains("_LutAtlas", StringComparison.OrdinalIgnoreCase)) ? Blocks.World : Blocks.Character;

    public static Result Run(IFileProvider prov, string exportRoot, string listPath, Action<string> log,
                             CancellationToken cancel = default, Action<ExtractProgress> progress = null, string gameVersion = null,
                             bool withOptional = false, IReadOnlyCollection<string> blocks = null, Action<int, int, string> overall = null)
    {
        using var imports = new ImportCache();   // packages several entries refer to are opened once
        exportRoot = Path.GetFullPath(exportRoot);
        Directory.CreateDirectory(exportRoot);
        var on = new HashSet<string>(blocks ?? Blocks.Default, StringComparer.OrdinalIgnoreCase);
        if (withOptional) on.Add(Blocks.Optional);
        foreach (var b in on.Where(b => !Blocks.All.Contains(b, StringComparer.OrdinalIgnoreCase)).ToList()) { log?.Invoke($"shader assets: unknown block '{b}' ignored"); on.Remove(b); }
        string now = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        var (packages, skipped, list) = Packages(prov, listPath);
        var optional = OptionalFolders(list);
        var allScene = ScenePackages(list);
        var scenePackages = allScene.Where(p => !InFolder(p, optional)).ToList();
        var optionalScene = allScene.Where(p => InFolder(p, optional)).ToList();
        int sceneCap = list["scene_max_texture"]?.Type == JTokenType.Integer ? (int)list["scene_max_texture"] : 2048;
        // overall progress (done, total, what): one step per package; the weathers add theirs as they come
        var icons = Keys(list["icons"]).ToList();
        int done = 0, total = (on.Contains(Blocks.Icons) ? icons.Count : 0) + (on.Contains(Blocks.Character) ? packages.Count : 0) + (on.Contains(Blocks.World) ? scenePackages.Count : 0)
                              + (on.Contains(Blocks.Lighting) ? LightingFolders.Sum(f => FolderPackages(prov, f).Count(p => !IsTextureName(p))) : 0)
                              + (on.Contains(Blocks.Luts) ? LutCandidates(prov).Count : 0)
                              + (on.Contains(Blocks.Optional) ? optional.Sum(f => FolderPackages(prov, f).Count()) + optionalScene.Count : 0);
        void Step(string what) { done++; overall?.Invoke(done, Math.Max(total, done), what); }
        void Phase(string what) => overall?.Invoke(done, Math.Max(total, done), what);
        log?.Invoke($"shader assets: blocks {string.Join(", ", Blocks.All.Where(on.Contains))}; {packages.Count} character packages, " +
                    $"{scenePackages.Count} world packages from {Path.GetFileName(listPath)}");
        foreach (var s in skipped) log?.Invoke($"shader assets: folder {s} not exported whole (only the textures the list names)");

        ChainExtractor Extractor(bool mips, int cap = 0) => new(prov, new ChainOptions
        {
            OutDir = exportRoot, MaxDepth = 0, WriteNiagaraTransforms = false, FollowBullets = false, FollowMontageSegments = false,
            ExportOptions = new ExportOptions(exportMaterials: false, exportAllTextureMips: mips), RewriteForMissingMips = mips, MaxTexture = cap,
            Log = log, Cancel = cancel, Progress = progress,
        });
        var records = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
        var atlases = new Dictionary<string, (string from, string md5)>(StringComparer.OrdinalIgnoreCase);
        var problems = new List<string>();
        var runMissing = new List<string>();
        int runExported = 0, runErrors = 0, runWarnings = 0;

        JObject Record(string block, int count, params ChainExtractor[] ex)
        {
            var missing = ex.SelectMany(e => e.Missing).Select(m => m.Reference).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var e in ex.SelectMany(e => e.Errors)) log?.Invoke($"error: {e.Package}: {e.Error}");
            foreach (var w in ex.SelectMany(e => e.Warnings)) log?.Invoke($"warning: {w.Package}: {w.Error}");
            foreach (var m in missing.Take(20)) log?.Invoke($"missing: {m}");
            int exported = ex.Sum(e => e.Exported.Count), errors = ex.Sum(e => e.Errors.Count), warnings = ex.Sum(e => e.Warnings.Count);
            runExported += exported; runErrors += errors; runWarnings += warnings; runMissing.AddRange(missing);
            return records[block] = new JObject
            {
                ["ran"] = now, ["game_version"] = gameVersion, ["packages"] = count, ["exported"] = exported,
                ["errors"] = errors, ["warnings"] = warnings, ["missing"] = new JArray(missing),
                ["atlases"] = new JObject(), ["atlasProblems"] = new JArray(),
            };
        }
        void Atlas(JObject rec, string key, string from, string md5)
        {
            atlases[key] = (from, md5);
            ((JObject)rec["atlases"])[key] = new JObject { ["from"] = from, ["md5"] = md5 };
        }
        void Problem(JObject rec, string text) { problems.Add(text); ((JArray)rec["atlasProblems"]).Add(text); }

        // ---- character: textures only, no references followed (MaxDepth 0); every mip below CharacterCubeMaps
        if (on.Contains(Blocks.Character))
        {
            var withMips = Extractor(true);
            var plain = Extractor(false);
            foreach (var p in packages)
            {
                cancel.ThrowIfCancellationRequested();
                (p.Contains(CubeMapsFolder, StringComparison.OrdinalIgnoreCase) ? withMips : plain).Run(p, "shader assets");
                Step(p);
            }
            // with every mip the exporter writes only <leaf>_MIP<n>.png: the plain <leaf>.png (= mip 0) is a copy of _MIP0
            foreach (var p in packages.Where(p => p.Contains(CubeMapsFolder, StringComparison.OrdinalIgnoreCase)))
            {
                string file = Path.Combine(exportRoot, p.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(file + "_MIP0.png") && !File.Exists(file + ".png")) File.Copy(file + "_MIP0.png", file + ".png");
            }
            Phase("character atlases");
            var rec = Record(Blocks.Character, packages.Count, withMips, plain);
            rec["notExportedWhole"] = new JArray(skipped);
            foreach (var p in packages)
            {
                string leaf = p.Substring(p.LastIndexOf('/') + 1);
                string dir = Path.Combine(exportRoot, p.Substring(0, p.LastIndexOf('/')).Replace('/', Path.DirectorySeparatorChar));
                try
                {
                    if (p.Contains(CubeMapsFolder, StringComparison.OrdinalIgnoreCase))
                    {
                        if (System.Text.RegularExpressions.Regex.IsMatch(leaf, @"^T_MC_premake\d*_D$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                        {
                            string target = Path.Combine(dir, leaf + "_Atlas.png");
                            var why = MatcapAtlas(dir, leaf, target);
                            if (why != null) { Problem(rec, $"{leaf}: {why}"); continue; }
                            Atlas(rec, Rel(exportRoot, target), p + " _MIP0-_MIP5.png", Md5(target));
                        }
                        else if (System.Text.RegularExpressions.Regex.IsMatch(leaf, @"^T_Env_\d+_CUBE$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                        {
                            string target = Path.Combine(dir, leaf + "_Atlas.exr");
                            var why = CubeAtlas(prov, p, leaf, target);
                            if (why != null) { Problem(rec, $"{leaf}: {why}"); continue; }
                            Atlas(rec, Rel(exportRoot, target), p + " (TextureCube faces, mips 0-6)", Md5(target));
                        }
                    }
                    else if (IsVolumeTextureJson(Path.Combine(dir, leaf + ".json")))
                    {   // a 2D slice atlas per VolumeTexture the list names
                        string target = Path.Combine(dir, leaf + "_atlas.png");
                        var why = VolumeAtlas(prov, p, leaf, target, out string from);
                        if (why != null) { Problem(rec, $"{leaf}: {why}"); continue; }
                        Atlas(rec, Rel(exportRoot, target), from, Md5(target));
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception x) { Problem(rec, $"{leaf}: {x.GetType().Name}: {x.Message}"); }
            }
        }

        // ---- icons: the pictures the add-on's panels show
        if (on.Contains(Blocks.Icons))
        {
            Phase("add-on icons");
            var (written, notRead) = WriteIcons(prov, exportRoot, icons, log, cancel, Step);
            runExported += written;
            records[Blocks.Icons] = new JObject
            {
                ["ran"] = now, ["game_version"] = gameVersion, ["packages"] = icons.Count, ["exported"] = written, ["notRead"] = new JArray(notRead),
            };
        }

        // ---- world: the map export's capped path (sidecar with the effective srgb); cubes / float as .exr; face strips
        if (on.Contains(Blocks.World))
        {
            var capped = Extractor(false, sceneCap);
            if (scenePackages.Count > 0) log?.Invoke($"shader assets: {scenePackages.Count} world packages (capped at {sceneCap})");
            foreach (var p in scenePackages)
            {
                cancel.ThrowIfCancellationRequested();
                capped.Run(p, "shader assets (world)");
                Step(p);
            }
            Phase("star atlases");
            var rec = Record(Blocks.World, scenePackages.Count, capped);
            rec["sceneMaxTexture"] = sceneCap;
            // cube face strips: every key of the list's `atlases` ending in _FaceAtlas.png / .exr names its TextureCube package
            // (the key minus that suffix); built from the package itself, whether or not it was exported
            foreach (var key in Keys(list["atlases"]))
            {
                string k = key.Replace('\\', '/').Trim('/');
                string suffix = k.EndsWith(FaceAtlasPng, StringComparison.OrdinalIgnoreCase) ? FaceAtlasPng
                              : k.EndsWith(FaceAtlasExr, StringComparison.OrdinalIgnoreCase) ? FaceAtlasExr : null;
                bool lut = suffix == null && k.EndsWith(LutAtlasPng, StringComparison.OrdinalIgnoreCase);
                if (lut) suffix = LutAtlasPng;
                if (suffix == null) continue;
                string p = k.Substring(0, k.Length - suffix.Length);
                p = Rules.Normalize(p, out _) ?? p;
                string leaf = p.Substring(p.LastIndexOf('/') + 1);
                try
                {
                    cancel.ThrowIfCancellationRequested();
                    string target = Path.Combine(exportRoot, (p + suffix).Replace('/', Path.DirectorySeparatorChar));
                    string from; var why = lut ? LutAtlas(prov, p, leaf, target, out from) : FaceAtlas(prov, p, leaf, target, out from);
                    if (why != null) { Problem(rec, $"{leaf}: {why}"); continue; }
                    Atlas(rec, Rel(exportRoot, target), from, Md5(target));
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception x) { Problem(rec, $"{leaf}: {x.GetType().Name}: {x.Message}"); }
            }
        }

        // ---- lighting: the game's weathers (WW_Weathers.json) and the lighting folders' data assets, as package JSON
        if (on.Contains(Blocks.Lighting))
        {
            var data = Extractor(false);
            Weathers.Result weathers = null;
            try { weathers = Weathers.Run(prov, exportRoot, p => { cancel.ThrowIfCancellationRequested(); data.Run(p, "shader assets (weather)"); total++; Step(p); }, log, gameVersion); }
            catch (OperationCanceledException) { throw; }
            catch (Exception x) { log?.Invoke($"weathers: not written: {x.GetType().Name}: {x.Message}"); }
            var folders = new JObject();
            int count = 0, textures = 0;
            foreach (var f in LightingFolders)
            {
                var inFolder = FolderPackages(prov, f).ToList();
                var texs = inFolder.Where(IsTextureName).ToList();
                textures += texs.Count;
                var regions = new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in inFolder.Except(texs))
                {
                    cancel.ThrowIfCancellationRequested();
                    data.Run(p, "shader assets (lighting)");
                    Step(p);
                    string rest = p.Substring(f.Trim('/').Length + 1);
                    string region = rest.Contains('/') ? rest.Substring(0, rest.IndexOf('/')) : "(top)";
                    regions[region] = regions.GetValueOrDefault(region) + 1;
                    count++;
                }
                log?.Invoke($"shader assets: lighting folder {f}: {inFolder.Count - texs.Count} data packages" + (texs.Count > 0 ? $", {texs.Count} textures left out" : ""));
                folders[f] = new JObject { ["packages"] = inFolder.Count - texs.Count, ["texturesLeftOut"] = texs.Count, ["regions"] = JObject.FromObject(regions) };
            }
            var rec = Record(Blocks.Lighting, count + (weathers?.Weathers ?? 0), data);
            rec["folders"] = folders;
            rec["weathers"] = weathers == null ? null : new JObject
            {
                ["index"] = Weathers.IndexFile, ["weathers"] = weathers.Weathers, ["exported"] = weathers.Exported, ["missing"] = new JArray(weathers.Missing),
            };
        }

        // ---- colour grading look-up tables: .png + .json each, bytes as stored (no colour conversion)
        if (on.Contains(Blocks.Luts))
        {
            var plain = Extractor(false);
            int count = 0, notLut = 0;
            var folders = new JObject();
            foreach (var p in LutCandidates(prov))
            {
                cancel.ThrowIfCancellationRequested();
                Step(p);
                if (!IsLutTexture(prov, p)) { notLut++; continue; }
                plain.Run(p, "shader assets (luts)");
                count++;
                string dir = p.Substring(0, p.LastIndexOf('/'));
                folders[dir] = ((int?)folders[dir] ?? 0) + 1;
            }
            log?.Invoke($"shader assets: {count} colour grading tables" + (notLut > 0 ? $", {notLut} other packages in their folders left out" : ""));
            var rec = Record(Blocks.Luts, count, plain);
            rec["folders"] = folders;
            rec["leftOut"] = notLut;
        }

        // ---- optional folders: whole, plain; their scene entries through the capped path
        var optionalDone = new List<string>();
        if (on.Contains(Blocks.Optional))
        {
            var plain = Extractor(false);
            var capped = Extractor(false, sceneCap);
            int count = 0;
            foreach (var f in optional)
            {
                var inFolder = FolderPackages(prov, f).ToList();
                log?.Invoke($"shader assets: optional folder {f}: {inFolder.Count} packages");
                foreach (var p in inFolder)
                {
                    cancel.ThrowIfCancellationRequested();
                    plain.Run(p, "shader assets (optional)");
                    Step(p);
                }
                count += inFolder.Count;
                optionalDone.Add(f);
            }
            foreach (var p in optionalScene)
            {
                cancel.ThrowIfCancellationRequested();
                capped.Run(p, "shader assets (optional, scene entry)");
                Step(p);
            }
            var rec = Record(Blocks.Optional, count + optionalScene.Count, plain, capped);
            rec["folders"] = new JArray(optionalDone);
        }
        else if (optional.Count > 0) log?.Invoke($"shader assets: optional folders not exported (block not ticked): {string.Join(", ", optional)}");
        foreach (var pr in problems) log?.Invoke($"atlas: {pr}");
        log?.Invoke($"shader assets: {atlases.Count} atlases");

        Phase("writing the manifest");
        // ---- manifest: this run's blocks, the earlier records of the others
        string mpath = Path.Combine(exportRoot, ManifestFile.Replace('/', Path.DirectorySeparatorChar));
        JObject prev = null;
        try { if (File.Exists(mpath)) prev = JObject.Parse(File.ReadAllText(mpath, Encoding.UTF8)); }
        catch (Exception) { log?.Invoke("shader assets: the earlier manifest could not be read; the blocks not run have no record"); }
        var blockRecords = new JObject();
        foreach (var b in Blocks.All)
        {
            if (records.TryGetValue(b, out var rec)) { blockRecords[b] = rec; continue; }
            if (prev?["blocks"]?[b] is JObject old) { blockRecords[b] = old.DeepClone(); continue; }
            if (prev != null && prev["blocks"] == null)
            {   // an older manifest (one record for everything): its atlases and weathers kept under their blocks
                var keep = new JObject();
                foreach (var a in (prev["atlases"] as JObject)?.Properties() ?? Enumerable.Empty<JProperty>())
                    if (LegacyAtlasBlock(a.Name) == b) keep[a.Name] = a.Value.DeepClone();
                if (b == Blocks.Lighting && prev["weathers"] is JObject w)
                    blockRecords[b] = new JObject { ["ran"] = prev["generated"]?.DeepClone(), ["fromOlderManifest"] = true, ["weathers"] = w.DeepClone(), ["atlases"] = keep };
                else if (keep.Count > 0 || b == Blocks.Character || b == Blocks.World)
                    blockRecords[b] = new JObject { ["ran"] = prev["generated"]?.DeepClone(), ["fromOlderManifest"] = true, ["atlases"] = keep };
            }
        }
        JObject Union(string field) => new(blockRecords.Properties().SelectMany(p => (p.Value[field] as JObject)?.Properties() ?? Enumerable.Empty<JProperty>())
                                                                    .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.Last())
                                                                    .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Select(p => new JProperty(p.Name, p.Value.DeepClone())));
        JArray Concat(string field) => new(blockRecords.Properties().SelectMany(p => (p.Value[field] as JArray) ?? new JArray()).Select(t => t.DeepClone()));
        var manifest = new JObject
        {
            ["format"] = Format, ["version"] = Version, ["game_version"] = gameVersion, ["generated"] = now,
            ["list"] = $"{(string)list["format"]} version {(string)list["version"]}, generated {(string)list["generated"]}",
            ["listPath"] = Path.GetFullPath(listPath),
            ["blocksRun"] = new JArray(Blocks.All.Where(on.Contains)),
            ["note"] = "blocks: one record per block, from the run that last exported it (ran, game_version); the fields below gather every block's",
            ["exported"] = runExported, ["packages"] = packages.Count,
            ["scenePackages"] = scenePackages.Count, ["sceneMaxTexture"] = sceneCap,
            ["optionalFolders"] = blockRecords[Blocks.Optional]?["folders"]?.DeepClone() ?? new JArray(),
            ["notExportedWhole"] = new JArray(skipped),
            ["missing"] = Concat("missing"),
            ["atlases"] = Union("atlases"),
            ["atlasProblems"] = Concat("atlasProblems"),
            ["weathers"] = blockRecords[Blocks.Lighting]?["weathers"]?.DeepClone(),
            ["blocks"] = blockRecords,
        };
        Directory.CreateDirectory(Path.GetDirectoryName(mpath));
        File.WriteAllText(mpath, manifest.ToString(Formatting.Indented), new UTF8Encoding(false));
        ExportRecord.AddShared(exportRoot, "shader_assets", Array.Empty<ExportedItem>(), packages.Concat(scenePackages));
        return new Result(packages.Count, runExported, runMissing.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), atlases, problems, mpath,
                          runErrors, runWarnings, scenePackages.Count, optionalDone, Blocks.All.Where(on.Contains).ToList());
    }

    /// <summary>"steam build &lt;id&gt;" from the Steam app manifest of the install that holds paksDir (Client/Content/Paks),
    /// else "paks &lt;date&gt;" (the newest .pak), else null.</summary>
    /// <summary>The game's Paks folder for a directory the host names: the Paks folder itself, the game root
    /// (&lt;root&gt;\Client\Content\Paks), FModel's game directory (&lt;root&gt;\Client), or Content; null when none holds a .pak.</summary>
    public static DirectoryInfo PaksDirectory(string dir)
    {
        if (string.IsNullOrEmpty(dir)) return null;
        foreach (var rel in new[] { "Client/Content/Paks", "Content/Paks", "Paks", "" })   // the folder itself last: a game root also "contains" paks
        {
            try
            {
                var d = new DirectoryInfo(rel.Length == 0 ? dir : Path.Combine(dir, rel.Replace('/', Path.DirectorySeparatorChar)));
                if (d.Exists && d.EnumerateFiles("*.pak", SearchOption.AllDirectories).Any()) return d;
            }
            catch (Exception) { /* unreadable: try the next */ }
        }
        return null;
    }

    /// <summary>The game version the export tables carry: "steam build &lt;buildid&gt;" (the Steam manifest of the install's
    /// steam_appid.txt, found walking up from the Paks folder), else "paks &lt;date of the newest .pak&gt;"; null when dir holds no
    /// paks. dir may be the Paks folder, the game root, FModel's game directory (&lt;root&gt;\Client) or Content.</summary>
    /// <summary>GameVersion of the folder holding the provider's first mounted pak (null for other providers).</summary>
    public static string GameVersionOf(IFileProvider prov)
    {
        try
        {
            var vfs = (prov as CUE4Parse.FileProvider.Vfs.IVfsFileProvider)?.MountedVfs.FirstOrDefault();
            return vfs?.Path is { } p && File.Exists(p) ? GameVersion(Path.GetDirectoryName(p)) : null;
        }
        catch { return null; }
    }

    public static string GameVersion(string dir)
    {
        try
        {
            var paks = PaksDirectory(dir);
            if (paks == null) return null;
            for (var game = paks; game != null; game = game.Parent)
            {
                string appidFile = Path.Combine(game.FullName, "steam_appid.txt");
                if (!File.Exists(appidFile)) continue;
                string appid = File.ReadAllText(appidFile).Trim('\0', ' ', '\r', '\n');
                string acf = game.Parent?.Parent is { } steamapps ? Path.Combine(steamapps.FullName, $"appmanifest_{appid}.acf") : null;
                if (acf != null && File.Exists(acf))
                {
                    var m = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(acf), @"""buildid""\s+""(\d+)""");
                    if (m.Success) return "steam build " + m.Groups[1].Value;
                }
                break;
            }
            var newest = paks.EnumerateFiles("*.pak", SearchOption.AllDirectories).OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
            return newest == null ? null : "paks " + newest.LastWriteTimeUtc.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception) { return null; }
    }

    /// <summary>The manifest's list path from an earlier run, or null.</summary>
    public static string LastListPath(string exportRoot)
    {
        try
        {
            string mpath = Path.Combine(exportRoot, ManifestFile.Replace('/', Path.DirectorySeparatorChar));
            return File.Exists(mpath) ? (string)JObject.Parse(File.ReadAllText(mpath))["listPath"] : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>The list inside the installed add-on: Blender's extension folders and its older add-on folder, newest Blender
    /// version first, then the newest file. Null when the add-on is not installed there (a portable Blender, another user folder).</summary>
    public static string FindAddonList(string blenderRoot = null)
    {
        blenderRoot ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Blender Foundation", "Blender");
        static string[] Folders(string dir) { try { return Directory.GetDirectories(dir); } catch (Exception) { return Array.Empty<string>(); } }
        var found = new List<(System.Version version, DateTime written, string file)>();
        foreach (string blender in Folders(blenderRoot))
        {
            if (!System.Version.TryParse(Path.GetFileName(blender), out var version)) continue;
            foreach (string parent in Folders(Path.Combine(blender, "extensions")).Append(Path.Combine(blender, "scripts", "addons")))
            {
                string file = Path.Combine(parent, "ww_setup", "data", "shader_assets.json");
                if (File.Exists(file)) found.Add((version, File.GetLastWriteTimeUtc(file), file));
            }
        }
        return found.OrderByDescending(f => f.version).ThenByDescending(f => f.written).Select(f => f.file).FirstOrDefault();
    }

    static string Rel(string root, string p) => Path.GetRelativePath(root, p).Replace(Path.DirectorySeparatorChar, '/');

    static string Md5(string path)
    {
        using var f = File.OpenRead(path);
        return Convert.ToHexString(MD5.HashData(f)).ToLowerInvariant();
    }

    // ------------------------------------------------------------------ matcap atlas (WW_Matcap.md 6.2)

    /// <summary>Level lv: tile size s, cell column start cx, interior column start x0, interior rows [r0, 520).</summary>
    static (int s, int cx, int x0, int r0) MatcapLayout(int lv)
    {
        int s = 512 >> lv, cx = 1024 + 16 * lv - 2 * s;
        return (s, cx, cx + 8, 520 - s);
    }

    /// <summary>Builds the atlas from dir/&lt;leaf&gt;_MIP0..5.png; null on success, else why not.</summary>
    public static string MatcapAtlas(string dir, string leaf, string target)
    {
        var mips = new byte[MatcapLevels][];
        for (int lv = 0; lv < MatcapLevels; lv++)
        {
            string p = Path.Combine(dir, $"{leaf}_MIP{lv}.png");
            if (!File.Exists(p)) return $"{leaf}_MIP{lv}.png missing";
            var (w, h, px) = Png.ReadRgba8(p);
            if (w != 512 >> lv || h != 512 >> lv) return $"{leaf}_MIP{lv}.png is {w} x {h}, expected {512 >> lv}";
            mips[lv] = px;
        }
        var atlas = new byte[MatcapW * MatcapH * 4];
        for (int lv = 0; lv < MatcapLevels; lv++)
        {
            var (s, cx, x0, r0) = MatcapLayout(lv);
            for (int y = 0; y < MatcapH; y++)
            {
                int row = ((y - r0) % s + s) % s;
                for (int x = cx; x < cx + s + 2 * MatcapGutter; x++)
                {
                    int col = ((x - x0) % s + s) % s;
                    Buffer.BlockCopy(mips[lv], (row * s + col) * 4, atlas, (y * MatcapW + x) * 4, 4);
                }
            }
        }
        Png.WriteRgba8(target, MatcapW, MatcapH, atlas);
        return null;
    }

    // ------------------------------------------------------------------ cube-map atlas

    /// <summary>Builds the atlas from the TextureCube package's faces (mips 0-6); null on success, else why not.</summary>
    public static string CubeAtlas(IFileProvider prov, string pkg, string leaf, string target)
    {
        var package = prov.LoadPackage(pkg);
        if ((package.GetExportOrNull(leaf, StringComparison.OrdinalIgnoreCase) ?? package.GetExports().First()) is not UTextureCube tex)
            return "not a TextureCube";
        var mips = tex.PlatformData.Mips;
        if (mips.Length < CubeLevels) return $"{mips.Length} mips, expected {CubeLevels}";
        int W = CubeCell * CubeLevels, H = CubeCell * CubeFaces;
        var atlas = new Half[W * H * 3];
        for (int L = 0; L < CubeLevels; L++)
        {
            if (!mips[L].EnsureValidBulkData(tex.MipDataProvider, L) || mips[L].BulkData?.Data is not { } data) return $"mip {L} has no data";
            int s = mips[L].SizeX;
            if (s != 64 >> L) return $"mip {L} is {s}, expected {64 >> L}";
            var faces = FloatExr.CubeFaces(tex.Format, data, s, out _);
            if (faces == null) return $"{tex.Format}: format not handled";
            for (int f = 0; f < CubeFaces; f++)
                for (int y = 0; y < CubeCell; y++)
                {
                    int r = Math.Clamp(y - 1, 0, s - 1);
                    for (int x = 0; x < CubeCell; x++)
                    {
                        int c = Math.Clamp(x - 1, 0, s - 1);
                        int src = (r * s + c) * 4, dst = ((CubeCell * f + y) * W + CubeCell * L + x) * 3;
                        for (int ch = 0; ch < 3; ch++) atlas[dst + ch] = (Half)faces[f][src + ch];
                    }
                }
        }
        var bytes = FloatExr.Write(W, H, new[] { "R", "G", "B" }, 2,
            new[] { ("wuwaSource", $"{leaf} TextureCube {tex.Format}, mips 0-6"), ("wuwaLayout", "cell 66, 7 levels (columns), faces +X -X +Y -Y +Z -Z (rows), clamp-to-edge gutters, first scanline = file row 0") },
            (y, ch, x, o, p) => BitConverter.GetBytes(atlas[(y * W + x) * 3 + ch]).CopyTo(o, p));
        File.WriteAllBytes(target, bytes);
        return null;
    }

    // ------------------------------------------------------------------ cube face strip (M_Stars FORK_CUBE_ATLAS.md)

    const string FaceAtlasPng = "_FaceAtlas.png", FaceAtlasExr = "_FaceAtlas.exr";

    /// <summary>The six faces of a TextureCube's first mip with data, side by side: 6·S x S, faces left to right +X -X +Y -Y +Z -Z
    /// (D3D order = UE world axes), rows top-down as stored, no gutter, no resampling. 8-bit sources (BC1 / BC3 / BC7 / B8G8R8A8 /
    /// R8G8B8A8) -> RGB 8-bit PNG, bytes as decoded (sRGB kept, no alpha); BC6H / float sources -> half RGB OpenEXR. The target's
    /// extension must match the source (.png for 8-bit, .exr for float). Writes the sidecar &lt;target stem&gt;.json
    /// (wuwa.cube_face_atlas). Null on success, else why not.</summary>
    public static string FaceAtlas(IFileProvider prov, string pkg, string leaf, string target, out string from)
    {
        from = null;
        var package = prov.LoadPackage(pkg);
        if ((package.GetExportOrNull(leaf, StringComparison.OrdinalIgnoreCase) ?? package.GetExports().First()) is not UTextureCube tex)
            return "not a TextureCube";
        var mips = tex.PlatformData.Mips;
        int m = -1; byte[] data = null;
        for (int i = 0; i < mips.Length && m < 0; i++)
            if (mips[i].EnsureValidBulkData(tex.MipDataProvider, i) && mips[i].BulkData?.Data is { } d) { m = i; data = d; }
        if (m < 0) return "no mip has data";
        int s = mips[m].SizeX;
        var faces = FloatExr.CubeFaces(tex.Format, data, s, out string kind);
        if (faces == null) return $"{tex.Format}: format not handled or mip data too short";
        bool isFloat = tex.Format is EPixelFormat.PF_BC6H or EPixelFormat.PF_BC6H_Signed || FloatExr.IsFloat(tex.Format);
        bool exr = target.EndsWith(".exr", StringComparison.OrdinalIgnoreCase);
        if (isFloat != exr) return $"{tex.Format} is {(isFloat ? "float: the list key should end in " + FaceAtlasExr : "8-bit: the list key should end in " + FaceAtlasPng)}";
        int W = 6 * s, H = s;
        Directory.CreateDirectory(Path.GetDirectoryName(target));
        if (!exr)
        {
            var px = new byte[W * H * 3];
            for (int f = 0; f < 6; f++)
                for (int y = 0; y < s; y++)
                    for (int x = 0; x < s; x++)
                    {
                        int src = (y * s + x) * 4, dst = (y * W + f * s + x) * 3;
                        for (int ch = 0; ch < 3; ch++) px[dst + ch] = (byte)Math.Clamp((int)Math.Round(faces[f][src + ch] * 255f), 0, 255);
                    }
            Png.Write8(target, W, H, 3, px);
        }
        else
        {
            var bytes = FloatExr.Write(W, H, new[] { "R", "G", "B" }, 2,
                new[] { ("wuwaSource", $"{leaf} TextureCube {tex.Format}, mip {m}"), ("wuwaLayout", "faces +X -X +Y -Y +Z -Z left to right, rows top-down as stored, no gutter") },
                (y, ch, x, o, p) => BitConverter.GetBytes((Half)faces[x / s][(y * s + x % s) * 4 + ch]).CopyTo(o, p));
            AtomicFile.WriteAllBytes(target, bytes);
        }
        var side = new JObject
        {
            ["format"] = "wuwa.cube_face_atlas", ["version"] = 1, ["kind"] = "face_strip",
            ["texture"] = leaf, ["package"] = pkg, ["pixelFormat"] = tex.Format.ToString(), ["srgb"] = tex.SRGB,
            ["mip"] = m, ["faceSize"] = s, ["width"] = W, ["height"] = H,
            ["channels"] = new JArray("R", "G", "B"),
            ["faces"] = new JArray("+X", "-X", "+Y", "-Y", "+Z", "-Z"),
            ["orientation"] = "D3D face table (faces = UE world axes), rows top-down as stored, no gutter, no resampling",
            ["values"] = exr ? $"faces {kind}, written as half" : $"faces {kind}, written back as the 8-bit values",
        };
        File.WriteAllText(Path.ChangeExtension(target, ".json"), side.ToString(Formatting.Indented), new UTF8Encoding(false));
        from = $"{pkg} (TextureCube {tex.Format}, {s}², mip {m}; 6 faces in a row)";
        return null;
    }

    // ------------------------------------------------------------------ colour-table atlas (padded layers)

    const string LutAtlasPng = "_LutAtlas.png";

    /// <summary>Row-padded atlas of a Texture2DArray's layers (a per-placement colour table): N layers of w x 6 texels, columns
    /// C = ceil(sqrt N), rows R = ceil(N / C), cell w x 8 (layer row 0 repeated above, layer row 5 repeated below), layer k at
    /// column k mod C, cell row k div C from the top, rows top-down as stored, no horizontal padding, unused cells zero.
    /// Returns the RGBA8 pixels (W x H) and the geometry; null pixels with a reason when the layers do not fit.</summary>
    public static (byte[] rgba, int W, int H, int cols, int rows, string why) LutAtlasPixels(int w, int h, IReadOnlyList<byte[]> layersRgba)
    {
        const int PadRows = 1;
        if (h != 6) return (null, 0, 0, 0, 0, $"layer height {h}: the atlas layout needs 6");
        int n = layersRgba.Count;
        if (n == 0 || w <= 0) return (null, 0, 0, 0, 0, "no layers");
        int cols = (int)Math.Ceiling(Math.Sqrt(n)), rows = (n + cols - 1) / cols, cellH = h + 2 * PadRows;
        int W = w * cols, H = cellH * rows;
        var px = new byte[W * H * 4];
        for (int k = 0; k < n; k++)
        {
            var src = layersRgba[k];
            if (src == null || src.Length < w * h * 4) return (null, 0, 0, 0, 0, $"layer {k} is missing or too short");
            int cx = (k % cols) * w, cy = (k / cols) * cellH;
            for (int r = 0; r < cellH; r++)
            {
                int sr = Math.Clamp(r - PadRows, 0, h - 1);
                Buffer.BlockCopy(src, sr * w * 4, px, ((cy + r) * W + cx) * 4, w * 4);
            }
        }
        return (px, W, H, cols, rows, null);
    }

    /// <summary>The colour-table atlas of a Texture2DArray (first mip with data = mip 0), 8-bit RGBA PNG, sRGB values as stored,
    /// plus the sidecar &lt;target stem&gt;.json (wuwa.lut_atlas). Null on success, else why not.</summary>
    public static string LutAtlas(IFileProvider prov, string pkg, string leaf, string target, out string from)
    {
        from = null;
        var package = prov.LoadPackage(pkg);
        if ((package.GetExportOrNull(leaf, StringComparison.OrdinalIgnoreCase) ?? package.GetExports().First()) is not UTexture2DArray tex)
            return "not a Texture2DArray";
        int m = tex.GetFirstMipIndex();
        var mip = tex.PlatformData.Mips.ElementAtOrDefault(m);
        if (mip == null || !mip.EnsureValidBulkData(tex.MipDataProvider, m) || mip.BulkData?.Data == null) return "no mip has data";
        var layers = tex.DecodeTextureArray(m);
        if (layers == null || layers.Length == 0 || layers.Any(l => l == null)) return "mip did not decode";
        int w = layers[0].Width, h = layers[0].Height;
        if (layers.Any(l => l.Width != w || l.Height != h)) return "layers of different sizes";
        var fmt = layers[0].PixelFormat;
        bool swap = fmt == EPixelFormat.PF_B8G8R8A8;
        if (!swap && fmt != EPixelFormat.PF_R8G8B8A8) return $"{fmt}: decoded to a format other than B8G8R8A8 / R8G8B8A8";
        var rgba = new List<byte[]>();
        foreach (var l in layers)
        {
            var d = (byte[])l.Data.Clone();
            if (swap) for (int i = 0; i + 3 < d.Length; i += 4) (d[i], d[i + 2]) = (d[i + 2], d[i]);
            rgba.Add(d);
        }
        var (px, W, H, cols, rows, why) = LutAtlasPixels(w, h, rgba);
        if (why != null) return why;
        Directory.CreateDirectory(Path.GetDirectoryName(target));
        Png.Write8(target, W, H, 4, px);
        var side = new JObject
        {
            ["format"] = "wuwa.lut_atlas", ["version"] = 1, ["kind"] = "row_padded_layers",
            ["texture"] = leaf, ["package"] = pkg, ["pixelFormat"] = tex.Format.ToString(), ["srgb"] = tex.SRGB,
            ["addressX"] = tex.AddressX.ToString(), ["addressY"] = tex.AddressY.ToString(),
            ["mip"] = m, ["layerWidth"] = w, ["layerHeight"] = h, ["layers"] = layers.Length,
            ["columns"] = cols, ["rows"] = rows, ["cellWidth"] = w, ["cellHeight"] = h + 2, ["padRows"] = 1,
            ["width"] = W, ["height"] = H, ["channels"] = new JArray("R", "G", "B", "A"),
            ["order"] = "layer k at column k mod columns, row k div columns, counted from the top left; rows top-down as stored",
            ["padding"] = "each layer's first and last row repeated once above and below it; no padding between columns",
            ["unused"] = "cells past the last layer are zero",
        };
        File.WriteAllText(Path.ChangeExtension(target, ".json"), side.ToString(Formatting.Indented), new UTF8Encoding(false));
        from = $"{pkg} (Texture2DArray {tex.Format}, {layers.Length} layers of {w}x{h}, mip {m})";
        return null;
    }

    // ------------------------------------------------------------------ volume atlas

    /// <summary>True when the package JSON on disk is a VolumeTexture (its first export's Type).</summary>
    static bool IsVolumeTextureJson(string json)
    {
        if (!File.Exists(json)) return false;
        try { return (JArray.Parse(File.ReadAllText(json)).FirstOrDefault() as JObject)?["Type"]?.ToString() == "VolumeTexture"; }
        catch (Newtonsoft.Json.JsonException) { return false; }
    }

    /// <summary>The 2D slice atlas of a VolumeTexture, mip 0, 8-bit, bytes as stored after the block decode (sRGB kept),
    /// matching M_VlomeCloud_VFXlomecloud_cases.py atlas_from_volume + write_atlases:
    /// S = slice size (cubic volumes only), C = S / 8 columns, 8 rows of tiles; tile = S + 2 with a 1-texel wrap gutter on every
    /// side (the opposite edge repeated). Slice z sits in tile (z mod C, z div C) counted from the bottom-left; inside it, column
    /// 1 + x and row 1 + y from the tile's bottom hold vol[z, y, x] (y = the slice's texel row as stored). The PNG is written
    /// top-down, so file row = H - 1 - bottom-up row. Channels: an SDF (name contains "SDF") R only as a grey PNG, else RGB.
    /// Null on success, else why not.</summary>
    public static string VolumeAtlas(IFileProvider prov, string pkg, string leaf, string target, out string from)
    {
        from = null;
        var package = prov.LoadPackage(pkg);
        if ((package.GetExportOrNull(leaf, StringComparison.OrdinalIgnoreCase) ?? package.GetExports().First()) is not UVolumeTexture tex)
            return "not a VolumeTexture";
        var mips = tex.PlatformData.Mips;
        if (mips.Length == 0 || !mips[0].EnsureValidBulkData(tex.MipDataProvider, 0)) return "mip 0 has no data";
        // BC7: AssetRipper's decoder (rounds the interpolation like the GPU; CUE4Parse's default on Windows, Detex, truncates
        // and comes out one level lower on about half the texels); other formats through CUE4Parse's decoder
        CTexture img;
        if (tex.Format == EPixelFormat.PF_BC7 && mips[0].BulkData?.Data is { } bc && mips[0].SizeX % 4 == 0)
        {
            int bw = mips[0].SizeX, bh = bc.Length / 16 / (bw / 4) * 4;
            AssetRipper.TextureDecoder.Bc.Bc7.Decompress<AssetRipper.TextureDecoder.Rgb.Formats.ColorRGBA<byte>, byte>(bc, bw, bh, out byte[] rgba);
            img = new CTexture(bw, bh, EPixelFormat.PF_R8G8B8A8, rgba);
        }
        else img = tex.Decode(mips[0]);
        if (img == null) return "mip 0 did not decode";
        int S = img.Width, D = img.Height / Math.Max(S, 1);
        if (mips[0].SizeX != S || mips[0].SizeY != S || D != S || img.Height != S * D) return $"not a cubic volume: {mips[0].SizeX} x {mips[0].SizeY} x {D}";
        if (S < 8 || S % 8 != 0) return $"slice size {S}: no atlas layout (C = S / 8)";
        int bpp = img.Data.Length / (img.Width * img.Height);
        if (bpp != 4) return $"{img.PixelFormat}: {bpp} bytes per pixel, expected 4";
        (int r, int g, int b) order = img.PixelFormat switch
        {
            EPixelFormat.PF_B8G8R8A8 => (2, 1, 0),
            EPixelFormat.PF_R8G8B8A8 => (0, 1, 2),
            _ => (-1, -1, -1),
        };
        if (order.r < 0) return $"decoded as {img.PixelFormat}, not handled";
        bool sdf = leaf.Contains("SDF", StringComparison.OrdinalIgnoreCase);
        int ch = sdf ? 1 : 3, C = S / 8, rows = S / C, T = S + 2, W = C * T, H = rows * T;
        var atlas = new byte[W * H * ch];
        for (int z = 0; z < S; z++)
        {
            int c = z % C, rw = z / C;
            for (int ty = 0; ty < T; ty++)
            {
                int y = ((ty - 1) % S + S) % S;                 // wrap gutter
                int fileRow = H - 1 - (rw * T + ty);            // bottom-up row -> PNG row
                for (int tx = 0; tx < T; tx++)
                {
                    int x = ((tx - 1) % S + S) % S;
                    int src = ((z * S + y) * S + x) * 4, dst = (fileRow * W + c * T + tx) * ch;
                    atlas[dst] = img.Data[src + order.r];
                    if (!sdf) { atlas[dst + 1] = img.Data[src + order.g]; atlas[dst + 2] = img.Data[src + order.b]; }
                }
            }
        }
        Png.Write8(target, W, H, ch, atlas);
        from = $"{pkg} (VolumeTexture {tex.Format}, {S}^3, mip 0; {(sdf ? "R" : "RGB")}, {C} x {rows} tiles of {T}, wrap gutter)";
        return null;
    }
}

/// <summary>A minimal PNG reader / writer for 8-bit images, bytes as stored (no colour management, no premultiplying):
/// reads colour types 0, 2, 4, 6 (8-bit, not interlaced) as RGBA8, writes RGBA8.</summary>
public static class Png
{
    static readonly byte[] Signature = { 137, 80, 78, 71, 13, 10, 26, 10 };

    public static (int w, int h, byte[] rgba) ReadRgba8(string path)
    {
        var b = File.ReadAllBytes(path);
        if (!b.Take(8).SequenceEqual(Signature)) throw new InvalidDataException("not a PNG");
        int pos = 8, w = 0, h = 0, depth = 0, ctype = 0, interlace = 0;
        var idat = new MemoryStream();
        while (pos + 8 <= b.Length)
        {
            int len = (b[pos] << 24) | (b[pos + 1] << 16) | (b[pos + 2] << 8) | b[pos + 3];
            string type = Encoding.ASCII.GetString(b, pos + 4, 4);
            int d = pos + 8;
            if (type == "IHDR")
            {
                w = (b[d] << 24) | (b[d + 1] << 16) | (b[d + 2] << 8) | b[d + 3];
                h = (b[d + 4] << 24) | (b[d + 5] << 16) | (b[d + 6] << 8) | b[d + 7];
                depth = b[d + 8]; ctype = b[d + 9]; interlace = b[d + 12];
            }
            else if (type == "IDAT") idat.Write(b, d, len);
            else if (type == "IEND") break;
            pos = d + len + 4;
        }
        if (depth != 8 || interlace != 0 || ctype is not (0 or 2 or 4 or 6)) throw new InvalidDataException($"PNG depth {depth} type {ctype} interlace {interlace} not handled");
        int bpp = ctype switch { 0 => 1, 2 => 3, 4 => 2, _ => 4 };
        idat.Position = 0;
        using var z = new ZLibStream(idat, CompressionMode.Decompress);
        var raw = new MemoryStream();
        z.CopyTo(raw);
        var data = raw.ToArray();
        int stride = w * bpp;
        var cur = new byte[stride]; var prev = new byte[stride];
        var rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            int f = data[y * (stride + 1)];
            Buffer.BlockCopy(data, y * (stride + 1) + 1, cur, 0, stride);
            for (int i = 0; i < stride; i++)
            {
                int a = i >= bpp ? cur[i - bpp] : 0, up = prev[i], c = i >= bpp ? prev[i - bpp] : 0;
                cur[i] = f switch
                {
                    0 => cur[i],
                    1 => (byte)(cur[i] + a),
                    2 => (byte)(cur[i] + up),
                    3 => (byte)(cur[i] + ((a + up) >> 1)),
                    4 => (byte)(cur[i] + Paeth(a, up, c)),
                    _ => throw new InvalidDataException($"PNG filter {f}"),
                };
            }
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4, s = x * bpp;
                switch (ctype)
                {
                    case 0: rgba[o] = rgba[o + 1] = rgba[o + 2] = cur[s]; rgba[o + 3] = 255; break;
                    case 2: rgba[o] = cur[s]; rgba[o + 1] = cur[s + 1]; rgba[o + 2] = cur[s + 2]; rgba[o + 3] = 255; break;
                    case 4: rgba[o] = rgba[o + 1] = rgba[o + 2] = cur[s]; rgba[o + 3] = cur[s + 1]; break;
                    default: Buffer.BlockCopy(cur, s, rgba, o, 4); break;
                }
            }
            (prev, cur) = (cur, prev);
        }
        return (w, h, rgba);
    }

    static int Paeth(int a, int b, int c)
    {
        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    public static void WriteRgba8(string path, int w, int h, byte[] rgba) => Write8(path, w, h, 4, rgba);

    /// <summary>8-bit PNG, rows top-down: channels 1 = grey, 3 = RGB, 4 = RGBA.</summary>
    public static void Write8(string path, int w, int h, int channels, byte[] pixels) => AtomicFile.WriteAllBytes(path, Encode8(w, h, channels, pixels));

    /// <summary>The PNG file bytes (see Write8).</summary>
    public static byte[] Encode8(int w, int h, int channels, byte[] pixels)
    {
        int stride = w * channels;
        var raw = new byte[h * (stride + 1)];
        for (int y = 0; y < h; y++) Buffer.BlockCopy(pixels, y * stride, raw, y * (stride + 1) + 1, stride);   // filter 0 per row
        var comp = new MemoryStream();
        using (var z = new ZLibStream(comp, CompressionLevel.Optimal, true)) z.Write(raw, 0, raw.Length);
        using var o = new MemoryStream();
        o.Write(Signature);
        var ihdr = new byte[13];
        WriteBE(ihdr, 0, w); WriteBE(ihdr, 4, h); ihdr[8] = 8; ihdr[9] = (byte)(channels switch { 1 => 0, 3 => 2, 4 => 6, _ => throw new ArgumentException("channels 1, 3 or 4") });
        Chunk(o, "IHDR", ihdr);
        Chunk(o, "IDAT", comp.ToArray());
        Chunk(o, "IEND", Array.Empty<byte>());
        return o.ToArray();
    }

    /// <summary>A 16-bit grayscale PNG (colour type 0, bit depth 16, big-endian samples), e.g. a landscape heightmap.</summary>
    public static void WriteGray16(string path, int w, int h, ushort[] values)
    {
        int stride = w * 2;
        var raw = new byte[h * (stride + 1)];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                ushort v = values[y * w + x];
                int at = y * (stride + 1) + 1 + x * 2;
                raw[at] = (byte)(v >> 8); raw[at + 1] = (byte)v;
            }
        var comp = new MemoryStream();
        using (var z = new ZLibStream(comp, CompressionLevel.Optimal, true)) z.Write(raw, 0, raw.Length);
        using var o = new MemoryStream();
        o.Write(Signature);
        var ihdr = new byte[13];
        WriteBE(ihdr, 0, w); WriteBE(ihdr, 4, h); ihdr[8] = 16; ihdr[9] = 0;
        Chunk(o, "IHDR", ihdr);
        Chunk(o, "IDAT", comp.ToArray());
        Chunk(o, "IEND", Array.Empty<byte>());
        AtomicFile.WriteAllBytes(path, o.ToArray());
    }

    static void WriteBE(byte[] b, int at, int v) { b[at] = (byte)(v >> 24); b[at + 1] = (byte)(v >> 16); b[at + 2] = (byte)(v >> 8); b[at + 3] = (byte)v; }

    static void Chunk(Stream o, string type, byte[] data)
    {
        var len = new byte[4]; WriteBE(len, 0, data.Length); o.Write(len);
        var td = Encoding.ASCII.GetBytes(type).Concat(data).ToArray();
        o.Write(td);
        var crc = new byte[4]; WriteBE(crc, 0, (int)Crc(td)); o.Write(crc);
    }

    static uint[] table;
    static uint Crc(byte[] d)
    {
        if (table == null)
        {
            var t = new uint[256];
            for (uint n = 0; n < 256; n++) { uint c = n; for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1; t[n] = c; }
            table = t;
        }
        uint crc = 0xFFFFFFFFu;
        foreach (var x in d) crc = table[(crc ^ x) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }
}
