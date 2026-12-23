// WuWa: changed in 2026 for this version. See CHANGES.md.
using System.Collections.Generic;
using System;
using CUE4Parse.UE4.Assets.Readers;
using CUE4Parse.UE4.Objects.Engine;
using CUE4Parse.UE4.Objects.UObject;
using Newtonsoft.Json;

namespace CUE4Parse.UE4.Assets.Exports.FastGeoStreaming;

public class USPFastGeoContainer : UFastGeoContainer;
public class UFastGeoContainer : UAssetUserData
{
    public FFastGeoComponentCluster[] ComponentClusters;
    public FFastGeoHLOD[] HLODs;
    public FPackageIndex[] Assets;
    /// <summary>Why the container could not be read to its end (null when it was); what was read before is kept.</summary>
    public string? FastGeoError;

    public override void Deserialize(FAssetArchive Ar, long validPos)
    {
        base.Deserialize(Ar, validPos);
#if DEBUG
        Log.Debug(nameof(UFastGeoContainer));
#endif
        Assets = GetOrDefault<FPackageIndex[]>(nameof(Assets), []);
        using var fgAr = new FFastGeoArchive(Ar, Assets);
        // per element, so that a failure keeps what was read and says so (FastGeoError) instead of an empty container
        var clusters = new List<FFastGeoComponentCluster>();
        var hlods = new List<FFastGeoHLOD>();
        try
        {
            int n = fgAr.Read<int>();
            for (int i = 0; i < n; i++) clusters.Add(new FFastGeoComponentCluster(fgAr));
            if (Ar.Game is not GAME_SilverPalace)
            {
                n = fgAr.Read<int>();
                for (int i = 0; i < n; i++) hlods.Add(new FFastGeoHLOD(fgAr));
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            FastGeoError = $"{e.GetType().Name}: {e.Message} (at byte {fgAr.Position} of {validPos}; {clusters.Count} clusters and {hlods.Count} HLODs read before)";
            Log.Warning("FastGeoContainer {0}: {1}", Name, FastGeoError);
        }
        ComponentClusters = clusters.ToArray();
        HLODs = hlods.ToArray();
        Ar.Position = validPos;
    }

    protected internal override void WriteJson(JsonWriter writer, JsonSerializer serializer)
    {
        base.WriteJson(writer, serializer);
        writer.WritePropertyName(nameof(ComponentClusters));
        serializer.Serialize(writer, ComponentClusters);
        writer.WritePropertyName(nameof(HLODs));
        serializer.Serialize(writer, HLODs);
        if (FastGeoError != null)
        {
            writer.WritePropertyName(nameof(FastGeoError));
            writer.WriteValue(FastGeoError);
        }
    }
}
