using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace TrustSP.Services.Position.Silver
{
    /// <summary>官方 AreaChecker 粗包围盒（世界坐标 cm）：[minX,minY,minZ]~[maxX,maxY,maxZ]。</summary>
    public sealed class SilverIndoorTriggerBox
    {
        public double MinX { get; init; }
        public double MinY { get; init; }
        public double MinZ { get; init; }
        public double MaxX { get; init; }
        public double MaxY { get; init; }
        public double MaxZ { get; init; }

        public bool Contains(double x, double y, double z)
            => x >= MinX && x <= MaxX && y >= MinY && y <= MaxY && z >= MinZ && z <= MaxZ;
    }

    /// <summary>
    /// 一个室内楼层（下水道）：C_IndoorTable + C_FloorTable + C_FloorTile_* 的解包结果。
    /// 楼层图是世界地图上的一张独立图：中心 = C_IndoorTable.WorldLocation，比例 = C_FloorTable.PixelSizeRate，
    /// 画布 = TileColNum×TileSize.x × TileRowNum×TileSize.y；换算 Y 同向不翻转。
    /// </summary>
    public sealed class SilverIndoorFloor
    {
        public int IndoorId { get; init; }
        public int FloorId { get; init; }
        /// <summary>sewer = 下水道（地下）；surface_indoor = 地面建筑室内（如数探事务所）。</summary>
        public string Category { get; init; } = "sewer";
        public string IndoorName { get; init; } = "";
        public string FloorName { get; init; } = "";
        public string Area { get; init; } = "";
        public string DisplayName { get; init; } = "";
        public int NameId { get; init; }
        public int FloorNum { get; init; }
        /// <summary>下水道世界子区域 ID（WorldID 103~106，C_SubRegionData）：UDP MapId 命中时直达楼层；地面室内为空。</summary>
        public IReadOnlyList<ulong> MapIds { get; init; } = Array.Empty<ulong>();
        /// <summary>官方 AreaChecker 粗包围盒；UDP MapId 仍是地表子区域时代替 map_id 判定室内/地下。</summary>
        public IReadOnlyList<SilverIndoorTriggerBox> TriggerBoxes { get; init; } = Array.Empty<SilverIndoorTriggerBox>();
        /// <summary>true = 除触发盒外还要求世界坐标落在楼层图非透明图面内（地面建筑防街道误判）。</summary>
        public bool RequireFootprint { get; init; }
        public int FootprintWidth { get; init; }
        public int FootprintHeight { get; init; }
        /// <summary>footprint.bin：逐像素 1=图面 / 0=透明底，行优先 y*width+x。</summary>
        public byte[]? FootprintMask { get; init; }
        public SilverMapWorldPoint CenterWorld { get; init; } = new();
        public double PixelSizeRateCm { get; init; } = 20.0;
        public double CanvasWidth { get; init; }
        public double CanvasHeight { get; init; }
        public int TileSize { get; init; } = 1024;
        public int GridCols { get; init; } = 1;
        public int GridRows { get; init; } = 1;
        /// <summary>grid[row][col] = 官方 TileID（-1 表示空位，已生成白底占位瓦片）。</summary>
        public IReadOnlyList<IReadOnlyList<int>> TileIds { get; init; } = Array.Empty<IReadOnlyList<int>>();
        public string TileDirectory { get; init; } = "";
        public string ThumbnailPath { get; init; } = "";
        public bool IsDefault { get; init; }

        public bool IsSurfaceIndoor => string.Equals(Category, "surface_indoor", StringComparison.OrdinalIgnoreCase);

        public string FullLabel => IsSurfaceIndoor
            ? $"室内 · {(string.IsNullOrEmpty(IndoorName) ? Area : IndoorName)} · {FloorName}"
            : string.IsNullOrEmpty(Area)
                ? $"地下 · 下水道{FloorName}"
                : $"地下 · {Area}下水道 · {FloorName}";

        public double WorldMinX => CenterWorld.X - CanvasWidth / 2.0 * PixelSizeRateCm;
        public double WorldMaxX => CenterWorld.X + CanvasWidth / 2.0 * PixelSizeRateCm;
        public double WorldMinY => CenterWorld.Y - CanvasHeight / 2.0 * PixelSizeRateCm;
        public double WorldMaxY => CenterWorld.Y + CanvasHeight / 2.0 * PixelSizeRateCm;

        public bool MatchesMapId(ulong mapId)
        {
            for (int i = 0; i < MapIds.Count; i++)
                if (MapIds[i] == mapId) return true;
            return false;
        }

        public bool ContainsWorld(double worldX, double worldY)
            => worldX >= WorldMinX && worldX <= WorldMaxX && worldY >= WorldMinY && worldY <= WorldMaxY;

        public bool ContainsTrigger(double worldX, double worldY, double worldZ)
        {
            for (int i = 0; i < TriggerBoxes.Count; i++)
                if (TriggerBoxes[i].Contains(worldX, worldY, worldZ)) return true;
            return false;
        }

        /// <summary>世界坐标换算成像素后采样 footprint.bin；未配置掩码时视为通过。</summary>
        public bool ContainsFootprint(double worldX, double worldY)
        {
            var mask = FootprintMask;
            if (mask == null || FootprintWidth <= 0 || FootprintHeight <= 0) return true;
            var (px, py) = WorldToPixel(worldX, worldY);
            int ix = (int)Math.Floor(px);
            int iy = (int)Math.Floor(py);
            if (ix < 0 || iy < 0 || ix >= FootprintWidth || iy >= FootprintHeight) return false;
            return mask[iy * FootprintWidth + ix] != 0;
        }

        public bool ContainsPixel(double px, double py)
            => px >= 0 && px <= CanvasWidth && py >= 0 && py <= CanvasHeight;

        /// <summary>世界坐标（cm）→ 楼层图像素（Y 同向不翻转）。</summary>
        public (double Px, double Py) WorldToPixel(double worldX, double worldY)
        {
            double px = CanvasWidth / 2.0 + (worldX - CenterWorld.X) / PixelSizeRateCm;
            double py = CanvasHeight / 2.0 + (worldY - CenterWorld.Y) / PixelSizeRateCm;
            return (px, py);
        }

        public (double X, double Y) PixelToWorld(double px, double py)
        {
            double x = CenterWorld.X + (px - CanvasWidth / 2.0) * PixelSizeRateCm;
            double y = CenterWorld.Y + (py - CanvasHeight / 2.0) * PixelSizeRateCm;
            return (x, y);
        }

        public (int Col, int Row, double LocalX, double LocalY) PixelToTile(double px, double py)
        {
            int col = (int)Math.Floor(px / TileSize);
            int row = (int)Math.Floor(py / TileSize);
            col = Math.Clamp(col, 0, Math.Max(0, GridCols - 1));
            row = Math.Clamp(row, 0, Math.Max(0, GridRows - 1));
            return (col, row, px - col * TileSize, py - row * TileSize);
        }

        public int TileIdAt(int col, int row)
        {
            if (row >= 0 && row < TileIds.Count && col >= 0 && col < TileIds[row].Count)
                return TileIds[row][col];
            return -1;
        }
    }

    /// <summary>
    /// 室内/下水道楼层地图元数据（Assets\SilverMaps\indoor_meta.json）。
    /// 官方客户端用场景 AreaChecker.InstanceID 匹配 C_FloorTable.InstanceIDList 判定当前楼层；UDP CS_LocationSync 不带 FloorID。
    /// 本类两层判定：① MapId 属于下水道世界（103~106）且在楼层图矩形内 → 直接命中；
    /// ② 否则 (X,Y,Z) 落在 SystemFunctionControllerEditMode 的 AreaChecker 粗包围盒内 → 命中；
    /// 地面建筑室内（数探事务所）map_ids 为空，只走触发盒 + 图面占用掩码；同室内多层优先 default 层，界面可手动切层。
    /// </summary>
    public sealed class SilverIndoorMeta
    {
        public const string FileName = "indoor_meta.json";
        public const string LegacyFileName = "sewer_meta.json";

        public string MapDirectory { get; private init; } = "";
        public IReadOnlyList<SilverIndoorFloor> Floors { get; private init; } = Array.Empty<SilverIndoorFloor>();

        public static SilverIndoorMeta LoadDefault() => Load(SilverMapMeta.ResolveDefaultDirectory());

        /// <summary>加载 indoor_meta.json（兼容旧 sewer_meta.json）；缺失文件返回 null（不阻断地表地图）。</summary>
        public static SilverIndoorMeta? TryLoadDefault()
        {
            string dir = SilverMapMeta.ResolveDefaultDirectory();
            string path = Path.Combine(dir, FileName);
            if (!File.Exists(path) && !File.Exists(Path.Combine(dir, LegacyFileName))) return null;
            return Load(dir);
        }

        public static SilverIndoorMeta Load(string mapDirectory)
        {
            if (string.IsNullOrWhiteSpace(mapDirectory))
                throw new ArgumentException("地图目录为空", nameof(mapDirectory));

            string metaPath = Path.Combine(mapDirectory, FileName);
            if (!File.Exists(metaPath)) metaPath = Path.Combine(mapDirectory, LegacyFileName);
            if (!File.Exists(metaPath))
                throw new FileNotFoundException($"找不到室内楼层映射文件：{Path.Combine(mapDirectory, FileName)}", metaPath);

            using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
            var root = doc.RootElement;
            var floors = new List<SilverIndoorFloor>();

            if (root.TryGetProperty("floors", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in arr.EnumerateArray())
                {
                    var centerEl = e.TryGetProperty("center_world", out var c) && c.ValueKind == JsonValueKind.Object ? c : default;
                    var canvasEl = e.TryGetProperty("canvas", out var cv) && cv.ValueKind == JsonValueKind.Object ? cv : default;
                    var gridEl = e.TryGetProperty("grid", out var g) && g.ValueKind == JsonValueKind.Object ? g : default;

                    double canvasW = GetDouble(canvasEl, "width", 0);
                    double canvasH = GetDouble(canvasEl, "height", 0);
                    double rate = GetDouble(e, "pixel_size_rate_cm", 0);
                    if (canvasW <= 0 || canvasH <= 0 || rate <= 0)
                        throw new InvalidDataException($"室内楼层配置画布/比例非法：floor={GetInt(e, "floor_id", 0)}");

                    var mapIds = new List<ulong>();
                    if (e.TryGetProperty("map_ids", out var mids) && mids.ValueKind == JsonValueKind.Array)
                        foreach (var m in mids.EnumerateArray())
                            if (m.ValueKind == JsonValueKind.Number) mapIds.Add(m.GetUInt64());

                    var triggerBoxes = new List<SilverIndoorTriggerBox>();
                    if (e.TryGetProperty("trigger_boxes", out var tbs) && tbs.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var boxEl in tbs.EnumerateArray())
                        {
                            if (boxEl.ValueKind != JsonValueKind.Array) continue;
                            var vals = new List<double>(6);
                            foreach (var v in boxEl.EnumerateArray())
                                if (v.ValueKind == JsonValueKind.Number) vals.Add(v.GetDouble());
                            if (vals.Count < 6) continue;
                            triggerBoxes.Add(new SilverIndoorTriggerBox
                            {
                                MinX = vals[0], MinY = vals[1], MinZ = vals[2],
                                MaxX = vals[3], MaxY = vals[4], MaxZ = vals[5],
                            });
                        }
                    }

                    var tileIds = new List<IReadOnlyList<int>>();
                    if (e.TryGetProperty("tile_ids", out var tids) && tids.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var rowEl in tids.EnumerateArray())
                        {
                            var row = new List<int>();
                            if (rowEl.ValueKind == JsonValueKind.Array)
                                foreach (var v in rowEl.EnumerateArray())
                                    row.Add(v.ValueKind == JsonValueKind.Number ? v.GetInt32() : -1);
                            tileIds.Add(row);
                        }
                    }

                    string tilesDir = GetString(e, "tiles_dir", "");
                    string thumbnail = GetString(e, "thumbnail", "");
                    bool requireFootprint = GetBool(e, "require_footprint", false);
                    byte[]? footprintMask = null;
                    int footprintW = (int)Math.Round(canvasW);
                    int footprintH = (int)Math.Round(canvasH);
                    if (requireFootprint)
                    {
                        string maskRel = GetString(e, "footprint_mask", "");
                        string maskPath = string.IsNullOrEmpty(maskRel) ? "" : Path.Combine(mapDirectory, maskRel);
                        if (string.IsNullOrEmpty(maskPath) || !File.Exists(maskPath))
                            throw new FileNotFoundException($"找不到图面占用掩码：{maskPath}", maskPath);
                        footprintMask = File.ReadAllBytes(maskPath);
                        if (footprintMask.Length != footprintW * footprintH)
                            throw new InvalidDataException($"图面占用掩码尺寸不符：{maskPath} len={footprintMask.Length} expect={footprintW * footprintH}");
                    }
                    floors.Add(new SilverIndoorFloor
                    {
                        IndoorId = GetInt(e, "indoor_id", 0),
                        FloorId = GetInt(e, "floor_id", 0),
                        Category = GetString(e, "category", "sewer"),
                        IndoorName = GetString(e, "indoor_name", ""),
                        FloorName = GetString(e, "floor_name", ""),
                        Area = GetString(e, "area", ""),
                        DisplayName = GetString(e, "display_name", ""),
                        NameId = GetInt(e, "name_id", 0),
                        FloorNum = GetInt(e, "floor_num", 0),
                        MapIds = mapIds,
                        TriggerBoxes = triggerBoxes,
                        RequireFootprint = requireFootprint,
                        FootprintWidth = footprintW,
                        FootprintHeight = footprintH,
                        FootprintMask = footprintMask,
                        CenterWorld = new SilverMapWorldPoint
                        {
                            X = GetDouble(centerEl, "x", 0),
                            Y = GetDouble(centerEl, "y", 0),
                        },
                        PixelSizeRateCm = rate,
                        CanvasWidth = canvasW,
                        CanvasHeight = canvasH,
                        TileSize = GetInt(e, "tile_size", 1024),
                        GridCols = GetInt(gridEl, "cols", 1),
                        GridRows = GetInt(gridEl, "rows", 1),
                        TileIds = tileIds,
                        TileDirectory = string.IsNullOrEmpty(tilesDir) ? mapDirectory : Path.Combine(mapDirectory, tilesDir),
                        ThumbnailPath = string.IsNullOrEmpty(thumbnail) ? "" : Path.Combine(mapDirectory, thumbnail),
                        IsDefault = e.TryGetProperty("default", out var def) && def.ValueKind == JsonValueKind.True,
                    });
                }
            }

            return new SilverIndoorMeta { MapDirectory = mapDirectory, Floors = floors };
        }

        /// <summary>
        /// 两层判定当前楼层：
        /// ① UDP MapId ∈ floor.map_ids（仅下水道世界 103~106）且 XY 在楼层图矩形内 → 直接命中；
        /// ② 否则 (X,Y,Z) 落在 floor.trigger_boxes 任一官方 AreaChecker 粗包围盒内；地面室内还要求图面占用掩码命中 → 命中
        /// （覆盖地下/地面室内但 UDP 仍报地表子区域 MapID 的帧）。同室内多层优先返回 default 层。
        /// </summary>
        public SilverIndoorFloor? FindFloor(ulong mapId, double worldX, double worldY, double worldZ)
        {
            SilverIndoorFloor? byIdFallback = null;
            for (int i = 0; i < Floors.Count; i++)
            {
                var f = Floors[i];
                if (!f.MatchesMapId(mapId) || !f.ContainsWorld(worldX, worldY)) continue;
                if (f.IsDefault) return f;
                byIdFallback ??= f;
            }
            if (byIdFallback != null) return byIdFallback;

            SilverIndoorFloor? triggerFallback = null;
            for (int i = 0; i < Floors.Count; i++)
            {
                var f = Floors[i];
                if (!f.ContainsTrigger(worldX, worldY, worldZ)) continue;
                if (f.RequireFootprint && !f.ContainsFootprint(worldX, worldY)) continue;
                if (f.IsDefault) return f;
                triggerFallback ??= f;
            }
            return triggerFallback;
        }

        /// <summary>取同一室内（IndoorID）的全部楼层，供多层手动切层。</summary>
        public IReadOnlyList<SilverIndoorFloor> FloorsOfIndoor(int indoorId)
        {
            var list = new List<SilverIndoorFloor>();
            for (int i = 0; i < Floors.Count; i++)
                if (Floors[i].IndoorId == indoorId) list.Add(Floors[i]);
            return list;
        }

        private static double GetDouble(JsonElement e, string name, double fallback)
            => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : fallback;

        private static int GetInt(JsonElement e, string name, int fallback)
            => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : fallback;

        private static string GetString(JsonElement e, string name, string fallback)
            => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? fallback) : fallback;

        private static bool GetBool(JsonElement e, string name, bool fallback)
            => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
                ? v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.False ? false : fallback)
                : fallback;
    }
}