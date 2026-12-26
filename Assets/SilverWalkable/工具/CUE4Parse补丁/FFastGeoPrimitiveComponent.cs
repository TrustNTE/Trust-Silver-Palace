using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.Objects.Core.Math;
using CUE4Parse.UE4.Objects.UObject;

namespace CUE4Parse.UE4.Assets.Exports.FastGeoStreaming;

public class FFastGeoPrimitiveComponent : FFastGeoComponent
{
    public FBoxSphereBounds LocalBounds;
    public FBoxSphereBounds WorldBounds;
    public bool bVisible;
    public bool bStaticWhenNotMoveable;
    public bool bFillCollisionUnderneathForNavmesh;
    public bool bRasterizeAsFilledConvexVolume;
    public bool bCanEverAffectNavigation;
    public bool bMultiBodyOverlap;
    public int SurrogateComponentDescriptorIndex;
    public float[] CustomPrimitiveData;
    public EHasCustomNavigableGeometry bHasCustomNavigableGeometry;
    public FPackageIndex[]? RuntimeVirtualTextures;
    public FStructFallback? BodyInstance;
    public FSceneProxyDesc SceneProxyDesc;
    public object? CustomGameData;
    public int SpFlag0;
    public int SpFlag1;
    public int SpDetailMode;
    public string? SpCompName;
    public string? SpActorName;
    public FName SpFName;

    public FFastGeoPrimitiveComponent(FFastGeoArchive Ar) : base(Ar)
    {
        LocalBounds = new FBoxSphereBounds(Ar);
        WorldBounds = new FBoxSphereBounds(Ar);
        bVisible = Ar.ReadBoolean();
        bStaticWhenNotMoveable = Ar.ReadBoolean();
        if (Ar.Game is GAME_SilverPalace)
        {
            // 白银之城布局：两个 4 字节布尔标志（基类按 int32 读取）、CustomPrimitiveData 浮点数组（int32 计数的普通数组）、
            // 4 字节细节模式、1 字节导航几何标记，随后是 BodyInstance 的标签属性流（TypeName 节点形式）
            SpFlag0 = bVisible ? 1 : 0;
            SpFlag1 = bStaticWhenNotMoveable ? 1 : 0;
            var ncpd = Ar.Read<int>();
            CustomPrimitiveData = ncpd > 0 && ncpd < 4096 ? Ar.ReadArray(ncpd, () => Ar.Read<float>()) : [];
            SpDetailMode = Ar.Read<int>();
            Ar.Read<byte>();
            BodyInstance = new FStructFallback();
            UObject.DeserializePropertiesTagged(BodyInstance.Properties, Ar, true);
            SceneProxyDesc = new FSceneProxyDesc();
            // 图元/静态网格代理描述块共 278 字节，内容是渲染侧开关与参数，不影响摆放与碰撞；静态网格下标在后续网格基类里读取
            Ar.Position += 278;
            // 组件自定义数据：FName + 组件名（Static_/Instance_ 前缀）+ 所属 Actor 名
            SpFName = Ar.ReadFName();
            SpCompName = Ar.ReadFString();
            SpActorName = Ar.ReadFString();
            CustomGameData = (SpFName, SpCompName, SpActorName);
            return;
        }
        bFillCollisionUnderneathForNavmesh = Ar.ReadBoolean();
        bRasterizeAsFilledConvexVolume = Ar.ReadBoolean();
        bCanEverAffectNavigation = Ar.ReadBoolean();
        bMultiBodyOverlap = Ar.Game >= GAME_UE5_8 && Ar.ReadBoolean();
        if (Ar.Game is GAME_LEGOBatmanLegacyoftheDarkKnight) Ar.Position += 4;
        if (Ar.Game is GAME_WutheringWaves)
        {
            bMultiBodyOverlap = Ar.ReadBoolean();
            SurrogateComponentDescriptorIndex = Ar.Read<int>();
            CustomPrimitiveData = Ar.ReadArray<float>();
            DetailMode = Ar.Read<EDetailMode>();
            bHasCustomNavigableGeometry = Ar.Read<EHasCustomNavigableGeometry>();
            RuntimeVirtualTextures = Ar.ReadArray(Ar.ReadFPackageIndex);
            SceneProxyDesc = new FSceneProxyDesc();
            Ar.Position += 377;
            return;
        }
        SurrogateComponentDescriptorIndex = Ar.Game >= GAME_UE5_8 ? Ar.Read<int>() : 0;
        CustomPrimitiveData = Ar.ReadArray<float>();
        DetailMode = Ar.Game is < GAME_UE5_8 and not GAME_GearsofWarEDay ? Ar.Read<EDetailMode>() : EDetailMode.Low;
        bHasCustomNavigableGeometry = Ar.Read<EHasCustomNavigableGeometry>();
        RuntimeVirtualTextures = Ar.ReadArray(Ar.ReadFPackageIndex);
        BodyInstance = Ar.Game < GAME_UE5_8 && Ar.Game is not GAME_GearsofWarEDay ? new FStructFallback(Ar, "BodyInstance") : null;
        SceneProxyDesc = new FSceneProxyDesc(Ar);
        if (Ar.Game >= GAME_UE5_8 && SceneProxyDesc.PrimitiveSceneProxyDesc.bCollisionEnabled)
        {
            BodyInstance = new FStructFallback(Ar, "BodyInstance");
            var InstanceBodyIndex = Ar.Read<int>();
        }
        if (Ar.Game is GAME_GearsofWarEDay) Ar.Position += 41;
        if (Ar.Game is GAME_Splitgate2) Ar.Position += 4;
        if (Ar.Game is GAME_PhantomBladeZero) Ar.Position += 13;
    }
}