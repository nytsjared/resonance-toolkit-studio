using CUE4Parse_Conversion.Animations;
using CUE4Parse_Conversion.Formats.Animations;
using CUE4Parse_Conversion.Options;
using CUE4Parse.UE4.Assets.Exports.Animation;

namespace CUE4Parse_Conversion.Exporters;

public sealed class AnimationExporter(UAnimationAsset animation) : ExporterBase(animation)
{
    /// <summary>When set, the animation is written into this directory (relative to the export root) instead of its own package folder.</summary>
    public string? OutputDirectoryOverride { get; init; }
    /// <summary>File name (without extension) to use together with <see cref="OutputDirectoryOverride"/>.</summary>
    public string? OutputNameOverride { get; init; }

    public override string QueueKey => OutputDirectoryOverride is null ? ObjectPath : $"local:{OutputDirectoryOverride}/{OutputNameOverride ?? ObjectName}";

    protected override (string, string) ResolveOutputPath(ExportFile file)
    {
        if (OutputDirectoryOverride is null) return base.ResolveOutputPath(file);

        var name = OutputNameOverride ?? ObjectName;
        var savePath = string.IsNullOrEmpty(OutputDirectoryOverride) ? name : OutputDirectoryOverride + '/' + name;
        return ($"{name}{file.NameSuffix}.{file.Extension}", Session.ResolveOutputPath(savePath, file.Extension, file.NameSuffix));
    }

    protected override IReadOnlyList<ExportFile> BuildExportFiles(CancellationToken ct = default)
    {
        Log.Debug("Converting animation to {Format}", Session.Options.MeshFormat);

        var format = GetAnimFormat(Session.Options.MeshFormat);
        return format switch
        {
            // TODO: should we extend IAnimExportFormat to handle these for all writers?
            UEFormatAnimFormat when animation is UAnimStreamable streamable => new UEFormatAnimFormat().BuildAnimStreamable(ObjectName, ObjectPath, Session.Options, streamable),
            _ => format.Build(ObjectName, ObjectPath, Session.Options, animation.ConvertAnims())
        };
    }

    private IAnimExportFormat GetAnimFormat(EMeshFormat format) => format switch
    {
        EMeshFormat.ActorX => new ActorXAnimFormat(),
        EMeshFormat.UEFormat => new UEFormatAnimFormat(),
        EMeshFormat.USD => new UsdAnimFormat(),
        _ => throw new NotSupportedException($"Animation export does not support format {format}. Available formats: {string.Join(", ", "ActorX", "UEFormat", "USD")}"),
    };
}
