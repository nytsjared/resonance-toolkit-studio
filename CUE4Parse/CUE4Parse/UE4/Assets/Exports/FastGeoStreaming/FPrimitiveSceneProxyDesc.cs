using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.Assets.Utils;
using CUE4Parse.UE4.Objects.Core.Math;
using CUE4Parse.UE4.Objects.UObject;
using CUE4Parse.UE4.Readers;

namespace CUE4Parse.UE4.Assets.Exports.FastGeoStreaming;

public class FSceneProxyDesc
{
    public FPrimitiveSceneProxyDesc PrimitiveSceneProxyDesc;
    public FStaticMeshSceneProxyDesc? StaticMeshSceneProxyDesc;
    public FInstancedStaticMeshSceneProxyDesc? InstancedStaticMeshSceneProxyDesc;
    public FSkinnedMeshSceneProxyDesc? SkinnedMeshSceneProxyDesc;
    public FInstancedSkinnedMeshSceneProxyDesc? InstancedSkinnedMeshSceneProxyDesc;

    public FSceneProxyDesc() { }

    public FSceneProxyDesc(FFastGeoArchive Ar)
    {
        PrimitiveSceneProxyDesc = new FPrimitiveSceneProxyDesc(Ar);
    }
}

[StructFallback]
public struct FLightingChannels
{
    public bool bChannel0;
    public bool bChannel1;
    public bool bChannel2;

    public FLightingChannels(FArchive Ar)
    {
        bChannel0 = Ar.ReadBoolean();
        bChannel1 = Ar.ReadBoolean();
        bChannel2 = Ar.ReadBoolean();
    }

    public FLightingChannels(FStructFallback fallback)
    {
        bChannel0 = fallback.GetOrDefault(nameof(bChannel0), false);
        bChannel1 = fallback.GetOrDefault(nameof(bChannel1), false);
        bChannel2 = fallback.GetOrDefault(nameof(bChannel2), false);
    }
}

public class FPrimitiveSceneProxyDesc(FArchive Ar)
{
    /// <summary>WuWa: bytes after WuWaFlags in the scene proxy description (see _wuwaTail).</summary>
    public const int WuWaTailSize = 193;
    private static bool SkipWuWaTail(FArchive Ar) { Ar.Position += WuWaTailSize; return true; }

