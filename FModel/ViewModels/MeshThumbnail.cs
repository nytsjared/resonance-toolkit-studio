using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse.UE4.Assets.Exports.SkeletalMesh;
using CUE4Parse.UE4.Assets.Exports.StaticMesh;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse_Conversion.Dto;
using CUE4Parse_Conversion.Options;
using CUE4Parse_Conversion.Textures;
using FModel.Settings;
using Serilog;
using SkiaSharp;

namespace FModel.ViewModels;

/// <summary>
/// Small still pictures of static / skeletal meshes for the explorer grid. No GPU involved: the lowest detail level of the
/// mesh is drawn by a tiny CPU rasterizer (depth buffer, simple lighting) using the material's base-colour texture when there is one.
/// Finished pictures are kept on disk, so a folder only has to be rendered once.
/// </summary>
public static class MeshThumbnail
{
    private const int CacheVersion = 5; // 5: wide, low meshes seen from above; 3: front/back directions fixed; 4: scene colour rules (arrays, tints, no packed maps)

    /// <summary>Bumped whenever the preview quality or angle changes, so folders know their pictures are out of date.</summary>
    public static int SettingsVersion;

    // ---------------------------------------------------------------- quality / angle

    private readonly record struct Profile(int OutSize, int Supersample, int TextureSize, EMeshQuality Lod, int MaxTriangles, string Key);

    private static Profile CurrentProfile() => UserSettings.Default.MeshPreviewQuality switch
    {
        EMeshPreviewQuality.Low => new Profile(256, 1, 128, EMeshQuality.Lowest, 60000, "L"),
        EMeshPreviewQuality.High or EMeshPreviewQuality.Ultra => new Profile(512, 2, 512, EMeshQuality.Highest, 150000, "H"),
        _ => new Profile(384, 2, 256, EMeshQuality.Highest, 100000, "M")
    };

    // Yaw is the direction the camera sits at, around the model (0 = on the +X side, 90 = on the +Y side).
    // In these games the characters look along +Y, so their front is seen from +Y, their back from -Y and their side from +X.
    /// <summary>A wide, low mesh (a bird with spread wings, a glider, a boat) seen from near the horizon is a thin line:
    /// such a mesh is drawn from a raised three-quarter view instead.</summary>
    public static (float Yaw, float Pitch) AngleFor(CUE4Parse.UE4.Assets.Exports.UObject mesh, float yaw, float pitch)
    {
        CUE4Parse.UE4.Objects.Core.Math.FVector? e = mesh switch
        {
            CUE4Parse.UE4.Assets.Exports.SkeletalMesh.USkeletalMesh sk => sk.ImportedBounds.BoxExtent,
            CUE4Parse.UE4.Assets.Exports.StaticMesh.UStaticMesh sm when sm.RenderData != null => sm.RenderData.Bounds.BoxExtent,
            _ => null
        };
        if (e is not { } x || pitch >= 25) return (yaw, pitch);
        float wide = MathF.Max(MathF.Abs(x.X), MathF.Abs(x.Y)), tall = MathF.Abs(x.Z);
        if (wide <= 0 || tall >= 0.35f * wide) return (yaw, pitch);
        return (MathF.Abs(yaw - 90) < 1 ? 60 : yaw, 35);
    }

    private static (float Yaw, float Pitch) CurrentAngle() => UserSettings.Default.MeshPreviewAngle switch
    {
        EMeshPreviewAngle.ThreeQuarter => (50f, 15f),
        EMeshPreviewAngle.Side => (0f, 8f),
        EMeshPreviewAngle.Back => (270f, 8f),
        _ => (90f, 8f) // front
    };

    // ---------------------------------------------------------------- disk cache

    private static string CacheDirectory => Path.Combine(WuwaData.Local, "MeshThumbs");

    // pictures drawn before the Studio had a folder of its own: read from the earlier place, unless cleared since
    private static readonly bool HasEarlier = Directory.Exists(WuwaData.EarlierPictures);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> Cleared = new();

