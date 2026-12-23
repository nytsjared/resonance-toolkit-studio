using CUE4Parse_Conversion.Formats.Materials;
using CUE4Parse_Conversion.Options;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse.UE4.Assets.Exports.Texture;

namespace CUE4Parse_Conversion.Exporters;

public sealed class MaterialExporter(UMaterialInterface material) : ExporterBase(material)
{
    /// <summary>Set by mesh exporters that queue the material's textures themselves (next to the model).</summary>
    internal bool SkipTextureQueue { get; init; }

    /// <summary>Set on the exporters made for parent materials: they only write their own json, to their original folder.
    /// The whole parent chain was already queued by the material instance that started it.</summary>
    internal bool IsParent { get; init; }
    private CMaterialParams2? _parameters;
    private ExportSessionCache? _parameterCache;
    internal override IEnumerable<UObject> GetDependencies(CancellationToken ct)
    {
        foreach (var texture in LoadTextures(ReadParameters(), ct))
            yield return texture;

        if (Session.ResolveMaterial(material).OpacityTexture is { } opacity)
            yield return opacity;
    }

    private static IEnumerable<UTexture> LoadTextures(CMaterialParams2 parameters, CancellationToken ct)
    {
        foreach (var ptr in parameters.Textures.Values.Distinct())
        {
            ct.ThrowIfCancellationRequested();
            if (ptr.TryLoad<UTexture>(out var texture)) yield return texture;
        }
    }

    private CMaterialParams2 ReadParameters()
    {
        if (!ReferenceEquals(_parameterCache, Session.Cache))
        {
            _parameters = null;
            _parameterCache = Session.Cache;
        }

        return _parameters ??= Session.Cache.ReadParameters(material, Session.Options.MaterialDepth);
    }

    protected override IReadOnlyList<ExportFile> BuildExportFiles(CancellationToken ct = default)
    {
        Log.Debug("Extracting material parameters (depth: {Depth})", Session.Options.MaterialDepth);

        var parameters = ReadParameters();

        var files = new List<ExportFile> { new JsonMaterialFormat().Build(ObjectName, parameters) };
        if (Session.Options.MeshFormat is EMeshFormat.USD && !IsParent)
        {
            files.Add(new UsdMaterialFormat(Session).Build(ObjectName, Session.ResolveMaterial(material), SaveDirectory));
        }

        if (Session.Options.ExportParentMaterials && !IsParent)
        {
            QueueParentMaterials(ct);
        }

        if (SkipTextureQueue || IsParent) return files;

        if (!Session.AttachMaterials)
        {
            foreach (var texture in LoadTextures(parameters, ct))
            {
                Session.Add(texture);
            }
        }

        return files;
    }

    /// <summary>Walks up instance -> parent instance -> ... -> master material and queues each one. They are written to the folder they
    /// live in (their package path), whatever folder the material instance is in. The session skips ones that are already queued,
    /// so a master material shared by many instances is exported once.</summary>
    private void QueueParentMaterials(CancellationToken ct)
    {
        var seen = new HashSet<UObject>(ReferenceEqualityComparer.Instance) { material };
        UMaterialInterface current = material;

        while (current is UMaterialInstance { Parent: { } parentIndex } &&
               parentIndex.TryLoad<UMaterialInterface>(out var parent) &&
               seen.Add(parent)) // also stops a parent chain that points back at itself
        {
            ct.ThrowIfCancellationRequested();
            Session.Add(new MaterialExporter(parent) { IsParent = true });
            current = parent;
        }
    }
}
