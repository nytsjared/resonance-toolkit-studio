using System.Diagnostics;
using System.Text;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse.UE4.Assets.Exports.SkeletalMesh;
using CUE4Parse.UE4.Assets.Exports.StaticMesh;
using CUE4Parse.UE4.Objects.UObject;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>The World Asset Picker's export: scene meshes with their material chains and textures (the same walk and files as
/// a map export, files already in the export root skipped), a flat picture of each in UI/Thumbnails (indexed in
/// WW_Thumbnails.json) and one row per mesh in WW_MeshCatalog.json (read, updated, written whole, so several runs add up).</summary>
public static class SceneExport
{
    public const string IndexFile = "Client/Content/Aki/WW_MeshCatalog.json";
    public const string Format = "wuwa.mesh_catalog";
    public const int Version = 1;
    /// <summary>The picture: 256 px, seen from 45 degrees around and 30 degrees above.</summary>
    public const float PictureYaw = 45, PicturePitch = 30;

    /// <summary>Companions: the lower-detail, shadow, billboard and proxy meshes beside the main one (SM_x_LOD1, SM_x_Shadow ...).
    /// AllLods: every detail level of each mesh in one file (&lt;mesh&gt;_lods.uemodel) beside the LOD0 file.</summary>
    public record Options(bool Companions = false, bool AllLods = false, bool Pictures = true);

    /// <summary>Meshes = meshes walked; Packages = packages written this run (meshes, materials, textures); Done = the meshes
    /// that were read and walked without an error (the picker marks only these as exported).</summary>
    public record Result(int Meshes, int Packages, int AlreadyPresent, int Missing, int Errors, int Pictures, int PicturesFailed,
                         string Index, double Seconds, bool Cancelled, List<string> Done);

    static string Leaf(string p) => p.Substring(p.LastIndexOf('/') + 1);

    /// <summary>The companion packages of a mesh that are in the paks.</summary>
    public static List<string> CompanionsOf(IFileProvider prov, string package)
    {
        var list = new List<string>();
        foreach (var suffix in new[] { "_Shadow", "_Bill", "_Proxy" }.Concat(Enumerable.Range(1, 7).Select(i => "_LOD" + i)).Concat(Enumerable.Range(1, 3).Select(i => "_Bill_LOD" + i)))
            if (prov.TryGetGameFile(package + suffix + ".uasset", out _)) list.Add(package + suffix);
        return list;
    }

    /// <summary>What the index says about a mesh: bounds (m), triangles of LOD0, material slots and their masters.</summary>
    public sealed class MeshInfo
    {
        public double[] Size; public int Triangles; public int Lods;
        public List<(string Slot, string Material)> Slots = new();
        public List<string> Masters = new();
        public string Error;
    }

    public static MeshInfo Describe(IFileProvider prov, string package, out UObject mesh)
    {
        var info = new MeshInfo();
        mesh = null;
        try
        {
            mesh = prov.LoadPackageObject(package + "." + Leaf(package));
            IEnumerable<(string, FPackageIndex)> slots;
            if (mesh is UStaticMesh sm)
            {
                if (sm.RenderData?.Bounds is { } b) info.Size = new[] { b.BoxExtent.X / 50.0, b.BoxExtent.Y / 50.0, b.BoxExtent.Z / 50.0 };
                info.Lods = sm.RenderData?.LODs?.Length ?? 0;
                info.Triangles = sm.RenderData?.LODs is { Length: > 0 } lods ? lods[0].Sections.Sum(s => s.NumTriangles) : 0;
                slots = sm.StaticMaterials?.Select(s => (s.MaterialSlotName.Text, s.MaterialInterface)) ?? Enumerable.Empty<(string, FPackageIndex)>();
            }
            else if (mesh is USkeletalMesh sk)
            {
                var b = sk.ImportedBounds;
                info.Size = new[] { b.BoxExtent.X / 50.0, b.BoxExtent.Y / 50.0, b.BoxExtent.Z / 50.0 };
                info.Lods = sk.LODModels?.Length ?? 0;
                info.Triangles = sk.LODModels is { Length: > 0 } sl ? sl[0].Sections.Sum(x => x.NumTriangles) : 0;
                slots = sk.SkeletalMaterials?.Select(s => (s.MaterialSlotName.Text, s.MaterialInterface)) ?? Enumerable.Empty<(string, FPackageIndex)>();
            }
            else { info.Error = "not a mesh"; return info; }
            foreach (var (name, mi) in slots)
            {
                string path = mi?.ResolvedObject is { } ro ? Rules.PackageOfObjectPath(ro.GetPathName()) ?? ro.GetPathName() : null;
                info.Slots.Add((name, path));
                if (mi != null && mi.TryLoad<UMaterialInterface>(out var mat))
                {
                    UMaterialInterface m = mat;
                    while (m is UMaterialInstance inst && inst.Parent != null && inst.Parent.TryLoad<UMaterialInterface>(out var par)) m = par;
                    if (m != null && !info.Masters.Contains(m.Name)) info.Masters.Add(m.Name);
                }
            }
        }
        catch (Exception e) when (e is not OperationCanceledException) { info.Error = e.GetType().Name + ": " + e.Message.Split('\n')[0]; }
        return info;
    }

