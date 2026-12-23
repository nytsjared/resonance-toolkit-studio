namespace CUE4Parse.UE4.Assets.Exports.FastGeoStreaming;

public class FFastGeoStaticMeshComponentBase : FFastGeoMeshComponent
{
    public bool bUseDefaultCollision;

    public FFastGeoStaticMeshComponentBase(FFastGeoArchive Ar) : base(Ar)
    {
        SceneProxyDesc.StaticMeshSceneProxyDesc = new FStaticMeshSceneProxyDesc(Ar);
        bUseDefaultCollision = Ar.ReadBoolean();
        // WuWa: an array of 3-uint records (empty in all 109 test components; meaning unknown)
        if (Ar.Game is GAME_WutheringWaves) Ar.SkipFixedArray(sizeof(uint)*3);
    }
}

public class FFastGeoStaticMeshComponent : FFastGeoStaticMeshComponentBase
{
    public FFastGeoStaticMeshComponent(FFastGeoArchive Ar) : base(Ar) { }
}