    // WuWa (GAME_WutheringWaves, build 26726998): 47 four-byte words here (the UE 5.8 bool count), but not in the UE order:
    // read under UE names a plain static box would have bRenderInMainPass false and bIsFirstPerson / bHoldout true.
    // So they are kept raw in WuWaFlags and the UE-named bools below stay false, except CastShadow = WuWaFlags[0]
    // != 0 (probable: 0 only on 4 of 109 test components, all in Imposter cells). The old fixed skip read 46 of them
    // (377 bytes in all, 4 short), which was the shift that broke every container.
    // Kept as raw 32-bit words, not validated as bools: words 40 and 41 carry other data in some cells (00 48 00 00,
    // low byte 255) while the layout stays the same, which a strict bool read turned into 14 failed HuangLong containers.
    public const int WuWaFlagCount = 47;
    [System.ThreadStatic] private static uint[]? _wuwaFlagsRead;
    private static uint[] ReadWuWaFlags(FArchive ar) => _wuwaFlagsRead = ar.ReadArray<uint>(WuWaFlagCount);
    private static uint[]? TakeWuWaFlags() { var f = _wuwaFlagsRead; _wuwaFlagsRead = null; return f; }
    public bool CastShadow = Ar.Game is GAME_WutheringWaves ? ReadWuWaFlags(Ar)[0] != 0 : Ar.ReadBoolean();
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public uint[]? WuWaFlags = Ar.Game is GAME_WutheringWaves ? TakeWuWaFlags() : null;
    public bool bReceivesDecals = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bOnlyOwnerSee = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bOwnerNoSee = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bUseViewOwnerDepthPriorityGroup = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bVisibleInReflectionCaptures = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bVisibleInRealTimeSkyCaptures = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bVisibleInRayTracing = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bVisibleInReflections = Ar.Game is GAME_WutheringWaves ? false : Ar.Game >= GAME_UE5_8 || Ar.Game is GAME_PhantomBladeZero && Ar.ReadBoolean();
    public bool bRenderInDepthPass = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bRenderInMainPass = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bTreatAsBackgroundForOcclusion = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bCastDynamicShadow = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bCastStaticShadow = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bEmissiveLightSource = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bAffectDynamicIndirectLighting = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bAffectIndirectLightingWhileHidden = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bAffectDistanceFieldLighting = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bCastVolumetricTranslucentShadow = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bCastContactShadow = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bCastHiddenShadow = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bCastShadowAsTwoSided = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bSelfShadowOnly = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bCastInsetShadow = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bCastCinematicShadow = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bCastFarShadow = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bLightAttachmentsAsGroup = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bSingleSampleShadowFromStationaryLights = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bUseAsOccluder = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bHasPerInstanceHitProxies = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bReceiveMobileCSMShadows = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bRenderCustomDepth = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bVisibleInSceneCaptureOnly = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bHiddenInSceneCapture = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bForceMipStreaming = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bRayTracingFarField = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bHoldout = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bIsFirstPerson = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bIsFirstPersonWorldSpaceRepresentation = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bCollisionEnabled = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bIsHidden = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bSupportsWorldPositionOffsetVelocity = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bIsInstancedStaticMesh = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bHasStaticLighting = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bHasValidSettingsForStaticLighting = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bIsPrecomputedLightingValid = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    public bool bShadowIndirectOnly = Ar.Game is not GAME_WutheringWaves && Ar.ReadBoolean();
    // WuWa: after WuWaFlags, Kuro writes WuWaTailSize bytes that do not follow the UE5 order below
    // (unaligned byte fields, e.g. a 1.0f at +39 of the block); not decoded, so skipped as one block and the fields below
    // stay default for WuWa.
    private readonly bool _wuwaTail = Ar.Game is GAME_WutheringWaves && SkipWuWaTail(Ar);
    public EComponentMobility Mobility = Ar.Game is GAME_WutheringWaves ? default : Ar.Read<EComponentMobility>();
    public int TranslucencySortPriority = Ar.Game is GAME_WutheringWaves ? default : Ar.Read<int>();
    public float TranslucencySortDistanceOffset = Ar.Game is GAME_WutheringWaves ? default : Ar.Read<float>();
    public ELightmapType LightmapType = Ar.Game is GAME_WutheringWaves ? default : Ar.Read<ELightmapType>();
    public ESceneDepthPriorityGroup ViewOwnerDepthPriorityGroup = Ar.Game is GAME_WutheringWaves ? default : Ar.Read<ESceneDepthPriorityGroup>();
    public int CustomDepthStencilValue = Ar.Game is GAME_WutheringWaves ? default : Ar.Read<int>();
    public ERendererStencilMask CustomDepthStencilWriteMask = Ar.Game is GAME_WutheringWaves ? default : Ar.Read<ERendererStencilMask>();
    public FLightingChannels LightingChannels = Ar.Game is GAME_WutheringWaves ? default : new FLightingChannels(Ar);
    public ERayTracingGroupCullingPriority RayTracingGroupCullingPriority = Ar.Game is GAME_WutheringWaves ? default : Ar.Read<ERayTracingGroupCullingPriority>();
    public EIndirectLightingCacheQuality IndirectLightingCacheQuality = Ar.Game is GAME_WutheringWaves ? default : Ar.Read<EIndirectLightingCacheQuality>();
    public EShadowCacheInvalidationBehavior ShadowCacheInvalidationBehavior = Ar.Game is GAME_WutheringWaves ? default : Ar.Read<EShadowCacheInvalidationBehavior>();
    public ESceneDepthPriorityGroup DepthPriorityGroup = Ar.Game is GAME_WutheringWaves ? default : Ar.Read<ESceneDepthPriorityGroup>();
    public byte VirtualTextureLodBias = Ar.Game is GAME_WutheringWaves ? default : Ar.Read<byte>();
    public int VirtualTextureCullMips = Ar.Game is GAME_WutheringWaves ? default : Ar.Read<int>();
    public byte VirtualTextureMinCoverage = Ar.Game is GAME_WutheringWaves ? default : Ar.Read<byte>();
    public int VisibilityId = Ar.Game is GAME_WutheringWaves ? default : Ar.Read<int>();
    public float CachedMaxDrawDistance = Ar.Game is GAME_WutheringWaves ? default : Ar.Read<float>();
    public float MinDrawDistance = Ar.Game is GAME_WutheringWaves ? default : Ar.Read<float>();
    public float BoundsScale = Ar.Game is GAME_WutheringWaves ? default : Ar.Read<float>();
    public int RayTracingGroupId = Ar.Game is GAME_WutheringWaves ? default : Ar.Read<int>();
    public ERuntimeVirtualTextureMainPassType VirtualTextureRenderPassType = Ar.Game is GAME_WutheringWaves ? default : Ar.Read<ERuntimeVirtualTextureMainPassType>();
    public float VirtualTextureMainPassMaxDrawDistance = Ar.Game is GAME_WutheringWaves ? default : Ar.Read<float>();
}

