using System.Globalization;
using System.Text;
using AssetRipper.TextureDecoder.Bc;
using AssetRipper.TextureDecoder.Rgb.Formats;
using CUE4Parse.UE4.Assets.Exports.Texture;

// Lossless float texture export: the top mip of a floating-point texture written as OpenEXR, values exactly as stored.
// The same file is compiled into WuwaExtract.Core (wuwa_extract) and, in the FModel fork, into CUE4Parse-Conversion
// (TextureExporter, normal FModel export); WUWA_IN_CONVERSION picks the namespace.
#if WUWA_IN_CONVERSION
namespace CUE4Parse_Conversion.Textures;
#else
namespace WuwaExtract;
#endif

public static class FloatExr
{
    public const string RowsNote = "file rows top-down: OpenEXR standard, file row 0 = dataWindow ymin = the texture's top row = UE row 0 (no flip); " +
                                   "Blender and other OpenEXR readers present it bottom-up (image.pixels row 0 = the texture's bottom row)";

    /// <summary>Channels of a float pixel format as stored: (names in memory order, bytes per channel), or null when the format is
    /// not one of the uncompressed float formats (BC6H and 8-bit formats are not handled here).</summary>
    static (string[] names, int bytes, bool packed)? Layout(EPixelFormat f) => f switch
    {
        EPixelFormat.PF_FloatRGBA => (new[] { "R", "G", "B", "A" }, 2, false),
        EPixelFormat.PF_A32B32G32R32F => (new[] { "R", "G", "B", "A" }, 4, false),   // memory order R, G, B, A (DXGI R32G32B32A32_FLOAT)
        EPixelFormat.PF_R32G32B32F => (new[] { "R", "G", "B" }, 4, false),
        EPixelFormat.PF_G16R16F or EPixelFormat.PF_G16R16F_FILTER => (new[] { "R", "G" }, 2, false),   // memory order R, G
        EPixelFormat.PF_G32R32F => (new[] { "R", "G" }, 4, false),
        EPixelFormat.PF_R16F or EPixelFormat.PF_R16F_FILTER => (new[] { "R" }, 2, false),
        EPixelFormat.PF_R32_FLOAT => (new[] { "R" }, 4, false),
        EPixelFormat.PF_FloatRGB or EPixelFormat.PF_FloatR11G11B10 => (new[] { "R", "G", "B" }, 2, true),  // R11G11B10 -> half, exact
        _ => null,
    };

    public static bool IsFloat(EPixelFormat f) => Layout(f) != null;

