using System.Text;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Objects.Core.Math;
using CUE4Parse.UE4.Objects.Engine.VectorField;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract.Niagara;

// Vector fields for the transforms file (v5.1): a NiagaraDataInterfaceVectorField's SampleField is evaluated from its
// VectorFieldStatic asset. The extractor writes the asset as <asset>.vectorfield.json next to its package path below the
// export root (Engine/Plugins/FX/Niagara/Content/VectorFields/Assets/TilingCurl32.vectorfield.json beside Client/...), so
// niagara_vm.py (vector fields section, same rules) and a later --niagara-json run can read it without the paks.

/// <summary>A VectorFieldStatic: size, bounds and the voxels as stored (FFloat16Color, x fastest).</summary>
public sealed class VectorFieldData
{
    public const string Format = "wuwa.vector_field";
    public const string Suffix = ".vectorfield.json";
    public const string Encoding_ = "base64 of SizeX*SizeY*SizeZ FFloat16Color (r, g, b, a half floats, little endian), x fastest, then y, then z";

    public string Asset;
    public int[] Size;
    public double[] Lo, Hi;
    public double Intensity;
    public bool AllowCpuAccess;
    public byte[] Raw;              // the bulk data as stored
    float[] rgba;

    /// <summary>From the loaded asset; null with a reason when it has no voxel data of the stated size.</summary>
    public static VectorFieldData FromAsset(UVectorFieldStatic f, string asset, out string reason)
    {
        reason = null;
        var size = new[] { f.GetOrDefault("SizeX", 0), f.GetOrDefault("SizeY", 0), f.GetOrDefault("SizeZ", 0) };
        var b = f.GetOrDefault<FBox>("Bounds");
        var raw = f.SourceData?.Data;
        long n = (long)size[0] * size[1] * size[2];
        if (n <= 0 || raw == null || raw.Length != n * 8) { reason = $"no voxel data (size {string.Join("x", size)}, {raw?.Length ?? 0} bytes)"; return null; }
        return new VectorFieldData
        {
            Asset = asset, Size = size, Lo = new double[] { b.Min.X, b.Min.Y, b.Min.Z }, Hi = new double[] { b.Max.X, b.Max.Y, b.Max.Z },
            Intensity = f.GetOrDefault("Intensity", 1f), AllowCpuAccess = f.GetOrDefault("bAllowCPUAccess", false), Raw = raw,
        };
    }

    public static VectorFieldData FromJson(JObject doc)
    {
        if ((string)doc["format"] != Format) return null;
        var d = new VectorFieldData
        {
            Asset = (string)doc["asset"], Size = doc["size"].Select(x => (int)x).ToArray(),
            Lo = doc["boundsMin"].Select(x => (double)x).ToArray(), Hi = doc["boundsMax"].Select(x => (double)x).ToArray(),
            Intensity = (double?)doc["intensity"] ?? 1.0, AllowCpuAccess = (bool?)doc["allowCpuAccess"] ?? false,
            Raw = Convert.FromBase64String((string)doc["data"]),
        };
        if (d.Raw.Length != (long)d.Size[0] * d.Size[1] * d.Size[2] * 8) throw new InvalidDataException($"vector field data: {d.Raw.Length} bytes for size {string.Join("x", d.Size)}");
        return d;
    }

    public string ToJson() => new JObject
    {
        ["format"] = Format, ["version"] = 1, ["asset"] = Asset, ["size"] = new JArray(Size),
        ["boundsMin"] = new JArray(Lo), ["boundsMax"] = new JArray(Hi), ["intensity"] = Intensity, ["allowCpuAccess"] = AllowCpuAccess,
        ["encoding"] = Encoding_, ["data"] = Convert.ToBase64String(Raw),
    }.ToString(Formatting.Indented);

    /// <summary>UVectorFieldStatic::FilteredSample (UE 4.26 CPU path): trilinear between voxel centres, wrap on tiled axes, clamp
    /// on the others. Null for a non-finite position. Same arithmetic as niagara_vm.py VectorField.sample.</summary>
    public double[] Sample(double[] p, bool[] tile)
    {
        if (rgba == null)
        {
            var r = new float[Raw.Length / 2];
            for (int k = 0; k < r.Length; k++) r[k] = (float)BitConverter.ToHalf(Raw, 2 * k);
            rgba = r;
        }
        var i0 = new int[3]; var i1 = new int[3]; var a = new double[3];
        for (int k = 0; k < 3; k++)
        {
            if (!double.IsFinite(p[k])) return null;
            int s = Size[k];
            double x = (p[k] - Lo[k]) / (Hi[k] - Lo[k]) * s - 0.5;
            double f = Math.Floor(x);
            a[k] = x - f;
            if (tile[k]) { i0[k] = (int)(f - s * Math.Floor(f / s)); i1[k] = (i0[k] + 1) % s; }
            else { i0[k] = (int)Math.Clamp(f, 0, s - 1); i1[k] = (int)Math.Clamp(f + 1, 0, s - 1); }
        }
        int sx = Size[0], sy = Size[1];
        var outv = new double[3];
        for (int c = 0; c < 3; c++)
        {
            double V(int x, int y, int z) => rgba[4 * (x + sx * (y + sy * z)) + c];
            double c00 = V(i0[0], i0[1], i0[2]) * (1 - a[0]) + V(i1[0], i0[1], i0[2]) * a[0];
            double c10 = V(i0[0], i1[1], i0[2]) * (1 - a[0]) + V(i1[0], i1[1], i0[2]) * a[0];
            double c01 = V(i0[0], i0[1], i1[2]) * (1 - a[0]) + V(i1[0], i0[1], i1[2]) * a[0];
            double c11 = V(i0[0], i1[1], i1[2]) * (1 - a[0]) + V(i1[0], i1[1], i1[2]) * a[0];
            double c0 = c00 * (1 - a[1]) + c10 * a[1];
            double c1 = c01 * (1 - a[1]) + c11 * a[1];
            outv[c] = c0 * (1 - a[2]) + c1 * a[2];
        }
        return outv;
    }
}