public class FSkinnedMeshSceneProxyDesc(FFastGeoArchive Ar)// : FPrimitiveSceneProxyDesc
{
    public bool bForceWireframe = Ar.ReadBoolean();
    public bool bCanHighlightSelectedSections = Ar.ReadBoolean();
    public bool bRenderStatic = Ar.ReadBoolean();
    public bool bPerBoneMotionBlur = Ar.ReadBoolean();
    public bool bCastCapsuleDirectShadow = Ar.ReadBoolean();
    public bool bCastCapsuleIndirectShadow = Ar.ReadBoolean();
    public bool bCPUSkinning = Ar.ReadBoolean();
    public float StreamingDistanceMultiplier = Ar.Read<float>();
    public float NanitePixelProgrammableDistance = Ar.Read<float>();
    public float CapsuleIndirectShadowMinVisibility = Ar.Read<float>();
    public float OverlayMaterialMaxDrawDistance = Ar.Read<float>();
    public int PredictedLODLevel = Ar.Read<int>();
    public float MaxDistanceFactor = Ar.Read<float>();
    public FVector ComponentScale = new FVector(Ar);
    public FPackageIndex SkinnedAsset = Ar.ReadFPackageIndex();
    public FPackageIndex OverlayMaterial = Ar.ReadFPackageIndex();
    public FPackageIndex[] MaterialSlotsOverlayMaterial = Ar.ReadArray(Ar.ReadFPackageIndex);
}

public class FInstancedSkinnedMeshSceneProxyDesc(FFastGeoArchive Ar)// : FSkinnedMeshSceneProxyDesc
{
    public float AnimationMinScreenSize = Ar.Read<float>();
    public int InstanceMinDrawDistance = Ar.Read<int>();
    public int InstanceStartCullDistance = Ar.Read<int>();
    public int InstanceEndCullDistance = Ar.Read<int>();
}

public class FStaticMeshSceneProxyDesc
{
    public FPackageIndex StaticMesh;
    public FPackageIndex MeshPaintTexture;
    public FPackageIndex OverlayMaterial;
    public FPackageIndex[] MaterialSlotsOverlayMaterial;
    public float OverlayMaterialMaxDrawDistance;
    public int ForcedLodModel;
    public int MinLOD;
    public float WorldPositionOffsetDisableDistance;
    public float NanitePixelProgrammableDistance;
    public float DistanceFieldSelfShadowBias;
    public float DistanceFieldIndirectShadowMinVisibility;
    public int StaticLightMapResolution;
    public int MeshPaintTextureCoordinateIndex;
    public bool bReverseCulling;
    public bool bEvaluateWorldPositionOffset;
    public bool bOverrideMinLOD;
    public bool bCastDistanceFieldIndirectShadow;
    public bool bOverrideDistanceFieldSelfShadowBias;
    public bool bEvaluateWorldPositionOffsetInRayTracing;
    public bool bSortTriangles;
    public bool bDisallowNanite;
    public bool bForceDisableNanite;
    public bool bForceNaniteForMasked;

