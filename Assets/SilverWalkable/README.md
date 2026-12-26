# SilverWalkable —— 可行走 / 障碍解包数据与工具

《白银之城》(SilverPalace) 坐标走位所需的「在哪能走、哪里是墙」解包产物，以及生成它们的工具源码。全部数据放在本目录 `数据\` 下，工具源码放在 `工具\` 下，不再散落。

- 坐标单位：厘米（UE 默认），左手系，Z 轴向上。
- 世界变换 `t` 统一为 10 个数：`[x, y, z, qx, qy, qz, qw, sx, sy, sz]`，位置 cm + 旋转四元数 + 缩放。
- 包围盒 `lb` / `wb`：`[o.x, o.y, o.z, e.x, e.y, e.z, r]`，即中心点、三轴半长（extent）、半径。
- 数据文件均为 `.jsonl.gz`：一行一个 JSON 对象，UTF-8，可直接流式逐行读；`00_统计摘要.json` 是纯文本统计。

## 目录结构

```
Assets\SilverWalkable\
├─ README.md
├─ 数据\
│  ├─ 00_统计摘要.json
│  ├─ 01_静态网格_包围盒与简单碰撞.jsonl.gz
│  ├─ 02_关卡摆放_SP_OW_Main持久.jsonl.gz
│  ├─ 03_关卡摆放_主城SP_OW_P单元.jsonl.gz
│  ├─ 04_关卡摆放_SP_OW_Main单元.jsonl.gz
│  ├─ 05_关卡摆放_独立副本.jsonl.gz
│  ├─ 06_FastGeo_主城SP_OW_P单元.jsonl.gz
│  └─ 07_FastGeo_SP_OW_Main单元.jsonl.gz
└─ 工具\
   ├─ pack_walkable.py          # 把原始 JSONL 压成上述紧凑 gz
   ├─ MeshProbe\                # 导出工具源码（Program/UmapMode/LevelDump/FastGeoDump/MeshProbe.csproj）
   └─ CUE4Parse补丁\            # FastGeoStreaming 解析补丁（5 个文件）
