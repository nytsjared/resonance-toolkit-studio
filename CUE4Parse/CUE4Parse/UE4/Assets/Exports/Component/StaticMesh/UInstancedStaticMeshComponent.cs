using System;
using CUE4Parse.UE4.Assets.Readers;
using CUE4Parse.UE4.Exceptions;
using CUE4Parse.UE4.Objects.Core.Math;
using CUE4Parse.UE4.Versions;
using Newtonsoft.Json;

namespace CUE4Parse.UE4.Assets.Exports.Component.StaticMesh;

public class UInstancedStaticMeshComponent : UStaticMeshComponent
{
    public FInstancedStaticMeshInstanceData[]? PerInstanceSMData;
    public float[]? PerInstanceSMCustomData;
    public int InstanceStartCullDistance { get; private set; }
    public int InstanceEndCullDistance { get; private set; }

    public FVector4[][]? MotoGP24Data; // PackedData
    public string? InstanceError; // WuWa: why the instance list could not be read
    public float[]? PerInstanceValue; // WuWa packed list: the float stored after the records, one per instance, in instance order
                                      // (the render buffer's origin w holds the same value; meaning not known)

    public override void Deserialize(FAssetArchive Ar, long validPos)
    {
        base.Deserialize(Ar, validPos);

        InstanceStartCullDistance = GetOrDefault(nameof(InstanceStartCullDistance), InstanceStartCullDistance);
        InstanceEndCullDistance = GetOrDefault(nameof(InstanceEndCullDistance), InstanceEndCullDistance);

        var bCooked = false;
        if (FFortniteMainBranchObjectVersion.Get(Ar) >= FFortniteMainBranchObjectVersion.Type.SerializeInstancedStaticMeshRenderData ||
            FEditorObjectVersion.Get(Ar) >= FEditorObjectVersion.Type.SerializeInstancedStaticMeshRenderData)
        {
            bCooked = Ar.ReadBoolean();
        }

        if (Ar.Game is GAME_WutheringWaves && Ar.ReadFlag())
        {
            // Kuro's packed instance list (foliage); flag 0 is the standard layout below
            try
            {
                ReadWuWaPackedInstances(Ar);
            }
            catch (Exception e)
            {
                InstanceError = $"{e.GetType().Name}: {e.Message} (at byte {Ar.Position} of {validPos})";
                PerInstanceSMData = null;
                PerInstanceSMCustomData = null;
                PerInstanceValue = null;
                Log.Warning("InstancedStaticMeshComponent {0}: {1}", Name, InstanceError);
                Ar.Position = validPos;
            }
            return;
        }

        var bHasSkipSerializationPropertiesData = Ar.Ver >= EUnrealEngineObjectUE3Version.BULKSERIALIZE_INSTANCE_DATA && FFortniteMainBranchObjectVersion.Get(Ar) < FFortniteMainBranchObjectVersion.Type.ISMComponentEditableWhenInheritedSkipSerialization || Ar.ReadBoolean();
        if (Ar.Game is GAME_HonorofKingsWorld)
        {
            CustomGameData = Ar.ReadBoolean();
            bHasSkipSerializationPropertiesData = Ar.ReadBoolean();
        }

        if (bHasSkipSerializationPropertiesData)
        {
            switch (Ar.Game)
            {
                case GAME_Stalker2:
                    Ar.Position += 4;
                    PerInstanceSMData = Ar.ReadBulkArray(128, Ar.Read<int>(), () => new FInstancedStaticMeshInstanceData(Ar));
                    break;
                case GAME_ThroneAndLiberty:
                    var elementSize = Ar.Read<int>();
                    var elementCount = Ar.Read<int>();
                    Ar.Position -= 2 * sizeof(int);
                    switch (elementSize)
                    {
                        case 16:
                            Ar.SkipBulkArrayData();// looks like half floats, but values doesn't make sense
                            if (elementCount > 0)
                                Ar.Position += 24;
                            break;
                        case 40:
                            PerInstanceSMData = Ar.ReadArray(() => new FInstancedStaticMeshInstanceData(Ar));
                            break;
                        case 64:
                            Ar.SkipBulkArrayData();
                            break;
                        default:
                            throw new ParserException(Ar, $"Unknown element size {elementSize}");
                    }
                    break;
                case GAME_PlayerUnknownsBattlegrounds:
                    elementSize = Ar.Read<int>();
                    Ar.Position -= sizeof(int);
                    if (elementSize is 100)
                    {
                        PerInstanceSMData = Ar.ReadBulkArray(() =>
                        {
                            var data = new FInstancedStaticMeshInstanceData(Ar);
                            Ar.Position += 20;
                            return data;
                        });
                    }
                    else
                        PerInstanceSMData = Ar.ReadBulkArray(() => new FInstancedStaticMeshInstanceData(Ar));
                    break;
                case GAME_DeadIsland2:
                    PerInstanceSMData = Ar.ReadArray(() => new FInstancedStaticMeshInstanceData(Ar));
                    break;
                default:
                    PerInstanceSMData = Ar.ReadBulkArray(() => new FInstancedStaticMeshInstanceData(Ar));
                    break;
            };

            if (FRenderingObjectVersion.Get(Ar) >= FRenderingObjectVersion.Type.PerInstanceCustomData || Ar.Game == GAME_DeltaForce)
            {
                PerInstanceSMCustomData = Ar.ReadBulkArray(Ar.Read<float>);
            }
        }

        // MOTO GP 24
        if (Ar.Game == GAME_MotoGP24)
        {
            var elemSize = Ar.Read<int>();
            var elemCount = Ar.Read<int>();

            var data = new List<FVector4[]> ();
            for (int i = 0; i < elemCount; i++) {
                var vecs = Ar.ReadArray<FVector4>(elemSize / 16); // 160 (10vecs) or 240 (15vecs)
                data.Add(vecs);
            }
            MotoGP24Data = data.ToArray();
        }
        if (Ar.Game == GAME_SuicideSquad) Ar.SkipBulkArrayData();
        if (Ar.Game is GAME_LordOfMysteries)
        {
            Ar.SkipBulkArrayData();
            Ar.Position += Ar.Read<long>() + 4;

            if (Ar.ReadBoolean())
            {
                Ar.SkipBulkArrayData();
                Ar.Position += 4;
                Ar.Position += Ar.Read<int>() * 4;
                Ar.Position += 4;
            }
            return;
        }

        if (bCooked && (FFortniteMainBranchObjectVersion.Get(Ar) >= FFortniteMainBranchObjectVersion.Type.SerializeInstancedStaticMeshRenderData ||
                        FEditorObjectVersion.Get(Ar) >= FEditorObjectVersion.Type.SerializeInstancedStaticMeshRenderData))
        {
            if (Ar.Game >= GAME_UE5_4)
            {
                var bHasCookedData = Ar.ReadBoolean();
                if (!bHasCookedData) return;

                Ar.SkipBulkArrayData();
                Ar.SkipBulkArrayData();
                return;
            }

            if (Ar.Game is GAME_AssaultFireFuture) Ar.SkipBulkArrayData();
            if (Ar.Game is GAME_NeedForSpeedMobile) Ar.SkipMultipleBulkArrayData(2);

            var renderDataSizeBytes = Ar.Read<ulong>();
            Ar.Position += (long) renderDataSizeBytes;
            if (Ar.Game is GAME_Lego2KDrive) Ar.SkipBulkArrayData();
        }

        if (Ar.Game is GAME_Valorant) Ar.Position += 4;
        if (Ar.Game is GAME_WutheringWaves && this is not UHierarchicalInstancedStaticMeshComponent)
            CheckWuWaEnd(Ar, validPos);
    }