    public static Result Run(IFileProvider prov, string exportRoot, IReadOnlyList<SceneCatalog.Entry> entries, Options opt, Action<string> log,
                             CancellationToken cancel = default, Action<int, int, string> progress = null, string gameVersion = null)
    {
        var sw = Stopwatch.StartNew();
        Directory.CreateDirectory(exportRoot);
        using var imports = new ImportCache();   // the picker's description and the export open the same packages
        var ex = new ChainExtractor(prov, new ChainOptions
        {
            OutDir = exportRoot, MaxPackages = int.MaxValue, WriteNiagaraTransforms = false, Cancel = cancel, FollowBullets = false,
            AllLods = opt.AllLods, BinaryBatch = 4 * ChainExtractor.BatchThreads, Log = log,
        });
        var rows = new List<(SceneCatalog.Entry E, MeshInfo Info, string Picture)>();
        int pictures = 0, picturesFailed = 0, done = 0, total = entries.Count;
        bool cancelled = false;
        var thumbIndex = opt.Pictures ? Thumbnails.ReadIndex(exportRoot) : null;
        try
        {
            foreach (var e in entries)
            {
                cancel.ThrowIfCancellationRequested();
                progress?.Invoke(done, total, e.Name);
                var info = Describe(prov, e.Package, out var mesh);
                string picture = null;
                if (info.Error == null)
                {
                    ex.Run(e.Package, "<picker>");
                    foreach (var (_, mat) in info.Slots)
                        if (mat != null) ex.Run(mat, "<picker>");
                    if (opt.Companions)
                        foreach (var c in CompanionsOf(prov, e.Package)) ex.Run(c, "<picker>");
                    if (opt.Pictures && mesh != null)
                    {
                        try
                        {
                            var px = Thumbnails.RenderMeshFlat(mesh, Thumbnails.Size, Thumbnails.Supersample, PictureYaw, PicturePitch, Thumbnails.TextureSize);
                            if (px != null)
                            {
                                string key = Thumbnails.KeyOf(e.Package);
                                picture = Thumbnails.FileRel(key, false);
                                string file = Path.Combine(exportRoot, picture.Replace('/', Path.DirectorySeparatorChar));
                                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                                Png.WriteRgba8(file, Thumbnails.Size, Thumbnails.Size, px);
                                ((JObject)thumbIndex!["entries"]!)[key] = new JObject
                                {
                                    ["group"] = "scene", ["file"] = picture, ["full"] = null, ["mtime"] = File.GetLastWriteTimeUtc(file).ToString("yyyy-MM-ddTHH:mm:ssZ"),
                                    ["mesh"] = key,
                                };
                                pictures++;
                            }
                            else picturesFailed++;
                        }
                        catch (Exception x) when (x is not OperationCanceledException) { picturesFailed++; log?.Invoke($"warning: picture of {e.Package}: {x.Message.Split('\n')[0]}"); }
                    }
                }
                else log?.Invoke($"error: {e.Package}: {info.Error}");
                rows.Add((e, info, picture));
                done++;
            }
        }
        catch (OperationCanceledException) { cancelled = true; }
        try { ex.Flush(); } catch (OperationCanceledException) { cancelled = true; }
        if (thumbIndex != null && pictures > 0) Thumbnails.WriteIndex(exportRoot, thumbIndex);
        var failed = ex.Errors.Select(x => x.Package).Where(x => x != null).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var listed = ex.Exported.GroupBy(x => x.Package, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Files, StringComparer.OrdinalIgnoreCase);
        var written = rows.Where(r => r.Info.Error == null && !failed.Contains(r.E.Package) && Written(listed.GetValueOrDefault(r.E.Package), exportRoot)).ToList();
        string index = WriteIndex(exportRoot, written, gameVersion ?? ShaderAssets.GameVersionOf(prov));
        ExportRecord.AddShared(exportRoot, "world_assets", ex.Exported);
        foreach (var w in ex.Warnings) log?.Invoke($"warning: {w.Package}: {w.Error}");
        foreach (var er in ex.Errors) log?.Invoke($"error: {er.Package}: {er.Error}");
        foreach (var m in ex.Missing.Take(20)) log?.Invoke($"missing: {m.Reference} (from {m.From}): {m.Reason}");
        int present = ex.Exported.Count(x => x.Files.Count > 0 && x.Files.All(f => f.EndsWith("(already present)")));
        progress?.Invoke(done, total, cancelled ? "cancelled" : "done");
        return new Result(rows.Count, ex.Exported.Count - present, present, ex.Missing.Count, ex.Errors.Count + rows.Count(r => r.Info.Error != null),
                          pictures, picturesFailed, index, sw.Elapsed.TotalSeconds, cancelled,
                          written.Select(r => r.E.Package).ToList());
    }

