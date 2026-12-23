using System.Text;
using System.Text.RegularExpressions;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse.UE4.Assets.Exports.SkeletalMesh;
using CUE4Parse.UE4.Assets.Exports.StaticMesh;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse.UE4.Objects.UObject;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>Texture JSONs: the texture package's property JSON (the export array, with the
/// Texture2D object's PixelFormat and Properties) beside each texture image, its texture object tagged "WuwaAssetPath"
/// ("Aki/Effect/Texture/Tile/T_Tile_42002"). The FModel fork writes it with every image (CUE4Parse-Conversion
/// Textures/WuwaTextureJson.cs, same rule); the chain extractor tags the package JSONs it writes (Tag); Backfill writes the
/// JSONs an older export lacks without decoding any image.</summary>
public static class TextureJsons
{
    public const string AssetPathKey = "WuwaAssetPath";

    /// <summary>"Client/Content/Aki/X/T" or "/Game/Aki/X/T.T" -> "Aki/X/T".</summary>
    public static string AssetPath(string packagePath)
    {
        var p = packagePath.Replace('\\', '/').TrimStart('/');
        int slash = p.LastIndexOf('/'), dot = p.LastIndexOf('.');
        if (dot > slash) p = p.Substring(0, dot);
        if (p.StartsWith("Client/Content/", StringComparison.OrdinalIgnoreCase)) p = p.Substring("Client/Content/".Length);
        else if (p.StartsWith("Game/", StringComparison.OrdinalIgnoreCase)) p = p.Substring("Game/".Length);   // /Game/ = Client/Content/
        else if (p.StartsWith("Engine/Content/", StringComparison.OrdinalIgnoreCase)) p = "Engine/" + p.Substring("Engine/Content/".Length);
        return p;
    }

    /// <summary>Adds WuwaAssetPath to the texture object (by the package's leaf name, else the first Texture* object).</summary>
    public static void Tag(JArray exports, string packagePath)
    {
        string leaf = packagePath.Substring(packagePath.LastIndexOf('/') + 1);
        var obj = exports.OfType<JObject>().FirstOrDefault(o => (string)o["Name"] == leaf && ((string)o["Type"])?.StartsWith("Texture", StringComparison.Ordinal) == true)
                  ?? exports.OfType<JObject>().FirstOrDefault(o => ((string)o["Type"])?.StartsWith("Texture", StringComparison.Ordinal) == true);
        if (obj != null) obj[AssetPathKey] = AssetPath(packagePath);
    }

    /// <summary>The tagged JSON of a texture package (Client/Content/Aki/...), or null when it holds no texture.</summary>
    public static string Build(IFileProvider prov, string packagePath)
    {
        var exports = JArray.Parse(JsonConvert.SerializeObject(prov.LoadPackage(packagePath).GetExports(), Formatting.Indented));
        if (!exports.OfType<JObject>().Any(o => ((string)o["Type"])?.StartsWith("Texture", StringComparison.Ordinal) == true)) return null;
        Tag(exports, packagePath);
        return exports.ToString(Formatting.Indented);
    }

    public record BackfillResult(int Images, int HadJson, int Written, int OwnPackage, int FromModels, int ByUniqueName, int Skipped, List<string> Unresolved);