```

## 数据文件清单（压缩后合计约 46 MB，解压后约 470 MB）

| 文件 | 内容 | 规模 |
|---|---|---|
| `01_静态网格_包围盒与简单碰撞.jsonl.gz` | 4,311 个静态网格的本地包围盒与简单碰撞形状（由 4,354 行原始网格记录整理，3,610 个带简单碰撞） | 0.91 MB |
| `02_关卡摆放_SP_OW_Main持久.jsonl.gz` | 主世界持久关卡里的组件摆放：smc 1,837、ism 1,019（实例 2,284）、LevelInstance 33 | 0.12 MB |
| `03_关卡摆放_主城SP_OW_P单元.jsonl.gz` | 主城 `PeerageDistrict/SP_OW_P` 单元摆放：smc 10,438、ism 462（实例 2,923）、li 1、纯信息 253 | 0.38 MB |
| `04_关卡摆放_SP_OW_Main单元.jsonl.gz` | 主世界 `SP_OW_Main` 单元摆放：smc 10,901、ism 417（实例 1,918）、dmc 134、li 1、纯信息 7,254、包错误 23 | 0.46 MB |
| `05_关卡摆放_独立副本.jsonl.gz` | 独立副本 / 室内关卡摆放：smc 103,607、ism 14,117（实例 70,285）、dmc 550、li 34 | 3.60 MB |
| `06_FastGeo_主城SP_OW_P单元.jsonl.gz` | 主城 204 个单元的 FastGeo 几何：ism 5,640（实例 73,022），唯一网格 166 | 0.70 MB |
| `07_FastGeo_SP_OW_Main单元.jsonl.gz` | 主世界 7,244 个单元的 FastGeo 几何：smc 130,595、ism 149,598（实例 1,636,838），唯一网格 21,258 | 39.96 MB |

## 字段说明

### 01 静态网格（本地包围盒 + 简单碰撞）

一行一个网格资产，无 `k` 字段：

| 字段 | 含义 |
|---|---|
| `path` / `name` | 网格 uasset 内容路径（`SilverPalace/Content/...`）与资产名 |
| `cooked` | 是否 cooked |
| `ext` / `rb` | 扩展包围盒 / 渲染包围盒：`{o:[x,y,z], e:[x,y,z], r}` |
| `lods` / `verts` / `sections` / `tris` | LOD 数、顶点数、Section 数、三角形数 |
| `trace` | 碰撞 Trace 标志（如 `CTF_UseSimpleAsComplex`） |
| `body_collision` | 物理体碰撞启用（`QueryAndPhysics` 等） |
| `taper` | 简单碰撞是否收窄 |
| `boxes` / `spheres` / `sphyls` / `convex` | 简单碰撞形状：盒 `{c:[中心], rot:[Pitch,Yaw,Roll], s:[尺寸]}`、球、胶囊、凸包 |

网格的摆放位置看 02~05（关卡摆放）或 06/07（FastGeo），本地包围盒用于把每个实例换算出世界占位。

### 02~05 关卡摆放

每行含 `k` 标识记录类型，`p` 为来源单元/关卡路径（去掉了 `SilverPalace/Content/Maps/WP/` 前缀与 `.umap` 后缀；持久关卡为 `null`）：

- `k=smc`（StaticMeshComponent，普通摆放）：`n` 组件名、`m` 网格名、`mp` 网格包路径、`t` 世界变换、`o`/`on`（所属对象/名字，若有）、`ol`、`att`（父组件名）。
- `k=ism`（InstancedStaticMeshComponent，批量实例）：同 `smc` 的 `n/m/mp/t`，外加 `ic` 实例数和 `insts`（实例世界变换 T10 列表）。
- `k=dmc`（DynamicMeshComponent）：`n`、`t`、`o`、`on`（`obj` 记录，无网格路径）。
- `k=li`（LevelInstance）：`n`、`lbl` 标签、`guid`、`t`、`rout` 根、`p_CookedWorldAsset`（引用的子关卡资产）、`p_*` 其它属性、`lic_props`（覆盖属性串）。

### 06~07 FastGeo 几何（`USPFastGeoContainer` 解出的碰撞/渲染体块）

每行 `p` 为来源单元路径（同上去前缀）。

- `k=smc`：`n` 组件名、`an` 所属 Actor 名、`m` 网格名（无法解析时为 `null`）、`mp` 网格包路径（`null` 表示原始导入下标无名字）、`t` 组件世界变换、`lb`/`wb` 本地/世界包围盒、`vis` 可见、`dm` 详情模式（如存在）、`prof` 碰撞配置名、`ce` 碰撞启用（`QueryAndPhysics`/`QueryOnly`/`NoCollision`）、`sim` 是否模拟物理。
- `k=ism`：在 `smc` 字段基础上加 `ic` 实例数、`insts` 实例世界变换 T10 列表（已按 `实例相对 ISM 组件局部 × 组件世界变换` 换算成世界坐标）。

碰撞配置分布（`prof`）见 `00_统计摘要.json`。主世界主要有：`LevelBuilding` 136,226、`NoCollision` 43,892、`LevelLargeDecoration` 40,679、`LevelVegetation` 27,043、`BlockAll` 18,460、`InteriorNoClimbable` 5,862、`BlockAllDynamic` 3,792、`Custom` 1,740、`LevelTree` 1,308、`BlockVehicle` 943、`AirWall` 167、`LevelSmallDecoration` 69、`Pawn` 6、`Spectator` 4、`Liquid` 1、`PhysicsActor` 1；主城主要是 `LevelBuilding` 3,514、`LevelBuildingWithIK` 975、`LevelLargeDecoration` 648、`BlockAll` 317、`LevelVegetation` 87、`NoCollision` 50、`LevelSmallDecoration` 25、`Custom` 24。

## 怎么用这份数据判可行走

1. 先用 06/07（FastGeo）和 02~05（关卡摆放）按 `p`（单元/关卡）筛选当前位置附近的组件与实例，每个实例用 `t` 和 01 里同名 `m` 的本地面碰撞形状算出世界占位。
2. 碰撞过滤建议：`ce=NoCollision` 直接视为可穿越；`prof` 属于 `BlockAll` / `BlockAllDynamic` / `AirWall` / `BlockVehicle` / `LevelBuilding` / `LevelBuildingWithIK` / `InteriorNoClimbable` 的体积算阻挡；`LevelVegetation` 视需求决定是草（可走）还是树（挡路）；`LevelLargeDecoration`/`LevelSmallDecoration`/`Custom` 需按网格包围盒判定（小型摆件可走、大型家具当障碍）。
3. 06/07 的 `m=null` 记录（主城 261 条、主世界 13,219 条）多数是 `BlockAll`/`QueryAndPhysics` 的放大体块（堵路/空气墙），没有细分网格，直接用 `wb` 世界包围盒当墙体即可。
4. 关卡摆放（02~05）里的普通组件/实例只带 `t` 和网格名，没有 FastGeo 的 `prof/ce`，需回查 01 的 `body_collision`/`trace` 或按网格名自行归类。

## 读取方式

C#（逐行流式，避免把 400 MB 一次读入内存）：

```csharp
using var fs = File.OpenRead(@"D:\TrustSP\Assets\SilverWalkable\数据\07_FastGeo_SP_OW_Main单元.jsonl.gz");
using var gz = new GZipStream(fs, CompressionMode.Decompress);
using var sr = new StreamReader(gz, Encoding.UTF8);
while (sr.ReadLine() is { Length: > 0 } line)
{
    using var doc = JsonDocument.Parse(line);
    // ...
}
```

Python：`gzip.open(path, "rt", encoding="utf-8")` 后逐行 `json.loads`。

## 已知缺口（不影响 P0 障碍网格使用）

- 23 个 `SP_OW_Main` 单元未解出（`04` 中的 `pkgerr` 计数与 `07` 中未产出的单元）：部分是包空/Size=0，部分是 `Invalid bool value` 的 IoStore ContainerHeader 兼容问题（与 .umap 解析同一处）。
- 蓝图 Actor 里通过 `SimpleConstructionScript` 模板挂的网格组件没有逐实例展开（`02~05` 中组件 `m=null`：主城约 1,573、主世界约 3,311 条）。
- 701 个网格没有简单碰撞，需要读 ubulk 顶点自行算凸包，目前未做。
- 138 个 `_P` 地图补丁容器未合并进基础 8 容器（增量覆盖文件缺失）。
- 独立副本 201 个 umap 与两张持久关卡没有 FastGeo 容器（属正常）。

## 工具源码

### MeshProbe（导出工具）

位于 `工具\MeshProbe\`，.NET 10 控制台工程，依赖本地 CUE4Parse master 源码。`MeshProbe.csproj` 里的 `ProjectReference` 现指向构建时的工作区绝对路径，重新构建前需改成本机 CUE4Parse 源码路径，并把 `工具\CUE4Parse补丁\` 的 5 个文件覆盖到 `CUE4Parse\UE4\Assets\Exports\FastGeoStreaming\` 与 `...\FPrimitiveSceneProxyDesc.cs` 对应位置。

运行前需设置环境变量：

```
WALK_KEYFILE=E:\TrustSP\jiebao\aes_work\all_keys.tsv   # GUID+Key 的 TSV 密钥表
WALK_UE=GAME_SilverPalace
WALK_LIMIT=<数量>                                        # 可选，限制处理数
```

模式（`MeshProbe <模式> ...`）：`umapinfo`、`fastgeo <key> <maxComp>`、`cellsurvey`、`actordump`、`leveldump <key> <out> [exact]`、`levelbatch <filter> <out> [skip]`、`fastgeobatch <filter> <out> [skip]`、`comptest`、`batch`。本次数据即由 `levelbatch` 与 `fastgeobatch` 导出原始 JSONL，再由 `pack_walkable.py` 压缩整理。

### CUE4Parse 补丁（`工具\CUE4Parse补丁\`）

SP 分支的 FastGeo 二进制布局适配，改动的文件：

- `FFastGeoPrimitiveComponent.cs`：读取 LocalBounds/WorldBounds → 可见标志 → CustomPrimitiveData → SpDetailMode → 导航几何字节 → BodyInstance 标签属性流 → 跳过 278 字节不透明代理块 → 读组件名/Actor 名。
- `FFastGeoStaticMeshComponentBase.cs`：读网格代理描述块（首 int32 为 FastGeo 资产数组下标，再跳 100 字节），`bUseDefaultCollision` 视为 false。
- `FFastGeoMeshComponent.cs`：读取 OverrideMaterials 数组。
- `UFastGeoContainer.cs`：SP 分支只读 SMC/ISM 簇，HLOD 置空。
- `FPrimitiveSceneProxyDesc.cs`：为 `FStaticMeshSceneProxyDesc` 增加无参构造。

### pack_walkable.py

读取原始导出 JSONL，字段名缩写、数值四舍五入到 2 位小数、丢弃调试字段，输出到 `pack_out\`，再复制到 `数据\`。脚本内路径为构建时绝对路径，重新打包时按本机位置修改。

## 原始数据来源

- 关卡摆放原始导出与 FastGeo 原始导出：由 MeshProbe 从 `E:\TrustSP\jiebao\大世界地图_全量解包\资源\SilverPalace\Content\Maps\WP\` 解出。
- 静态网格包围盒与简单碰撞原始表：`E:\TrustSP\jiebao\ArtRes静态网格_全量解包\04_静态网格碰撞与包围盒.jsonl`（约 5 MB，未压缩版）。
- `D:\TrustSP\TrustSP.csproj` 已将 `Assets\SilverWalkable\**` 从编译、页面、资源、内容项全部排除：本目录只作归档资源留在工程内，不参与编译，也不会被拷进构建输出目录。