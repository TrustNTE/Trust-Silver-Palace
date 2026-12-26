namespace CUE4Parse.UE4.Assets.Exports.FastGeoStreaming;

public class FFastGeoStaticMeshComponentBase : FFastGeoMeshComponent
{
    public bool bUseDefaultCollision;

    public FFastGeoStaticMeshComponentBase(FFastGeoArchive Ar) : base(Ar)
    {
        if (Ar.Game is GAME_SilverPalace)
        {
            // 白银之城：网格代理描述块 104 字节，首个 int32 为 FastGeo 资产数组下标，余下 100 字节为渲染侧参数
            SceneProxyDesc.StaticMeshSceneProxyDesc = new FStaticMeshSceneProxyDesc
            {
                StaticMesh = Ar.ReadFPackageIndex()
            };
            Ar.Position += 100;
            bUseDefaultCollision = false;
            return;
        }
        SceneProxyDesc.StaticMeshSceneProxyDesc = new FStaticMeshSceneProxyDesc(Ar);
        bUseDefaultCollision = Ar.ReadBoolean();
        if (Ar.Game is GAME_WutheringWaves) Ar.SkipFixedArray(sizeof(uint)*3);
    }
}

public class FFastGeoStaticMeshComponent : FFastGeoStaticMeshComponentBase
{
    public FFastGeoStaticMeshComponent(FFastGeoArchive Ar) : base(Ar) { }
}