    static readonly Regex MipOrLayer = new(@"_(MIP\d+|LAYER\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Writes &lt;stem&gt;.json beside every texture image (.png / .jpg / .hdr / .tga) below exportRoot/under that has none.
    /// The texture: the package at the image's own path; else a texture of that name in the materials of the models
    /// (.uemodel) in the same folder (the copies FModel writes beside a model); else the one texture package of that name in
    /// the paks. Skipped: _MIP&lt;n&gt; / _LAYER&lt;n&gt; images (their plain image gets the JSON) and derived images (an
    /// _Atlas whose source image is beside it). Existing JSONs are left alone.</summary>
    public static BackfillResult Backfill(IFileProvider prov, string exportRoot, string under, Action<string> log, CancellationToken cancel = default, bool dryRun = false)
    {
        string root = Path.GetFullPath(Path.Combine(exportRoot, (under ?? "Client/Content/Aki").Replace('/', Path.DirectorySeparatorChar)));
        int images = 0, had = 0, written = 0, own = 0, models = 0, byName = 0, skipped = 0;
        var unresolved = new List<string>();
        using var packages = new ImportCache();   // materials and textures many models share are opened once
        Dictionary<string, List<string>> nameIndex = null;   // texture-like package name (lower) -> paths, built on first need
        var exts = new[] { ".png", ".jpg", ".hdr", ".tga" };
        foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).Prepend(root))
        {
            cancel.ThrowIfCancellationRequested();
            string relDir = Path.GetRelativePath(exportRoot, dir).Replace('\\', '/');
            if ((relDir + "/").StartsWith("Client/Content/Aki/UI/Thumbnails/", StringComparison.OrdinalIgnoreCase)) continue;   // the fork's own pictures
            var todo = new List<(string file, string stem)>();
            var stems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                string ext = Path.GetExtension(f).ToLowerInvariant();
                if (!exts.Contains(ext)) continue;
                string stem = Path.GetFileNameWithoutExtension(f);
                if (!stems.Add(stem)) continue;   // .png + .hdr of one texture: one JSON
                images++;
                if (File.Exists(Path.Combine(dir, stem + ".json"))) { had++; continue; }
                if (MipOrLayer.IsMatch(stem) || (stem.EndsWith("_Atlas", StringComparison.OrdinalIgnoreCase) && File.Exists(Path.Combine(dir, stem[..^6] + ".png"))))
                { skipped++; continue; }
                todo.Add((f, stem));
            }
            if (todo.Count == 0) continue;
            Dictionary<string, HashSet<string>> modelTextures = null;
            foreach (var (file, stem) in todo)
            {
                string pkg = null, how = null;
                if (IsTexturePackage(prov, relDir + "/" + stem)) { pkg = relDir + "/" + stem; how = "own"; }
                else
                {
                    modelTextures ??= ModelTextures(prov, dir, relDir);
                    if (modelTextures.TryGetValue(stem.ToLowerInvariant(), out var set) && set.Count == 1) { pkg = set.First(); how = "model"; }
                    else if (set == null || set.Count == 0)
                    {
                        nameIndex ??= NameIndex(prov);
                        var cands = (nameIndex.GetValueOrDefault(stem.ToLowerInvariant()) ?? new List<string>()).Where(p => IsTexturePackage(prov, p)).ToList();
                        if (cands.Count == 1) { pkg = cands[0]; how = "name"; }
                        else { unresolved.Add($"{relDir}/{stem}: {(cands.Count == 0 ? "no texture of that name" : $"{cands.Count} textures of that name")}"); continue; }
                    }
                    else { unresolved.Add($"{relDir}/{stem}: the folder's models use {set.Count} textures of that name"); continue; }
                }
                try
                {
                    var json = Build(prov, pkg);
                    if (json == null) { unresolved.Add($"{relDir}/{stem}: {pkg} holds no texture"); continue; }
                    if (!dryRun) File.WriteAllText(Path.Combine(dir, stem + ".json"), json, new UTF8Encoding(false));
                    written++;
                    if (how == "own") own++; else if (how == "model") models++; else byName++;
                }
                catch (Exception e) { unresolved.Add($"{relDir}/{stem}: {pkg}: {e.GetType().Name}: {e.Message}"); }
            }
            if (written > 0 && written % 500 == 0) log?.Invoke($"texture json: {written} written ...");
        }
        foreach (var u in unresolved) log?.Invoke("texture json: unresolved " + u);
        log?.Invoke($"texture json{(dryRun ? " (dry run, nothing written)" : "")}: {images} images, {had} had a json, {written} written ({own} own package, {models} from the folder's models, {byName} by unique name), {skipped} mip / layer / atlas images skipped, {unresolved.Count} unresolved");
        return new BackfillResult(images, had, written, own, models, byName, skipped, unresolved);
    }

    static bool IsTexturePackage(IFileProvider prov, string pkg)
    {
        if (!prov.TryGetGameFile(pkg + ".uasset", out _)) return false;
        try { return prov.LoadPackage(pkg + ".uasset").GetExports().Any(e => e is UTexture); }
        catch (Exception) { return false; }
    }

    /// <summary>{texture name (lower): texture package paths} over the materials of every model exported into this folder.</summary>
    static Dictionary<string, HashSet<string>> ModelTextures(IFileProvider prov, string dir, string relDir)
    {
        var map = new Dictionary<string, HashSet<string>>();
        foreach (var model in Directory.EnumerateFiles(dir, "*.uemodel"))
        {
            string pkg = relDir + "/" + Path.GetFileNameWithoutExtension(model);
            if (!prov.TryGetGameFile(pkg + ".uasset", out _)) continue;
            IEnumerable<FPackageIndex> mats;
            try
            {
                var mesh = prov.LoadPackage(pkg + ".uasset").GetExports().FirstOrDefault(e => e is USkeletalMesh or UStaticMesh);
                mats = mesh switch
                {
                    USkeletalMesh sk => sk.SkeletalMaterials.SelectMany(m => new[] { m.MaterialInterface, m.OverlayMaterialInterface }),
                    UStaticMesh st => st.StaticMaterials.SelectMany(m => new[] { m.MaterialInterface, m.OverlayMaterialInterface }).Concat(st.Materials),
                    _ => Enumerable.Empty<FPackageIndex>(),
                };
                mats = mats.Where(m => m != null && !m.IsNull).ToList();
            }
            catch (Exception) { continue; }
            foreach (var m in mats)
            {
                try
                {
                    if (!m.TryLoad<UMaterialInterface>(out var material)) continue;
                    var p = new CMaterialParams2();
                    material.GetParams(p, EMaterialDepth.AllLayersNoRef);
                    foreach (var t in p.Textures.Values)
                        if (t.TryLoad<UTexture>(out var tex) && tex.Owner != null)
                        {
                            string tp = prov.FixPath(tex.Owner.Name);
                            int dot = tp.LastIndexOf('.'); if (dot > tp.LastIndexOf('/')) tp = tp.Substring(0, dot);
                            (map.TryGetValue(tex.Name.ToLowerInvariant(), out var s) ? s : map[tex.Name.ToLowerInvariant()] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(tp);
                        }
                }
                catch (Exception) { }
            }
        }
        return map;
    }

    static Dictionary<string, List<string>> NameIndex(IFileProvider prov)
    {
        var index = new Dictionary<string, List<string>>();
        foreach (var gf in prov.Files.Values)
        {
            string p = gf.Path;
            if (!p.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase) || !(p.StartsWith("Client/Content/", StringComparison.OrdinalIgnoreCase) || p.StartsWith("Engine/Content/", StringComparison.OrdinalIgnoreCase))) continue;
            string pkg = p.Substring(0, p.Length - ".uasset".Length), name = pkg.Substring(pkg.LastIndexOf('/') + 1).ToLowerInvariant();
            (index.TryGetValue(name, out var l) ? l : index[name] = new List<string>()).Add(pkg);
        }
        return index;
    }
}