    /// <summary>WuWa: bytes of the static mesh scene proxy description after StaticMesh.</summary>
    public const int WuWaStaticMeshDescSize = 84;

    public FStaticMeshSceneProxyDesc(FFastGeoArchive Ar)
    {
        StaticMesh = Ar.ReadFPackageIndex();
        if (Ar.Game is GAME_WutheringWaves)
        {   // not the UE5 order: 21 words, in all 109 test components 0, 1.0, 0, 0, 0.1, 64 or 256 (an int), 0 x6,
            // 180.0, 40.0, 0.5, 0, a per-mesh float (1.0, 1.35, 6.2...), 0, -1.0, 0, 1.0. Not decoded.
            Ar.Position += WuWaStaticMeshDescSize;
            return;
        }
        else if (Ar.Game is GAME_SilverPalace)
        {
            Ar.Position += 92;
            return;
        }
        MeshPaintTexture = Ar.Game is >= GAME_UE5_8 or GAME_GearsofWarEDay ? Ar.ReadFPackageIndex() : new FPackageIndex();
        OverlayMaterial = Ar.ReadFPackageIndex();
        MaterialSlotsOverlayMaterial = Ar.ReadArray(Ar.ReadFPackageIndex);
        if (Ar.Game is GAME_GearsofWarEDay)
        {
            Ar.Position += 84;
            return;
        }
        if (Ar.Game is GAME_PhantomBladeZero)
        {
            Ar.Position += 108;
            return;
        }
        if (Ar.Game is GAME_Splitgate2)
        {
            Ar.Position += 72;
            Ar.SkipFixedArray(34);
            Ar.Position += 17;
            return;
        }
        OverlayMaterialMaxDrawDistance = Ar.Read<float>();
        ForcedLodModel = Ar.Read<int>();
        MinLOD = Ar.Read<int>();
        WorldPositionOffsetDisableDistance = Ar.Read<float>();
        NanitePixelProgrammableDistance = Ar.Read<float>();
        DistanceFieldSelfShadowBias = Ar.Read<float>();
        DistanceFieldIndirectShadowMinVisibility = Ar.Read<float>();
        StaticLightMapResolution = Ar.Read<int>();
        MeshPaintTextureCoordinateIndex = Ar.Game >= GAME_UE5_8 ? Ar.Read<int>() : 0;
        bReverseCulling = Ar.ReadBoolean();
        bEvaluateWorldPositionOffset = Ar.ReadBoolean();
        bOverrideMinLOD = Ar.ReadBoolean();
        bCastDistanceFieldIndirectShadow = Ar.ReadBoolean();
        bOverrideDistanceFieldSelfShadowBias = Ar.ReadBoolean();
        bEvaluateWorldPositionOffsetInRayTracing = Ar.ReadBoolean();
        bSortTriangles = Ar.ReadBoolean();
        bDisallowNanite = Ar.ReadBoolean();
        bForceDisableNanite = Ar.ReadBoolean();
        bForceNaniteForMasked = Ar.ReadBoolean();
    }
}

public class FInstancedStaticMeshSceneProxyDesc(FFastGeoArchive Ar)// : FStaticMeshSceneProxyDesc
{
    public float InstanceLODDistanceScale = Ar.Read<float>();
    public int InstanceMinDrawDistance = Ar.Game != GAME_Splitgate2 ? Ar.Read<int>() : 0;
    public int InstanceStartCullDistance = Ar.Read<int>();
    public int InstanceEndCullDistance = Ar.Read<int>();
    public bool bUseGpuLodSelection = Ar.ReadBoolean();
}