    private static string CacheFile(GameFile asset, string variant = null)
    {
        // the archive's last write time is part of the key, so a patched game gets fresh pictures;
        // quality and angle are part of it so switching them back and forth reuses what was already drawn
        var key = $"{asset.Path}|{ExplorerSort.ContainerDate(asset).Ticks}|{CurrentProfile().Key}|{UserSettings.Default.MeshPreviewAngle}|v{CacheVersion}.{WuwaExtract.Thumbnails.RendererVersion}"
                  + (UserSettings.Default.MeshPreviewFlat ? "|flat" : "") + (variant != null ? "|" + variant : "");
        var hash = SHA1.HashData(Encoding.UTF8.GetBytes(key));
        return Path.Combine(CacheDirectory, Convert.ToHexString(hash) + ".png");
    }

    /// <summary>variant: another kind of picture of the same package (the Character Picker's head shots).</summary>
    public static byte[] TryReadCache(GameFile asset, string variant = null)
    {
        try
        {
            var file = CacheFile(asset, variant);
            if (File.Exists(file)) return File.ReadAllBytes(file);
            if (!HasEarlier || Cleared.ContainsKey(file)) return null;
            file = Path.Combine(WuwaData.EarlierPictures, Path.GetFileName(file));
            return File.Exists(file) ? File.ReadAllBytes(file) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Throws the cached picture of one mesh away (the World Asset Picker's Clear cache).</summary>
    public static void DeleteCache(GameFile asset)
    {
        try { var file = CacheFile(asset); Cleared[file] = true; if (File.Exists(file)) File.Delete(file); }
        catch { }
    }

    public static void WriteCache(GameFile asset, byte[] png, string variant = null)
    {
        try
        {
            Directory.CreateDirectory(CacheDirectory);
            File.WriteAllBytes(CacheFile(asset, variant), png);
        }
        catch
        {
            // the cache is only an optimisation
        }
    }

    // ---------------------------------------------------------------- export gate

    // Pictures and exports read the very same packages, skeletons and textures and use the same native decoders. They never run at the
    // same time: an export waits for the pictures in progress to finish, and pictures wait until no export is running.
    private static int _exportsActive;
    public static bool ExportRunning => Volatile.Read(ref _exportsActive) > 0;
    private static int _rendersActive;

    private sealed class ExportPause : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                Interlocked.Decrement(ref _exportsActive);
        }
    }

    /// <summary>Call before an export / bulk extract starts and dispose when it is over. No picture is drawn in between.</summary>
    public static async Task<IDisposable> PauseForExportAsync()
    {
        Interlocked.Increment(ref _exportsActive);
        var pause = new ExportPause();

        // pictures already being drawn take a second or two; wait for them, but never forever
        var deadline = Environment.TickCount64 + 15000;
        while (Volatile.Read(ref _rendersActive) > 0 && Environment.TickCount64 < deadline)
            await Task.Delay(25);

        return pause;
    }

    // ---------------------------------------------------------------- on-screen queue

    /// <summary>Raised when the pictures of the tiles on screen should be asked for again (settings changed, pictures reset).</summary>
    public static event Action VisibleRefreshRequested;
    public static void RequestVisibleRefresh() => VisibleRefreshRequested?.Invoke();

    private sealed record Job(Func<bool> Wanted, Func<byte[]> Draw, Action<byte[]> Done, Action Dropped);

    private static readonly object _queueLock = new();
    private static readonly LinkedList<Job> _queue = new();
    private static int _workers;
    private const int MaxWorkers = 2;   // drawing is CPU work and loads packages: two at a time keeps the app responsive
    private const int MaxQueued = 256;

    /// <summary>Queues a picture to draw. The newest request is drawn first (what the user scrolled to last); a request whose tile
    /// is no longer wanted when its turn comes (scrolled away) is dropped without drawing, and asked for again when the tile comes back.</summary>
    public static void Enqueue(Func<bool> wanted, Func<byte[]> draw, Action<byte[]> done, Action dropped)
    {
        var start = false;
        List<Job> overflow = null;
        lock (_queueLock)
        {
            _queue.AddFirst(new Job(wanted, draw, done, dropped));
            while (_queue.Count > MaxQueued)
            {
                (overflow ??= new List<Job>()).Add(_queue.Last!.Value);
                _queue.RemoveLast();
            }
            if (_workers < MaxWorkers)
            {
                _workers++;
                start = true;
            }
        }

        if (overflow != null)
            foreach (var job in overflow) job.Dropped();
        if (start) Task.Run(DrainQueue);
    }

    private static void DrainQueue()
    {
        while (true)
        {
            Job job;
            lock (_queueLock)
            {
                if (_queue.Count == 0)
                {
                    _workers--;
                    return;
                }
                job = _queue.First!.Value;
                _queue.RemoveFirst();
            }

            bool wanted;
            try { wanted = job.Wanted(); }
            catch { wanted = false; }
            if (!wanted)
            {
                job.Dropped();
                continue;
            }

            byte[] png = null;
            try
            {
                png = job.Draw();
            }
            catch (Exception e)
            {
                Log.Warning(e, "3D preview failed");
            }

            try { job.Done(png); }
            catch (Exception e) { Log.Warning(e, "3D preview could not be shown"); }
        }
    }

    // ---------------------------------------------------------------- rendering

    /// <summary>Renders the mesh to a PNG (transparent background), or returns null if there is nothing to draw.</summary>
    /// <summary>Runs a picture drawing of another window (the World Asset Picker) under the same rule as Render: it waits while
    /// an export runs, and an export waits for it.</summary>
    public static byte[] Guarded(Func<byte[]> draw, CancellationToken ct = default)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _rendersActive);
            if (Volatile.Read(ref _exportsActive) == 0) break;
            Interlocked.Decrement(ref _rendersActive);
            Thread.Sleep(50);
        }
        try { return draw(); }
        finally { Interlocked.Decrement(ref _rendersActive); }
    }

    public static byte[] Render(UObject mesh) => Render(() => mesh);

    /// <summary>As Render(UObject), but the mesh package is loaded only once no export runs (the load reads the same archives).</summary>
    public static byte[] Render(Func<UObject> load)
    {
        UObject mesh = null;
        // wait here (on the background worker) while an export is running
        while (true)
        {
            Interlocked.Increment(ref _rendersActive);
            if (Volatile.Read(ref _exportsActive) == 0) break;

            Interlocked.Decrement(ref _rendersActive);
            Thread.Sleep(50);
        }

        try
        {
            mesh = load();
            var profile = CurrentProfile();
            if (UserSettings.Default.MeshPreviewFlat)
            {   // WuWa fork: the flat look of Export Thumbnails, drawn by the same code (WuwaExtract.Thumbnails)
                var (yaw, pitch) = AngleFor(mesh, CurrentAngle().Yaw, CurrentAngle().Pitch);
                var rgba = WuwaExtract.Thumbnails.RenderMeshFlat(mesh, profile.OutSize, profile.Supersample, yaw, pitch, profile.TextureSize, profile.Lod);
                return rgba == null ? null : WuwaExtract.Png.Encode8(profile.OutSize, profile.OutSize, 4, rgba);
            }
            switch (mesh)
            {
                case UStaticMesh staticMesh:
                {
                    var dto = new StaticMeshDto(staticMesh, profile.Lod);
                    try { return RenderDto(dto, profile); }
                    finally { dto.Dispose(); }
                }
                case USkeletalMesh skeletalMesh:
                {
                    var dto = new SkeletalMeshDto(skeletalMesh, profile.Lod, exportMorphTarget: false);
                    try { return RenderDto(dto, profile); }
                    finally { dto.Dispose(); }
                }
            }
        }
        catch (Exception e)
        {
            Log.Debug(e, "Could not render a thumbnail for {Mesh}", mesh?.Name);
        }
        finally
        {
            Interlocked.Decrement(ref _rendersActive);
        }

        return null;
    }

    private sealed class TextureSample
    {
        public uint[] Pixels;
        public int Width;
        public int Height;
    }

    /// <summary>Everything the pixel shader needs about the scene lighting.</summary>
    private readonly record struct Lighting(float Dx, float Dy, float Dz, float Lx, float Ly, float Lz);

    private static byte[] RenderDto<TVertex>(MeshDto<TVertex> dto, Profile profile) where TVertex : struct, IMeshVertex
    {
        if (dto.LODs.Count == 0) return null;

        var lod = dto.LODs[dto.LODs.Count - 1]; // with a single quality kept, this is that one
        var vertices = lod.Vertices;
        var indices = lod.Indices;
        if (vertices.Length == 0 || indices.Length < 3) return null;

        var size = profile.OutSize * profile.Supersample; // drawn bigger, then scaled down: smooth edges
        var count = vertices.Length;
        var wx = new float[count];
        var wy = new float[count];
        var wz = new float[count];
        var nx = new float[count];
        var ny = new float[count];
        var nz = new float[count];
        var uu = new float[count];
        var vv = new float[count];
        for (var i = 0; i < count; i++)
        {
            wx[i] = vertices[i].Position.X;
            wy[i] = vertices[i].Position.Y;
            wz[i] = vertices[i].Position.Z;
            var normal = vertices[i].Normal;
            (nx[i], ny[i], nz[i]) = Normalize(normal.X, normal.Y, normal.Z);
            uu[i] = vertices[i].Uv.U;
            vv[i] = vertices[i].Uv.V;
        }

        // ----- camera (Unreal: X forward, Y right, Z up)
        var (yawDeg, pitchDeg) = CurrentAngle();
        var yaw = yawDeg * MathF.PI / 180f;
        var pitch = pitchDeg * MathF.PI / 180f;
        var dx = MathF.Cos(pitch) * MathF.Cos(yaw); // direction from the model towards the camera
        var dy = MathF.Cos(pitch) * MathF.Sin(yaw);
        var dz = MathF.Sin(pitch);
        var (fx, fy, fz) = (-dx, -dy, -dz);                        // view direction
        var (rx, ry, rz) = Normalize(Cross(0, 0, 1, fx, fy, fz));  // screen right
        var (ux, uy, uz) = Cross(fx, fy, fz, rx, ry, rz);          // screen up

        var sx = new float[count];
        var sy = new float[count];
        var sz = new float[count];
        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        for (var i = 0; i < count; i++)
        {
            sx[i] = wx[i] * rx + wy[i] * ry + wz[i] * rz;
            sy[i] = wx[i] * ux + wy[i] * uy + wz[i] * uz;
            sz[i] = wx[i] * fx + wy[i] * fy + wz[i] * fz; // bigger = further away
            if (sx[i] < minX) minX = sx[i];
            if (sx[i] > maxX) maxX = sx[i];
            if (sy[i] < minY) minY = sy[i];
            if (sy[i] > maxY) maxY = sy[i];
        }

        var extent = MathF.Max(maxX - minX, maxY - minY);
        if (extent <= 1e-6f) return null;

        var scale = size * 0.9f / extent;
        var midX = (minX + maxX) * 0.5f;
        var midY = (minY + maxY) * 0.5f;
        for (var i = 0; i < count; i++)
        {
            sx[i] = size * 0.5f + (sx[i] - midX) * scale;
            sy[i] = size * 0.5f - (sy[i] - midY) * scale;
        }

        // key light: from the camera side, a bit above and to the left
        var (lx, ly, lz) = Normalize(dx + ux * 0.6f - rx * 0.5f, dy + uy * 0.6f - ry * 0.5f, dz + uz * 0.6f - rz * 0.5f);
        var lighting = new Lighting(dx, dy, dz, lx, ly, lz);

        var color = new uint[size * size];
        var depth = new float[size * size];
        Array.Fill(depth, float.MaxValue);

        var totalTriangles = lod.Sections.Sum(s => s.NumFaces);
        var step = Math.Max(1, (int) Math.Ceiling(totalTriangles / (double) profile.MaxTriangles));

        var textures = new Dictionary<int, TextureSample>();
        foreach (var section in lod.Sections)
        {
            if (!textures.TryGetValue(section.MaterialIndex, out var texture))
            {
                texture = section.MaterialIndex >= 0 && section.MaterialIndex < dto.Materials.Length
                    ? LoadTexture(dto.Materials[section.MaterialIndex], profile.TextureSize)
                    : null;
                textures[section.MaterialIndex] = texture;
            }

            for (var t = 0; t < section.NumFaces; t += step)
            {
                var o = section.FirstIndex + t * 3;
                if (o + 2 >= indices.Length) break;

                int a = (int) indices[o], b = (int) indices[o + 1], c = (int) indices[o + 2];
                if ((uint) a >= (uint) count || (uint) b >= (uint) count || (uint) c >= (uint) count) continue;

                // flat normal, used when the mesh has no usable vertex normals
                var (fnx, fny, fnz) = Normalize(Cross(wx[b] - wx[a], wy[b] - wy[a], wz[b] - wz[a], wx[c] - wx[a], wy[c] - wy[a], wz[c] - wz[a]));
                var smooth = (nx[a] != 0 || ny[a] != 0 || nz[a] != 0) && (nx[b] != 0 || ny[b] != 0 || nz[b] != 0) && (nx[c] != 0 || ny[c] != 0 || nz[c] != 0);

                DrawTriangle(color, depth, size,
                    sx[a], sy[a], sz[a], sx[b], sy[b], sz[b], sx[c], sy[c], sz[c],
                    uu[a], vv[a], uu[b], vv[b], uu[c], vv[c],
                    smooth, nx[a], ny[a], nz[a], nx[b], ny[b], nz[b], nx[c], ny[c], nz[c], fnx, fny, fnz,
                    texture, lighting);
            }
        }

        using var big = new SKBitmap(new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul));
        var pixelBytes = MemoryMarshal.Cast<uint, byte>(color).ToArray();   // SkiaSharp 2.88: GetPixelSpan is read-only
        Marshal.Copy(pixelBytes, 0, big.GetPixels(), pixelBytes.Length);

        SKBitmap final = big;
        SKBitmap small = null;
        if (profile.Supersample > 1)
        {
            small = big.Resize(new SKImageInfo(profile.OutSize, profile.OutSize, SKColorType.Bgra8888, SKAlphaType.Premul), SKFilterQuality.High);
            if (small != null) final = small;
        }

        try
        {
            using var png = final.Encode(SKEncodedImageFormat.Png, 100);
            return png?.ToArray();
        }
        finally
        {
            small?.Dispose();
        }
    }

    private static TextureSample LoadTexture(MeshMaterialDto materialDto, int textureSize)
    {
        try
        {
            if (materialDto.Material is null || !materialDto.Material.TryLoad<UMaterialInterface>(out var material))
                return null;

            var parameters = new CMaterialParams2();
            material.GetParams(parameters, EMaterialDepth.TopLayerOnly);

            UTexture texture;
            if (!parameters.TryGetTexture2d(out texture, CMaterialParams2.Diffuse[0]))
                texture = parameters.Textures.Values.OfType<UTexture>().FirstOrDefault();
            if (texture is null) return null;

            var image = texture.Decode(textureSize, UserSettings.Default.CurrentDir.TexturePlatform);
            if (image is null) return null;

            using var decoded = image.ToSkBitmap();
            using var converted = decoded.ColorType == SKColorType.Bgra8888 ? null : decoded.Copy(SKColorType.Bgra8888);
            var bitmap = converted ?? decoded;
            if (bitmap.ColorType != SKColorType.Bgra8888) return null;

            return new TextureSample
            {
                Pixels = MemoryMarshal.Cast<byte, uint>(bitmap.GetPixelSpan()).ToArray(),
                Width = bitmap.Width,
                Height = bitmap.Height
            };
        }
        catch
        {
            return null; // no texture: the part is drawn grey
        }
    }

    private static void DrawTriangle(uint[] color, float[] depth, int size,
        float x0, float y0, float z0, float x1, float y1, float z1, float x2, float y2, float z2,
        float u0, float v0, float u1, float v1, float u2, float v2,
        bool smooth, float n0x, float n0y, float n0z, float n1x, float n1y, float n1z, float n2x, float n2y, float n2z,
        float flatX, float flatY, float flatZ,
        TextureSample texture, Lighting light)
    {
        var area = (x1 - x0) * (y2 - y0) - (x2 - x0) * (y1 - y0);
        if (MathF.Abs(area) < 1e-6f) return;

        var minX = Math.Max(0, (int) MathF.Floor(MathF.Min(x0, MathF.Min(x1, x2))));
        var maxX = Math.Min(size - 1, (int) MathF.Ceiling(MathF.Max(x0, MathF.Max(x1, x2))));
        var minY = Math.Max(0, (int) MathF.Floor(MathF.Min(y0, MathF.Min(y1, y2))));
        var maxY = Math.Min(size - 1, (int) MathF.Ceiling(MathF.Max(y0, MathF.Max(y1, y2))));
        if (minX > maxX || minY > maxY) return;

        var inv = 1f / area;
        const float eps = -1e-4f;

        for (var y = minY; y <= maxY; y++)
        {
            var py = y + 0.5f;
            for (var x = minX; x <= maxX; x++)
            {
                var px = x + 0.5f;
                var w0 = ((x1 - px) * (y2 - py) - (x2 - px) * (y1 - py)) * inv;
                var w1 = ((x2 - px) * (y0 - py) - (x0 - px) * (y2 - py)) * inv;
                var w2 = 1f - w0 - w1;
                if (w0 < eps || w1 < eps || w2 < eps) continue;

                var z = w0 * z0 + w1 * z1 + w2 * z2;
                var index = y * size + x;
                if (z >= depth[index]) continue;
                depth[index] = z;

                // surface normal at this pixel (smooth when the mesh has vertex normals), always facing the camera
                float px_, py_, pz_;
                if (smooth)
                {
                    (px_, py_, pz_) = Normalize(w0 * n0x + w1 * n1x + w2 * n2x, w0 * n0y + w1 * n1y + w2 * n2y, w0 * n0z + w1 * n1z + w2 * n2z);
                }
                else
                {
                    (px_, py_, pz_) = (flatX, flatY, flatZ);
                }

                var facing = px_ * light.Dx + py_ * light.Dy + pz_ * light.Dz;
                if (facing < 0) (px_, py_, pz_, facing) = (-px_, -py_, -pz_, -facing);
                var key = MathF.Max(0f, px_ * light.Lx + py_ * light.Ly + pz_ * light.Lz);
                var shade = 0.38f + 0.5f * key + 0.12f * facing;

                float r = 200, g = 200, b = 200; // grey when the part has no usable texture
                if (texture != null)
                {
                    var u = w0 * u0 + w1 * u1 + w2 * u2;
                    var v = w0 * v0 + w1 * v1 + w2 * v2;
                    (r, g, b) = Sample(texture, u, v);
                }

                var rr = Math.Min(255, (int) (r * shade));
                var gg = Math.Min(255, (int) (g * shade));
                var bb = Math.Min(255, (int) (b * shade));
                color[index] = 0xFF000000u | ((uint) rr << 16) | ((uint) gg << 8) | (uint) bb;
            }
        }
    }

    /// <summary>Bilinear texture lookup with wrapping.</summary>
    private static (float R, float G, float B) Sample(TextureSample texture, float u, float v)
    {
        var w = texture.Width;
        var h = texture.Height;
        var fx = (u - MathF.Floor(u)) * w - 0.5f;
        var fy = (v - MathF.Floor(v)) * h - 0.5f;
        var x0 = (int) MathF.Floor(fx);
        var y0 = (int) MathF.Floor(fy);
        var tx = fx - x0;
        var ty = fy - y0;
        var xa = ((x0 % w) + w) % w;
        var xb = (xa + 1) % w;
        var ya = ((y0 % h) + h) % h;
        var yb = (ya + 1) % h;

        var p00 = texture.Pixels[ya * w + xa];
        var p10 = texture.Pixels[ya * w + xb];
        var p01 = texture.Pixels[yb * w + xa];
        var p11 = texture.Pixels[yb * w + xb];

        float Mix(int shift)
        {
            float c00 = (p00 >> shift) & 0xFF, c10 = (p10 >> shift) & 0xFF, c01 = (p01 >> shift) & 0xFF, c11 = (p11 >> shift) & 0xFF;
            var top = c00 + (c10 - c00) * tx;
            var bottom = c01 + (c11 - c01) * tx;
            return top + (bottom - top) * ty;
        }

        return (Mix(16), Mix(8), Mix(0));
    }

    private static (float X, float Y, float Z) Cross(float ax, float ay, float az, float bx, float by, float bz)
        => (ay * bz - az * by, az * bx - ax * bz, ax * by - ay * bx);

    private static (float X, float Y, float Z) Normalize((float X, float Y, float Z) v)
        => Normalize(v.X, v.Y, v.Z);

    private static (float X, float Y, float Z) Normalize(float x, float y, float z)
    {
        var length = MathF.Sqrt(x * x + y * y + z * z);
        return length < 1e-12f ? (0, 0, 0) : (x / length, y / length, z / length);
    }
}