    /// <summary>WuWa: the instance data must end exactly where the export ends; otherwise the instances are reported as wrong.</summary>
    internal void CheckWuWaEnd(FAssetArchive Ar, long validPos)
    {
        if (InstanceError != null || Ar.Position == validPos) return;
        InstanceError = $"instance data ends at byte {Ar.Position}, the export at {validPos}";
        Log.Warning("InstancedStaticMeshComponent {0}: {1}", Name, InstanceError);
        PerInstanceSMData = null;
        PerInstanceSMCustomData = null;
        Ar.Position = validPos;
    }

    // Kuro's packed instance record: half-float offset from the list origin (3), half-float rotation (Euler roll, pitch, yaw
    // in radians; 3), a uniform-scale byte, then one half-float scale (uniform) or three
    const int WuWaRecordMinSize = 6 * 2 + 1 + 2;
    const int WuWaRenderTransformHalf = 24;  // render buffer transform: 3 rows of 4 half floats
    const int WuWaRenderTransformFloat = 48; // the same as full floats

    /// <summary>WuWa flag-1 layout, after the flag byte:
    /// FVector3f origin; int N; N packed records; int N; N floats (one value per instance, instance order; meaning not known);
    /// bulk float custom data (instance order); int64 size and the cooked render buffer (UE's FStaticMeshInstanceData:
    /// int half-float flag, int count, int custom floats per instance, then bulk arrays of origins (float4: xyz and the
    /// same per-instance value), lightmap biases (4 x int16), transforms (3 x 4 half or full floats) and custom data, in render order).
    /// A hierarchical component's cluster tree follows; UHierarchicalInstancedStaticMeshComponent reads it.
    /// Render slot r holds instance SortedInstances[r]; when that map is complete, an instance's location is the exact float
    /// origin of its render slot instead of the half-float offset (which is off by up to 8 cm far from the origin).</summary>
    void ReadWuWaPackedInstances(FAssetArchive Ar)
    {
        var origin = new FVector(Ar.Read<float>(), Ar.Read<float>(), Ar.Read<float>());
        var count = Ar.Read<int>();
        if (count < 0 || (long) count * WuWaRecordMinSize > Ar.Length - Ar.Position)
            throw new ParserException(Ar, $"bad instance count {count}");
        var instances = new FInstancedStaticMeshInstanceData[count];
        for (var i = 0; i < count; i++)
        {
            var offset = new FVector((float) Ar.Read<Half>(), (float) Ar.Read<Half>(), (float) Ar.Read<Half>());
            double roll = (double) Ar.Read<Half>(), pitch = (double) Ar.Read<Half>(), yaw = (double) Ar.Read<Half>();
            FVector scale;
            if (Ar.ReadFlag())
            {
                var s = (float) Ar.Read<Half>();
                scale = new FVector(s, s, s);
            }
            else scale = new FVector((float) Ar.Read<Half>(), (float) Ar.Read<Half>(), (float) Ar.Read<Half>());
            instances[i] = new FInstancedStaticMeshInstanceData(new FTransform(QuatFromRadians(pitch, yaw, roll), origin + offset, scale));
        }

        var randomCount = Ar.Read<int>();
        if (randomCount != count) throw new ParserException(Ar, $"per-instance value count {randomCount} for {count} instances");
        PerInstanceValue = Ar.ReadArray<float>(randomCount);
        PerInstanceSMCustomData = Ar.ReadBulkArray(Ar.Read<float>);

        var renderSize = Ar.Read<long>();
        var renderEnd = Ar.Position + renderSize;
        FVector4[]? renderOrigins = null;
        if (renderSize > 0)
        {
            Ar.Position += sizeof(int); // half-float transforms flag
            var renderCount = Ar.Read<int>();
            Ar.Position += sizeof(int); // custom data floats per instance
            renderOrigins = Ar.ReadBulkArray<FVector4>();
            Ar.SkipBulkArrayData(); // lightmap / shadowmap UV biases
            var transformSize = Ar.Read<int>();
            var transformCount = Ar.Read<int>();
            if (transformCount > 0 && transformSize is not (WuWaRenderTransformHalf or WuWaRenderTransformFloat))
                throw new ParserException(Ar, $"unknown render transform size {transformSize}");
            Ar.Position += (long) transformSize * transformCount; // the packed records give rotation and scale
            Ar.SkipBulkArrayData(); // custom data in render order
            if (Ar.Position != renderEnd) throw new ParserException(Ar, $"render buffer ends at {Ar.Position}, expected {renderEnd}");
            if (renderCount != count || renderOrigins.Length != count) renderOrigins = null;
        }
        else if (renderSize < 0) throw new ParserException(Ar, $"bad render buffer size {renderSize}");

        var sorted = GetOrDefault<int[]>("SortedInstances", []);
        if (renderOrigins != null && sorted.Length == count)
        {
            var seen = new bool[count];
            var ok = true;
            foreach (var k in sorted)
            {
                if ((uint) k >= (uint) count || seen[k]) { ok = false; break; }
                seen[k] = true;
            }
            if (ok)
                for (var r = 0; r < count; r++)
                {
                    var k = sorted[r];
                    var o = renderOrigins[r];
                    var t = instances[k].TransformData;
                    instances[k] = new FInstancedStaticMeshInstanceData(new FTransform(t.Rotation, new FVector(o.X, o.Y, o.Z), t.Scale3D));
                }

        }
        PerInstanceSMData = instances;
    }