    /// <summary>True when the exporter listed the mesh package, logged no error for it, and its files are on disk (a cancelled run
    /// can leave the last batch unwritten).</summary>
    static bool Written(List<string> files, string root)
    {
        if (files == null || files.Count == 0) return false;
        return files.Select(f => f.Replace(" (already present)", "")).All(f => File.Exists(Path.Combine(root, f.Replace('/', Path.DirectorySeparatorChar))));
    }

    /// <summary>The exported meshes as rows of WW_MeshCatalog.json: the file is read, these rows replace the ones with the same
    /// key and the whole file is written again (atomically), so picker runs add up.</summary>
    static string WriteIndex(string exportRoot, List<(SceneCatalog.Entry E, MeshInfo Info, string Picture)> rows, string gameVersion)
    {
        string path = Path.Combine(exportRoot, IndexFile.Replace('/', Path.DirectorySeparatorChar));
        var doc = ReadIndex(exportRoot);
        var entries = (JObject)doc["entries"]!;
        string now = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        foreach (var (e, info, picture) in rows)
        {
            string key = Thumbnails.KeyOf(e.Package);
            string mfile = e.Package + ".uemodel";
            entries[key] = new JObject
            {
                ["package"] = e.Package, ["name"] = e.Name, ["mesh"] = e.Mesh, ["file"] = mfile,
                ["group"] = e.Group, ["subtype"] = e.Subtype, ["region"] = e.Look, ["country"] = e.Country, ["area"] = e.Area,
                ["set"] = e.Set, ["type"] = e.Type, ["kit"] = e.Kit, ["kind_folder"] = e.KindFolder, ["interactive"] = e.Interactive,
                ["size_m"] = info.Size == null ? null : new JArray(info.Size.Select(v => Math.Round(v, 3))),
                ["triangles"] = info.Triangles > 0 ? info.Triangles : null, ["lods"] = info.Lods,
                ["slots"] = new JArray(info.Slots.Select(s => new JObject { ["name"] = s.Slot, ["material"] = s.Material })),
                ["masters"] = new JArray(info.Masters),
                ["thumbnail"] = picture, ["game_version"] = gameVersion, ["exported"] = now,
            };
        }
        doc["generated"] = now;
        doc["note"] = "entries: {package path, lower case: row}; one row per mesh exported from the World Asset Picker. file = the mesh below the " +
                      "export root; group / subtype = purpose, region = the region filter (a Common mesh takes its style set's country), size_m = " +
                      "bounding box in metres (x, y, z), slots = material slots and their material package, masters = the master material of each, " +
                      "thumbnail = picture below the export root (also in UI/Thumbnails/WW_Thumbnails.json).";
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        AtomicFile.WriteAllText(path, doc.ToString(Formatting.Indented) + "\n", new UTF8Encoding(false));
        return path;
    }

    public static JObject ReadIndex(string exportRoot)
    {
        string path = Path.Combine(exportRoot, IndexFile.Replace('/', Path.DirectorySeparatorChar));
        try
        {
            if (File.Exists(path) && JObject.Parse(File.ReadAllText(path, Encoding.UTF8)) is { } d && d["entries"] is JObject) return d;
        }
        catch (JsonException) { }
        return new JObject { ["format"] = Format, ["version"] = Version, ["entries"] = new JObject() };
    }
}
