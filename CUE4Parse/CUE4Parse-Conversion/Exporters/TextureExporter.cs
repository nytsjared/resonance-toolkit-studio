using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse_Conversion.Textures;
using CUE4Parse_Conversion.Options;

namespace CUE4Parse_Conversion.Exporters;

public sealed class TextureExporter(UTexture texture) : ExporterBase(texture)
{
    /// <summary>When set, the texture is written into this directory (relative to the export root) instead of its own package folder.</summary>
    internal string? LocalDirectory { get; set; }
    /// <summary>File name (without extension) to use together with <see cref="LocalDirectory"/>.</summary>
    internal string? LocalName { get; set; }

    public override string QueueKey => LocalDirectory is null ? ObjectPath : $"local:{LocalDirectory}/{LocalName ?? ObjectName}";

    protected override (string, string) ResolveOutputPath(ExportFile file)
    {
        if (LocalDirectory is null) return base.ResolveOutputPath(file);

        var name = LocalName ?? ObjectName;
        var savePath = string.IsNullOrEmpty(LocalDirectory) ? name : LocalDirectory + '/' + name;
        return ($"{name}{file.NameSuffix}.{file.Extension}", Session.ResolveOutputPath(savePath, file.Extension, file.NameSuffix));
    }

    private string? _texturePath;

    internal void CacheTexturePath()
    {
        if (_texturePath != null)
        {
            Session.Cache.CacheTexturePath(texture, _texturePath);
        }
    }

