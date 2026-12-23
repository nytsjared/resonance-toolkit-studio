using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace CUE4Parse_Conversion.Textures;

/// <summary>Writes 8-bit PNG files of unpremultiplied RGBA, BGRA or grey pixels, about three times as fast as Skia's encoder at its
/// low levels and a little smaller. Each row takes the better of the "left" and "above" filters. The pixels are the ones given.</summary>
public static class PngWriter
{
    private static readonly uint[] Crc = Enumerable.Range(0, 256).Select(i =>
    {
        var c = (uint)i;
        for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    // compiled at full speed from the first call: a short export has too few pictures for the runtime to notice hot loops
    /// <summary>PNG bytes at a compression level of 0 to 9. The levels up to 3 are written here; the higher ones, and pixel
    /// layouts this writer does not know, by Skia.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static byte[] Encode(SKPixmap pixels, int level)
    {
        var grey = pixels.ColorType == SKColorType.Gray8;
        var bgra = pixels.ColorType == SKColorType.Bgra8888;
        if (level > 3 || !(grey || (pixels.AlphaType == SKAlphaType.Unpremul && (bgra || pixels.ColorType == SKColorType.Rgba8888))))
        {
            using var data = pixels.Encode(TextureEncoder.GetPngOptions(level));
            return data.ToArray();
        }

        int width = pixels.Width, height = pixels.Height, bpp = grey ? 1 : 4, stride = width * bpp;
        var source = pixels.GetPixelSpan();
        using var file = new MemoryStream(Math.Max(1024, stride / 2 * height));
        file.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        Span<byte> header = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], height);
        header[8] = 8;
        header[9] = (byte)(grey ? 0 : 6);
        header[10] = header[11] = header[12] = 0;
        WriteChunk(file, "IHDR"u8, header);

        using var packed = new MemoryStream(Math.Max(1024, stride / 2 * height));
        // level 2 of the runtime's deflate is both faster and smaller than Skia's level 3
        using (var deflate = new ZLibStream(packed, new ZLibCompressionOptions { CompressionLevel = Math.Min(level, 2) }, true))
        {
            var left = new byte[stride + 1];
            var above = new byte[stride + 1];
            var current = new byte[stride];
            var previous = new byte[stride];
            left[0] = 1;
            above[0] = 2;
            for (var y = 0; y < height; y++)
            {
                var row = source.Slice(y * pixels.RowBytes, stride);
                if (bgra) SwapRedBlue(row, current);
                else row.CopyTo(current);
                current.AsSpan(0, bpp).CopyTo(left.AsSpan(1));
                var a = Filter(current.AsSpan(bpp), current.AsSpan(0, stride - bpp), left.AsSpan(1 + bpp));
                var b = Filter(current, previous, above.AsSpan(1));
                deflate.Write(a <= b ? left : above);
                (current, previous) = (previous, current);
            }
        }

        WriteChunk(file, "IDAT"u8, packed.GetBuffer().AsSpan(0, (int)packed.Length));
        WriteChunk(file, "IEND"u8, default);
        return file.ToArray();
    }

    /// <summary>row - reference per byte into result; returns the sum of the differences' sizes (small = packs well).</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static long Filter(ReadOnlySpan<byte> row, ReadOnlySpan<byte> reference, Span<byte> result)
    {
        long sum = 0;
        int i = 0, step = Vector<byte>.Count;
        for (; i + step <= row.Length; i += step)
        {
            var d = new Vector<byte>(row[i..]) - new Vector<byte>(reference[i..]);
            d.CopyTo(result[i..]);
            Vector.Widen(Vector.Min(d, Vector<byte>.Zero - d), out Vector<ushort> low, out Vector<ushort> high);
            sum += Vector.Sum(low + high);
        }
        for (; i < row.Length; i++)
        {
            var d = (byte)(row[i] - reference[i]);
            result[i] = d;
            sum += Math.Min(d, 256 - d);
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void SwapRedBlue(ReadOnlySpan<byte> bgra, Span<byte> rgba)
    {
        var from = MemoryMarshal.Cast<byte, uint>(bgra);
        var to = MemoryMarshal.Cast<byte, uint>(rgba);
        for (var i = 0; i < from.Length; i++)
        {
            var p = from[i];
            to[i] = (p & 0xFF00FF00u) | ((p & 0xFFu) << 16) | ((p >> 16) & 0xFFu);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void WriteChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
        stream.Write(number);
        stream.Write(type);
        stream.Write(data);
        var c = 0xFFFFFFFFu;
        foreach (var x in type) c = Crc[(c ^ x) & 255] ^ (c >> 8);
        foreach (var x in data) c = Crc[(c ^ x) & 255] ^ (c >> 8);
        BinaryPrimitives.WriteUInt32BigEndian(number, ~c);
        stream.Write(number);
    }
}
