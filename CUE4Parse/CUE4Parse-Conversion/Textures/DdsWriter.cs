using CUE4Parse.UE4.Assets.Exports.Texture;

namespace CUE4Parse_Conversion.Textures;

/// <summary>
/// Writes a block-compressed 2D texture as a .dds holding the game's own blocks (no re-encoding), full mip chain.
/// DXT1 / DXT3 / DXT5 get the classic header; BC4 / BC5 / BC6H / BC7 get the DX10 header, which also records sRGB.
/// Returns null with a reason when the texture cannot be written this way; the caller then falls back to the normal format.
/// </summary>
public static class DdsWriter
{
    public static byte[]? Write(UTexture texture, out string? reason)
    {
        reason = null;
        if (texture is not UTexture2D)
        {
            reason = $"{texture.GetType().Name}: only plain 2D textures";
            return null;
        }

        // (block bytes, classic FourCC or null, DXGI format, DXGI sRGB format)
        (int block, string? fourCc, uint dxgi, uint dxgiSrgb)? kind = texture.Format switch
        {
            EPixelFormat.PF_DXT1 => (8, "DXT1", 71u, 72u),
            EPixelFormat.PF_DXT3 => (16, "DXT3", 74u, 75u),
            EPixelFormat.PF_DXT5 => (16, "DXT5", 77u, 78u),
            EPixelFormat.PF_BC4 => (8, null, 80u, 80u),
            EPixelFormat.PF_BC5 => (16, null, 83u, 83u),
            EPixelFormat.PF_BC6H => (16, null, 95u, 95u),
            EPixelFormat.PF_BC7 => (16, null, 98u, 99u),
            _ => null
        };
        if (kind is not { } k)
        {
            reason = $"{texture.Format}: not block-compressed";
            return null;
        }
        if (texture.PlatformData is not { } pd || pd.VTData is { } vt && vt.IsInitialized())
        {
            reason = "virtual texture";
            return null;
        }

        var mips = pd.Mips;
        // full size: the first stored mip whose data loads (a streamed top mip that cannot be read is left out)
        int first = Math.Max(0, texture.GetFirstMipIndex()), start = -1;
        for (var i = first; i < mips.Length; i++)
        {
            if (mips[i].EnsureValidBulkData(texture.MipDataProvider, i) && mips[i].BulkData?.Data != null)
            {
                start = i;
                break;
            }
        }
        if (start < 0)
        {
            reason = "no mip has data";
            return null;
        }

        int w = mips[start].SizeX, h = mips[start].SizeY;
        if ((w & (w - 1)) != 0 || (h & (h - 1)) != 0)
        {
            reason = $"{w} x {h}: not a power of two";
            return null;
        }

        using var body = new MemoryStream();
        int count = 0, topBytes = 0;
        for (var i = start; i < mips.Length; i++)
        {
            if (!mips[i].EnsureValidBulkData(texture.MipDataProvider, i) || mips[i].BulkData?.Data is not { } d) break;
            int mw = Math.Max(1, w >> (i - start)), mh = Math.Max(1, h >> (i - start));
            if (mips[i].SizeX != mw || mips[i].SizeY != mh) break;
            var need = Math.Max(1, (mw + 3) / 4) * Math.Max(1, (mh + 3) / 4) * k.block;
            if (d.Length < need) break;
            body.Write(d, 0, need);
            if (count == 0) topBytes = need;
            count++;
        }
        if (count == 0)
        {
            reason = $"mip {start} has no data";
            return null;
        }

        var dx10 = k.fourCc is null;
        var head = new byte[dx10 ? 148 : 128];
        void U32(int at, uint v) => BitConverter.GetBytes(v).CopyTo(head, at);
        U32(0, 0x20534444);                                                       // "DDS "
        U32(4, 124);                                                              // header size
        U32(8, 0x1 | 0x2 | 0x4 | 0x1000 | 0x80000 | (count > 1 ? 0x20000u : 0)); // caps, height, width, pixel format, linear size, mip count
        U32(12, (uint)h);
        U32(16, (uint)w);
        U32(20, (uint)topBytes);
        U32(28, (uint)count);
        U32(76, 32);                                                              // pixel format size
        U32(80, 0x4);                                                             // FOURCC
        var cc = k.fourCc ?? "DX10";
        for (var i = 0; i < 4; i++) head[84 + i] = (byte)cc[i];
        U32(108, 0x1000 | (count > 1 ? 0x400008u : 0));                          // texture (+ complex, mipmap)
        if (dx10)
        {
            U32(128, texture.SRGB ? k.dxgiSrgb : k.dxgi);                         // DXGI format
            U32(132, 3);                                                          // 2D texture
            U32(136, 0);
            U32(140, 1);                                                          // array size
            U32(144, 0);
        }

        var all = new byte[head.Length + body.Length];
        head.CopyTo(all, 0);
        body.GetBuffer().AsSpan(0, (int)body.Length).CopyTo(all.AsSpan(head.Length));
        return all;
    }
}