    protected override IReadOnlyList<ExportFile> BuildExportFiles(CancellationToken ct = default)
    {
        Log.Debug("Decoding texture for platform {Platform} as {Format}", Session.Options.TexturePlatform, Session.Options.TextureFormat);

        var files = new List<ExportFile>();
        _texturePath = null;
        var firstMip = texture.GetFirstMipIndex();
        if (texture.PlatformData is { FirstMipToSerialize: >= 0, VTData: { } firstVt } && firstVt.IsInitialized())
        {
            firstMip = Math.Max(firstMip, TextureDecoder.GetMinLevel(firstVt));
        }

        var all = Session.Options.ExportAllTextureMips;

        // WuWa: a cube also gets one equirectangular float .exr per mip (<name>.exr, <name>.mip<N>.exr) + <name>.exr.json
        if (texture is UTextureCube)
        {
            if (FloatExr.EncodeCube(texture, LocalName ?? ObjectName, out var cwhy) is { } cube)
            {
                foreach (var (suffix, bytes) in cube.files) files.Add(new ExportFile("exr", bytes, suffix.Length > 0 ? suffix : null));
                files.Add(new ExportFile("exr.json", System.Text.Encoding.UTF8.GetBytes(cube.json)));
            }
            else Log.Warning("TextureCube {Format}: no .exr ({Reason})", texture.Format, cwhy);
        }
        // DDS format: a block-compressed 2D texture is written once as .dds with the game's blocks and all its mips;
        // anything else falls through to the normal path, which encodes PNG for this format
        if (Session.Options.TextureFormat == ETextureFormat.Dds && texture is UTexture2D)
        {
            byte[]? dds = null;
            string? why;
            try { dds = DdsWriter.Write(texture, out why); }
            catch (Exception e) { why = e.Message; }
            if (dds != null)
            {
                var file = new ExportFile("dds", dds);
                files.Add(file);
                if (Session.AttachMaterials) (_, _texturePath) = ResolveOutputPath(file);
                // WuWa: a float (BC6H) texture keeps its .exr of the stored values, as with the other formats
                if (FloatExr.IsFloat(texture.Format))
                {
                    if (FloatExr.Encode(texture, out var fwhy) is { } exr)
                    {
                        files.Add(new ExportFile("exr", exr.exr));
                        files.Add(new ExportFile("exr.json", System.Text.Encoding.UTF8.GetBytes(exr.json)));
                    }
                    else Log.Warning("Float texture {Format}: no .exr ({Reason})", texture.Format, fwhy);
                }
                try { files.Add(new ExportFile("json", WuwaTextureJson.Build(texture, PackagePath))); }
                catch (Exception e) { Log.Warning("Texture JSON not written ({Message})", e.Message); }
                return files;
            }
            Log.Debug("Texture {Name} written as PNG instead of DDS: {Reason}", ObjectName, why);
        }

        if (all)
        {
            if (texture.PlatformData is { FirstMipToSerialize: >= 0, VTData: { } vt } && vt.IsInitialized())
            {
                for (var i = TextureDecoder.GetMinLevel(vt); i < vt.NumMips; i++)
                {
                    AddMip(i);
                }
            }
            else for (var i = 0; i < texture.PlatformData.Mips.Length; i++)
            {
                if (texture.PlatformData.Mips[i].EnsureValidBulkData(texture.MipDataProvider, i))
                {
                    AddMip(i);
                }
                else
                {
                    Log.Warning("Texture mip {Index} has no valid bulk data, skipping", i);
                }
            }
        }
        else
        {
            AddMip(firstMip);
        }

        // WuWa: the texture's property JSON (+ WuwaAssetPath) beside the image, same folder and stem, from the same asset
        // Own-package exports land on the package's .json path; ExporterBase keeps a JSON the
        // Properties export already wrote there.
        if (files.Count > 0)
        {
            try { files.Add(new ExportFile("json", WuwaTextureJson.Build(texture, PackagePath))); }
            catch (Exception e) { Log.Warning("Texture JSON not written ({Message})", e.Message); }
        }

        return files;

        void AddMip(int index)
        {
            ct.ThrowIfCancellationRequested();

            var platform = Session.Options.TexturePlatform;
            CTexture?[]? decoded;
            try
            {
                decoded = texture switch
                {
                    UTexture2DArray array => array.DecodeTextureArray(index, platform),
                    UTextureCube => texture.DecodeMip(index, platform)?.ToPanorama() is { } panorama ? [panorama] : null,
                    _ => texture.DecodeMip(index, platform) is { } single ? [single] : null
                };
            }
            catch (Exception e) when (texture is UTextureCube && files.Count > 0)
            {   // WuWa: the cube's .exr files are already made; its 8-bit panorama is optional
                Log.Warning("TextureCube panorama failed ({Message}); the .exr files are written", e.Message);
                return;
            }

            if (decoded is not { Length: > 0 })
            {
                if (!all && files.Count == 0)   // WuWa: a cube whose .exr files were made does not fail on its panorama
                {
                    throw new Exception($"Failed to decode texture mip {index}");
                }

                Log.Warning("Failed to decode texture mip {Index}, skipping", index);
                return;
            }

            var mipSuffix = all ? $"_MIP{index}" : null;
            var layered = texture is UTexture2DArray;
            // WuWa: an array's layers are encoded several at once (a landscape array holds dozens), then added in their order
            var encoded = new (byte[]? data, string extension)[decoded.Length];
            Parallel.For(0, decoded.Length, new ParallelOptions { MaxDegreeOfParallelism = Session.MaxDegreeOfParallelism, CancellationToken = ct }, i =>
            {
                if (decoded[i] is not { } slice) return;
                encoded[i] = (slice.Encode(Session.Options, out var written), written);
                decoded[i] = null;
            });
            for (var i = 0; i < decoded.Length; i++)
            {
                if (encoded[i] is not ({ } data, var extension))
                    continue;

                var file = new ExportFile(extension, data, layered ? $"{mipSuffix}_LAYER{i}" : mipSuffix);
                files.Add(file);

                if (Session.AttachMaterials && index == firstMip && i == 0 && texture is not UTextureCube)
                {
                    (_, _texturePath) = ResolveOutputPath(file);
                }
            }

            // WuWa: a float texture also gets <texture>.exr + .exr.json, the stored values (the .hdr cannot hold negative values)
            if (texture is UTexture2D && FloatExr.IsFloat(texture.Format) && index == texture.GetFirstMipIndex())
            {
                if (FloatExr.Encode(texture, out var why) is { } exr)
                {
                    files.Add(new ExportFile("exr", exr.exr, mipSuffix));
                    files.Add(new ExportFile("exr.json", System.Text.Encoding.UTF8.GetBytes(exr.json), mipSuffix));
                }
                else Log.Warning("Float texture {Format}: no .exr ({Reason})", texture.Format, why);
            }
        }
    }
}