    /// <summary>FRotator (radians) to a unit quaternion: UE's formula in double precision.</summary>
    static FQuat QuatFromRadians(double pitch, double yaw, double roll)
    {
        double sp = Math.Sin(pitch / 2), cp = Math.Cos(pitch / 2);
        double sy = Math.Sin(yaw / 2), cy = Math.Cos(yaw / 2);
        double sr = Math.Sin(roll / 2), cr = Math.Cos(roll / 2);
        double x = cr * sp * sy - sr * cp * cy;
        double y = -cr * sp * cy - sr * cp * sy;
        double z = cr * cp * sy - sr * sp * cy;
        double w = cr * cp * cy + sr * sp * sy;
        var n = Math.Sqrt(x * x + y * y + z * z + w * w);
        return new FQuat((float) (x / n), (float) (y / n), (float) (z / n), (float) (w / n));
    }

    public FInstancedStaticMeshInstanceData[] GetInstances() // PerInstanceSMData
    {
        var current = this;
        while (true) {
            if (current.PerInstanceSMData is { Length: > 0 }) {
                return current.PerInstanceSMData;
            }
            current = current.Template?.Load<UInstancedStaticMeshComponent>();
            if (current == null) {
                return [];
            }
        }
    }

    protected internal override void WriteJson(JsonWriter writer, JsonSerializer serializer)
    {
        base.WriteJson(writer, serializer);

        if (PerInstanceSMData is { Length: > 0 })
        {
            writer.WritePropertyName("PerInstanceSMData");
            serializer.Serialize(writer, PerInstanceSMData);
        }

        if (PerInstanceSMCustomData is { Length: > 0 })
        {
            writer.WritePropertyName("PerInstanceSMCustomData");
            serializer.Serialize(writer, PerInstanceSMCustomData);
        }

        if (PerInstanceValue is { Length: > 0 })
        {
            writer.WritePropertyName(nameof(PerInstanceValue));
            serializer.Serialize(writer, PerInstanceValue);
        }

        if (InstanceError != null)
        {
            writer.WritePropertyName(nameof(InstanceError));
            writer.WriteValue(InstanceError);
        }
    }
}