/// <summary>One vector field DI: its field (null = no Field set: UE outputs 0) and tiling axes.</summary>
public sealed class FieldSampler
{
    public readonly VectorFieldData Field;
    public readonly bool[] Tile;
    public FieldSampler(VectorFieldData field, bool[] tile) { Field = field; Tile = tile; }
    public double[] Sample(double[] p) => Field == null ? new[] { 0.0, 0.0, 0.0 } : Field.Sample(p, Tile);
}

/// <summary>Where the transforms writer gets vector fields from while it builds one file (thread-local: set by Use).</summary>
public static class VectorFields
{
    public const string Note = "sampled from the field asset (<asset>.vectorfield.json below the export root): FilteredSample, DI tiling";
    public const string Missing = "field asset not found next to the exports (<asset>.vectorfield.json below the export root): its " +
                                  "SampleField calls stay symbolic; export it with the extractor / FModel chain export";

    [ThreadStatic] static Func<string, VectorFieldData> resolver;
    [ThreadStatic] static List<(string asset, bool found)> used;

    /// <summary>Resolver for the next Build on this thread: package path ('Engine/Plugins/.../TilingCurl32') -> field or null.</summary>
    public static Func<string, VectorFieldData> Resolver { get => resolver; set => resolver = value; }

    /// <summary>Fields met by the current Build (asset, found), in first-use order.</summary>
    public static List<(string asset, bool found)> Used => used ??= new();

    /// <summary>NiagaraDataInterfaceVectorField export -> sampler, or null when its field asset cannot be had.</summary>
    public static FieldSampler For(JObject di)
    {
        var p = di["Properties"] as JObject;
        var tile = new[] { "bTileX", "bTileY", "bTileZ" }.Select(k => p != null && p[k] != null && (bool)p[k]).ToArray();
        string objPath = p?["Field"] is JObject fo ? (string)fo["ObjectPath"] : null;
        if (string.IsNullOrEmpty(objPath)) return new FieldSampler(null, tile);
        string leaf = objPath.Substring(objPath.LastIndexOf('/') + 1);
        string asset = leaf.Contains('.') ? objPath.Substring(0, objPath.LastIndexOf('.')) : objPath;
        VectorFieldData f = null;
        try { f = resolver?.Invoke(asset); } catch { f = null; }
        int k = Used.FindIndex(u => u.asset == asset);
        if (k < 0) Used.Add((asset, f != null));
        else if (f != null) Used[k] = (asset, true);
        return f != null ? new FieldSampler(f, tile) : null;
    }

    /// <summary>The export root of a package JSON path (the folder holding Client\ and Engine\), or null.</summary>
    public static string ExportRoot(string path)
    {
        var parts = Path.GetFullPath(path).Replace('\\', '/').Split('/');
        for (int k = parts.Length - 2; k > 0; k--)
            if (parts[k] == "Client" && parts[k + 1] == "Content") return string.Join("/", parts.Take(k));
        return null;
    }

    /// <summary>Resolver reading &lt;asset&gt;.vectorfield.json below the given roots (first hit), cached.</summary>
    public static Func<string, VectorFieldData> FromDisk(IEnumerable<string> roots)
    {
        var rs = roots.Where(r => r != null).ToList();
        var cache = new Dictionary<string, VectorFieldData>(StringComparer.OrdinalIgnoreCase);
        return asset =>
        {
            foreach (var root in rs)
            {
                string path = Path.Combine(root, asset.Replace('/', Path.DirectorySeparatorChar) + VectorFieldData.Suffix);
                lock (cache)
                {
                    if (!cache.TryGetValue(path, out var f))
                        cache[path] = f = File.Exists(path) ? VectorFieldData.FromJson(JObject.Parse(File.ReadAllText(path, Encoding.UTF8))) : null;
                    if (f != null) return f;
                }
            }
            return null;
        };
    }
}