    /// <summary>OpenEXR (scanline, uncompressed) of the texture's first mip with data, plus the sidecar JSON. Null with a reason when
    /// the texture is not a plain 2D float texture or its mip data is missing / too short.</summary>
    public static (byte[] exr, string json)? Encode(UTexture texture, out string reason)
    {
        reason = null;
        var lay = Layout(texture.Format);
        if (lay == null) { reason = "not a float pixel format"; return null; }
        if (texture is not UTexture2D) { reason = $"{texture.GetType().Name}: only 2D textures"; return null; }
        int index = texture.GetFirstMipIndex();
        var mip = texture.GetFirstMip();
        var data = mip?.BulkData?.Data;
        if (mip == null || data == null) { reason = "no mip data"; return null; }
        var (names, bytes, packed) = lay.Value;
        int w = mip.SizeX, h = mip.SizeY, srcPx = packed ? 4 : names.Length * bytes;
        if (mip.SizeZ > 1) { reason = $"SizeZ {mip.SizeZ}"; return null; }
        if (data.Length < (long)w * h * srcPx) { reason = $"mip data {data.Length} bytes < {w} x {h} x {srcPx}"; return null; }
        var outp = Write(w, h, names, bytes, new[] { ("wuwaPixelFormat", texture.Format.ToString()), ("wuwaRows", RowsNote) }, (y, k, x, o, p) =>
        {
            long src = ((long)y * w + x) * srcPx;   // UE rows are top-down: file row y = texture row y
            if (!packed) Array.Copy(data, src + k * bytes, o, p, bytes);
            else
            {   // R11G11B10: R bits 0-10 (e5m6), G 11-21 (e5m6), B 22-31 (e5m5); unsigned, same exponent bias as half
                uint v = BitConverter.ToUInt32(data, (int)src);
                ushort hv = k switch { 0 => (ushort)((v & 0x7FF) << 4), 1 => (ushort)(((v >> 11) & 0x7FF) << 4), _ => (ushort)(((v >> 22) & 0x3FF) << 5) };
                BitConverter.GetBytes(hv).CopyTo(o, p);
            }
        });
        string json = "{\n" +
                      $"  \"format\": \"wuwa.float_texture\",\n  \"version\": 1,\n  \"texture\": \"{texture.Name}\",\n" +
                      $"  \"pixelFormat\": \"{texture.Format}\",\n  \"mip\": {index},\n  \"width\": {w},\n  \"height\": {h},\n" +
                      $"  \"channels\": [{string.Join(", ", names.Select(n => $"\"{n}\""))}],\n  \"pixelType\": \"{(bytes == 2 ? "half" : "float")}\",\n" +
                      $"  \"values\": \"exactly as stored{(packed ? " (R11G11B10 widened to half, exact)" : "")}: no tone mapping, clamp, sRGB or normalisation\",\n" +
                      $"  \"rows\": \"{RowsNote}\"\n" + "}\n";
        return (outp, json);
    }

    /// <summary>Scanline OpenEXR, uncompressed, w x h, channels `names` (memory order k), `bytes` per channel (2 half, 4 float).
    /// put(y, k, x, out, pos) writes channel k of pixel (x, file row y) at out[pos]. String attributes are added to the header.</summary>
    internal static byte[] Write(int w, int h, string[] names, int bytes, (string name, string value)[] strings, Action<int, int, int, byte[], long> put)
    {
        byte pixelType = bytes == 2 ? (byte)1 : (byte)2;   // 1 HALF, 2 FLOAT
        var sorted = names.Select((n, k) => (n, k)).OrderBy(c => c.n, StringComparer.Ordinal).ToArray();   // EXR stores channels alphabetically

        var head = new MemoryStream();
        var hw = new BinaryWriter(head);
        hw.Write(20000630); hw.Write(2);   // magic, version 2, scanline single part
        void Attr(string name, string type, byte[] value)
        {
            hw.Write(Encoding.ASCII.GetBytes(name)); hw.Write((byte)0);
            hw.Write(Encoding.ASCII.GetBytes(type)); hw.Write((byte)0);
            hw.Write(value.Length); hw.Write(value);
        }
        byte[] Bytes(Action<BinaryWriter> f) { var m = new MemoryStream(); var b = new BinaryWriter(m); f(b); b.Flush(); return m.ToArray(); }
        byte[] Box() => Bytes(b => { b.Write(0); b.Write(0); b.Write(w - 1); b.Write(h - 1); });
        Attr("channels", "chlist", Bytes(b =>
        {
            foreach (var (n, _) in sorted)
            {
                b.Write(Encoding.ASCII.GetBytes(n)); b.Write((byte)0);
                b.Write((int)pixelType); b.Write((byte)0); b.Write(new byte[3]); b.Write(1); b.Write(1);   // pLinear 0, reserved, x/y sampling 1
            }
            b.Write((byte)0);
        }));
        Attr("compression", "compression", new byte[] { 0 });   // NONE: the stored bits, nothing else
        Attr("dataWindow", "box2i", Box());
        Attr("displayWindow", "box2i", Box());
        Attr("lineOrder", "lineOrder", new byte[] { 0 });       // INCREASING_Y
        Attr("pixelAspectRatio", "float", BitConverter.GetBytes(1f));
        Attr("screenWindowCenter", "v2f", new byte[8]);
        Attr("screenWindowWidth", "float", BitConverter.GetBytes(1f));
        foreach (var (n, v) in strings) Attr(n, "string", Encoding.ASCII.GetBytes(v));
        hw.Write((byte)0);
        hw.Flush();

        int lineBytes = w * names.Length * bytes;
        long tableStart = head.Length, dataStart = tableStart + 8L * h;
        var outp = new byte[dataStart + (long)h * (8 + lineBytes)];
        head.ToArray().CopyTo(outp, 0);
        for (int y = 0; y < h; y++)
        {
            long lo = dataStart + (long)y * (8 + lineBytes);
            BitConverter.GetBytes(lo).CopyTo(outp, tableStart + 8L * y);
            BitConverter.GetBytes(y).CopyTo(outp, lo);
            BitConverter.GetBytes(lineBytes).CopyTo(outp, lo + 4);
            long p = lo + 8;
            foreach (var (_, k) in sorted)
                for (int x = 0; x < w; x++, p += bytes) put(y, k, x, outp, p);
        }
        return outp;
    }

    // ------------------------------------------------------------------ TextureCube -> equirectangular .exr per mip

    public const string CubeConvention =
        "Blender Environment Texture (Equirectangular) convention: pixel centre (u, v) = ((i + 0.5) / W, (j + 0.5) / H) with j counted " +
        "from the BOTTOM row (Blender pixels; the file stores rows top-down as OpenEXR does); Blender direction d = (cos(phi) cos(theta), " +
        "cos(phi) sin(theta), sin(phi)), theta = (0.5 - u) 2 pi, phi = (v - 0.5) pi; so the centre column faces +X, u = 0.25 faces +Y " +
        "(Blender), the top row +Z. UE direction = (d.x, -d.y, d.z) (UE is left-handed, Y mirrored); the cube is sampled at that UE " +
        "direction with the D3D face table (faces +X, -X, +Y, -Y, +Z, -Z = UE world axes): bilinear within a face, clamped at face edges";

    /// <summary>The faces of one cube mip as float RGBA (6 x size x size x 4, rows top-down as stored), or null when the format
    /// is not handled. BC6H is decoded to half (exact), BC1 / 8-bit to x / 255.</summary>
    internal static float[][] CubeFaces(EPixelFormat f, byte[] data, int size, out string kind)
    {
        kind = null;
        int n = size * size;
        var faces = new float[6][];
        int blocks = Math.Max(1, (size + 3) / 4);
        switch (f)
        {
            case EPixelFormat.PF_BC6H:
            case EPixelFormat.PF_BC6H_Signed:
            {
                int fb = blocks * blocks * 16;
                if (data.Length < 6L * fb) return null;
                for (int i = 0; i < 6; i++)
                {
                    Bc6h.Decompress<ColorRGBA<Half>, Half>(data.AsSpan(i * fb, fb), size, size, f == EPixelFormat.PF_BC6H_Signed, out byte[] o);
                    var px = new float[n * 4];
                    for (int k = 0; k < n * 4; k++) px[k] = (float)BitConverter.ToHalf(o, k * 2);
                    for (int k = 0; k < n; k++) px[k * 4 + 3] = 1f;   // BC6H has no alpha
                    faces[i] = px;
                }
                kind = "BC6H decoded to half (exact)";
                return faces;
            }
            case EPixelFormat.PF_DXT1:
            {
                int fb = blocks * blocks * 8;
                if (data.Length < 6L * fb) return null;
                for (int i = 0; i < 6; i++)
                {
                    Bc1.Decompress<ColorRGBA<byte>, byte>(data.AsSpan(i * fb, fb), size, size, out byte[] o);
                    faces[i] = o.Take(n * 4).Select(b => b / 255f).ToArray();
                }
                kind = "8-bit (BC1) decoded to x / 255; sRGB curve NOT removed (see srgb)";
                return faces;
            }
            case EPixelFormat.PF_DXT5:
            case EPixelFormat.PF_BC7:
            {   // 8-bit, 16-byte blocks: decoded as the BC1 case
                int fb = blocks * blocks * 16;
                if (data.Length < 6L * fb) return null;
                for (int i = 0; i < 6; i++)
                {
                    byte[] o;
                    if (f == EPixelFormat.PF_DXT5) Bc3.Decompress<ColorRGBA<byte>, byte>(data.AsSpan(i * fb, fb), size, size, out o);
                    else Bc7.Decompress<ColorRGBA<byte>, byte>(data.AsSpan(i * fb, fb), size, size, out o);
                    faces[i] = o.Take(n * 4).Select(b => b / 255f).ToArray();
                }
                kind = $"8-bit ({(f == EPixelFormat.PF_DXT5 ? "BC3" : "BC7")}) decoded to x / 255; sRGB curve NOT removed (see srgb)";
                return faces;
            }
            case EPixelFormat.PF_B8G8R8A8:
            case EPixelFormat.PF_R8G8B8A8:
            {   // 8-bit uncompressed, 4 bytes a texel; memory order B, G, R, A (swapped to RGBA) or R, G, B, A
                if (data.Length < 6L * n * 4) return null;
                bool bgra = f == EPixelFormat.PF_B8G8R8A8;
                int r = bgra ? 2 : 0, b = bgra ? 0 : 2;
                for (int i = 0; i < 6; i++)
                {
                    var px = new float[n * 4];
                    for (int k = 0; k < n; k++)
                    {
                        int s = (i * n + k) * 4;
                        px[k * 4] = data[s + r] / 255f;
                        px[k * 4 + 1] = data[s + 1] / 255f;
                        px[k * 4 + 2] = data[s + b] / 255f;
                        px[k * 4 + 3] = data[s + 3] / 255f;
                    }
                    faces[i] = px;
                }
                kind = $"8-bit ({(bgra ? "B8G8R8A8, swapped to RGBA" : "R8G8B8A8")}) as stored, x / 255; sRGB curve NOT removed (see srgb)";
                return faces;
            }
        }
        var lay = Layout(f);
        if (lay == null) return null;
        var (names, bytes, packed) = lay.Value;
        int srcPx = packed ? 4 : names.Length * bytes;
        if (data.Length < 6L * n * srcPx) return null;
        for (int i = 0; i < 6; i++)
        {
            var px = new float[n * 4];
            for (int k = 0; k < n; k++)
            {
                long src = ((long)i * n + k) * srcPx;
                px[k * 4 + 3] = 1f;
                if (packed)
                {
                    uint v = BitConverter.ToUInt32(data, (int)src);
                    ushort[] hv = { (ushort)((v & 0x7FF) << 4), (ushort)(((v >> 11) & 0x7FF) << 4), (ushort)(((v >> 22) & 0x3FF) << 5) };
                    for (int c = 0; c < 3; c++) px[k * 4 + c] = (float)BitConverter.UInt16BitsToHalf(hv[c]);
                }
                else
                    for (int c = 0; c < names.Length; c++)
                        px[k * 4 + "RGBA".IndexOf(names[c][0])] = bytes == 2 ? (float)BitConverter.ToHalf(data, (int)(src + c * 2)) : BitConverter.ToSingle(data, (int)(src + c * 4));
            }
            faces[i] = px;
        }
        kind = $"{f} as stored (float)";
        return faces;
    }

    /// <summary>Bilinear sample (in face, clamped) of the cube at UE direction (x, y, z) with the D3D face table.</summary>
    static void SampleCube(float[][] faces, int size, double x, double y, double z, double[] rgba)
    {
        double ax = Math.Abs(x), ay = Math.Abs(y), az = Math.Abs(z);
        int f; double sc, tc, ma;
        if (ax >= ay && ax >= az) { f = x > 0 ? 0 : 1; sc = x > 0 ? -z : z; tc = -y; ma = ax; }
        else if (ay >= az) { f = y > 0 ? 2 : 3; sc = x; tc = y > 0 ? z : -z; ma = ay; }
        else { f = z > 0 ? 4 : 5; sc = z > 0 ? x : -x; tc = -y; ma = az; }
        double u = (sc / ma + 1) / 2, v = (tc / ma + 1) / 2;
        double xx = u * size - 0.5, yy = v * size - 0.5;
        int x0 = (int)Math.Floor(xx), y0 = (int)Math.Floor(yy);
        double fx = xx - x0, fy = yy - y0;
        int X0 = Math.Clamp(x0, 0, size - 1), X1 = Math.Clamp(x0 + 1, 0, size - 1), Y0 = Math.Clamp(y0, 0, size - 1), Y1 = Math.Clamp(y0 + 1, 0, size - 1);
        var px = faces[f];
        for (int c = 0; c < 4; c++)
        {
            double c00 = px[(Y0 * size + X0) * 4 + c], c10 = px[(Y0 * size + X1) * 4 + c], c01 = px[(Y1 * size + X0) * 4 + c], c11 = px[(Y1 * size + X1) * 4 + c];
            rgba[c] = (c00 * (1 - fx) + c10 * fx) * (1 - fy) + (c01 * (1 - fx) + c11 * fx) * fy;
        }
    }

    /// <summary>A TextureCube as one equirectangular float .exr per mip (mip 0: suffix "", mip N: ".mip&lt;N&gt;"), plus the sidecar
    /// JSON (wuwa.float_texture + source / faceSize / mips / convention). baseName = the file name the caller writes (without
    /// extension). Null with a reason when the format is not handled.</summary>
    public static (List<(string suffix, byte[] exr)> files, string json)? EncodeCube(UTexture texture, string baseName, out string reason)
    {
        reason = null;
        if (texture is not UTextureCube) { reason = "not a TextureCube"; return null; }
        var files = new List<(string, byte[])>();
        var mipsJson = new List<string>();
        string kind = null; int faceSize = 0;
        var mips = texture.PlatformData.Mips;
        for (int m = 0; m < mips.Length; m++)
        {
            if (!mips[m].EnsureValidBulkData(texture.MipDataProvider, m) || mips[m].BulkData?.Data is not { } data) continue;
            int size = mips[m].SizeX;
            var faces = CubeFaces(texture.Format, data, size, out var k);
            if (faces == null)
            {
                if (files.Count == 0) { reason = $"{texture.Format}: format not handled or mip data too short"; return null; }
                continue;
            }
            kind ??= k;
            if (files.Count == 0) faceSize = size;
            int W = 4 * size, H = 2 * size;
            var img = new float[W * H * 4];
            var c = new double[4];
            for (int row = 0; row < H; row++)          // file row (top-down); Blender row j = H - 1 - row
                for (int i = 0; i < W; i++)
                {
                    double u = (i + 0.5) / W, v = (H - 1 - row + 0.5) / H;
                    double th = (0.5 - u) * 2 * Math.PI, ph = (v - 0.5) * Math.PI;
                    double dx = Math.Cos(ph) * Math.Cos(th), dy = Math.Cos(ph) * Math.Sin(th), dz = Math.Sin(ph);
                    SampleCube(faces, size, dx, -dy, dz, c);
                    for (int ch = 0; ch < 4; ch++) img[(row * W + i) * 4 + ch] = (float)c[ch];
                }
            string suffix = files.Count == 0 && m == texture.GetFirstMipIndex() ? "" : $".mip{m}";
            var exr = Write(W, H, new[] { "R", "G", "B", "A" }, 4, new[] { ("wuwaPixelFormat", texture.Format.ToString()), ("wuwaSource", "TextureCube mip " + m), ("wuwaRows", RowsNote), ("wuwaCubeConvention", CubeConvention) },
                            (y, ch, x, o, p) => BitConverter.GetBytes(img[(y * W + x) * 4 + ch]).CopyTo(o, p));
            files.Add((suffix, exr));
            mipsJson.Add($"{{\"mip\": {m}, \"file\": \"{baseName}{suffix}.exr\", \"faceSize\": {size}, \"width\": {W}, \"height\": {H}}}");
        }
        if (files.Count == 0) { reason = "no mip data"; return null; }
        string json = "{\n" +
                      $"  \"format\": \"wuwa.float_texture\",\n  \"version\": 1,\n  \"texture\": \"{texture.Name}\",\n  \"source\": \"TextureCube\",\n" +
                      $"  \"pixelFormat\": \"{texture.Format}\",\n  \"srgb\": {(texture.SRGB ? "true" : "false")},\n  \"faceSize\": {faceSize},\n" +
                      $"  \"mips\": [\n    {string.Join(",\n    ", mipsJson)}\n  ],\n" +
                      $"  \"width\": {4 * faceSize},\n  \"height\": {2 * faceSize},\n" +
                      "  \"channels\": [\"R\", \"G\", \"B\", \"A\"],\n  \"pixelType\": \"float\",\n" +
                      $"  \"values\": \"faces {kind}; resampled to equirectangular (bilinear within a face): no tone mapping, clamp or normalisation\",\n" +
                      "  \"projection\": \"equirectangular, width = 4 x faceSize, height = 2 x faceSize\",\n" +
                      "  \"direction\": {\"centreColumn\": \"+X (UE and Blender)\", \"u0.25\": \"Blender +Y = UE -Y\", \"u0.75\": \"Blender -Y = UE +Y\", \"topRow\": \"+Z\", " +
                      "\"ueFromBlender\": \"(x, -y, z)\", \"handedness\": \"image as Blender's Environment Texture (right-handed, Z up); UE world is left-handed (Y mirrored)\", " +
                      "\"faceTable\": \"D3D: faces +X, -X, +Y, -Y, +Z, -Z of UE world space\"},\n" +
                      $"  \"convention\": \"{CubeConvention}\",\n" +
                      $"  \"rows\": \"{RowsNote}\"\n" + "}\n";
        return (files, json);
    }
}
