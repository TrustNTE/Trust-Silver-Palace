using CUE4Parse.UE4.Objects.UObject;

namespace CUE4Parse.UE4.Assets.Exports.FastGeoStreaming;

public class FFastGeoMeshComponent : FFastGeoPrimitiveComponent
{
    public FPackageIndex[] OverrideMaterials;

    public FFastGeoMeshComponent(FFastGeoArchive Ar) : base(Ar)
    {
        if (Ar.Game is GAME_SilverPalace)
        {
            // 白银之城：自定义图元数据后接一个数组，非空时按网格资产下标读取
            var nOv = Ar.Read<int>();
            OverrideMaterials = nOv > 0 && nOv < 4096 ? Ar.ReadArray(nOv, Ar.ReadFPackageIndex) : [];
            return;
        }
        OverrideMaterials = Ar.ReadArray(Ar.ReadFPackageIndex);
    }
}
