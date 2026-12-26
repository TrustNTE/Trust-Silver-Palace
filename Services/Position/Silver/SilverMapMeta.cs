using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace TrustSP.Services.Position.Silver
{
    /// <summary>地图网格信息（对应 map_meta.json 的 grid）。</summary>
    public sealed class SilverMapGrid
    {
        public int Cols { get; init; }
        public int Rows { get; init; }
        public int SheetRows { get; init; }
        public int SheetCols { get; init; }
        public int LogicRowOffset { get; init; }
        public int LogicColOffset { get; init; }
    }

    /// <summary>画布像素尺寸（对应 map_meta.json 的 canvas）。</summary>
    public sealed class SilverMapSize
    {
        public double Width { get; init; }
        public double Height { get; init; }
    }

    /// <summary>世界坐标点（单位 cm，与 CS_LocationSync 的 X/Y/Z 一致）。</summary>
    public sealed class SilverMapWorldPoint
    {
        public double X { get; init; }
        public double Y { get; init; }
        public double Z { get; init; }
    }

    /// <summary>子区域（C_MapRegionInfo_SP / C_SubRegionData）：UDP 的 map_id 即 SubRegionID，Name 为官方中文名。</summary>
    public sealed class SilverMapSubRegion
    {
        public ulong Id { get; init; }
        public string Name { get; init; } = "";
        public uint UnlockChannel { get; init; }
        public IReadOnlyList<int> Tiles { get; init; } = Array.Empty<int>();
        public IReadOnlyList<int> ExtraTiles { get; init; } = Array.Empty<int>();
        /// <summary>瓦片包围盒：minX, minY, maxX, maxY（6144×4096 全图像素）。</summary>
        public IReadOnlyList<double> BoxPx { get; init; } = Array.Empty<double>();
    }

    /// <summary>地标（C_MapLandmark）：世界坐标 + 换算后的全图像素，用作坐标校验/地标展示。</summary>
    public sealed class SilverMapLandmark
    {
        public int Id { get; init; }
        public ulong MapId { get; init; }
        public int TagType { get; init; }
        public SilverMapWorldPoint World { get; init; } = new();
        public double Px { get; init; }
        public double Py { get; init; }
    }

    /// <summary>
    /// 白银之城主城大地图元数据（Assets\SilverMaps\map_meta.json）：
    ///   - 世界坐标 ↔ 全图像素 ↔ 瓦片格（6×4 张 1024²，画布 6144×4096）
    ///   - 子区域（UDP map_id）→ 瓦片集合/像素框
    ///   - 地标世界坐标（校验样本）
    /// 纯数据 + 纯函数，不依赖 WPF，供定位地图 VM 与离线自检复用。
    ///
    /// 换算公式（Y 同向、无翻转）：
    ///   px = CanvasWidth/2  + (x - CenterWorld.X) / PixelSizeRateCm
    ///   py = CanvasHeight/2 + (y - CenterWorld.Y) / PixelSizeRateCm
    /// </summary>
    public sealed class SilverMapMeta
    {
        public const string DefaultRelativeDir = @"Assets\SilverMaps";
        public const string MetaFileName = "map_meta.json";

        public string MapDirectory { get; private init; } = "";
        public int TileSize { get; private init; } = 1024;
        public SilverMapGrid Grid { get; private init; } = new();
        public SilverMapSize Canvas { get; private init; } = new();
        public double PixelSizeRateCm { get; private init; } = 39.0625;
        public SilverMapWorldPoint CenterWorld { get; private init; } = new();
        public SilverMapWorldPoint OriginWorld { get; private init; } = new();

        /// <summary>瓦片目录（相对 MapDirectory）。</summary>
        public string TilesDir { get; private init; } = "";
        /// <summary>缩略图/整图相对路径（相对 MapDirectory）。</summary>
        public string ThumbnailRelative { get; private init; } = "";
        /// <summary>tiles.sheet[row][col] = 官方 TileID（SP_WP_<TileID>）。</summary>
        public IReadOnlyList<IReadOnlyList<int>> TileIdSheet { get; private init; } = Array.Empty<IReadOnlyList<int>>();
        public IReadOnlyList<SilverMapSubRegion> Subregions { get; private init; } = Array.Empty<SilverMapSubRegion>();
        public IReadOnlyList<SilverMapLandmark> Landmarks { get; private init; } = Array.Empty<SilverMapLandmark>();

        public string TileDirectory => string.IsNullOrEmpty(TilesDir) ? MapDirectory : Path.Combine(MapDirectory, TilesDir);
        public string ThumbnailPath => string.IsNullOrEmpty(ThumbnailRelative) ? "" : Path.Combine(MapDirectory, ThumbnailRelative);

        /// <summary>默认路径：<BaseDirectory>\Assets\SilverMaps。</summary>
        public static string ResolveDefaultDirectory()
            => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, DefaultRelativeDir);

        /// <summary>从默认 Assets\SilverMaps 加载 map_meta.json。</summary>
        public static SilverMapMeta LoadDefault() => Load(ResolveDefaultDirectory());

        /// <summary>从指定地图目录加载 map_meta.json；文件缺失或字段非法时抛出异常，由调用方提示。</summary>
        public static SilverMapMeta Load(string mapDirectory)
        {
            if (string.IsNullOrWhiteSpace(mapDirectory))
                throw new ArgumentException("地图目录为空", nameof(mapDirectory));

            string metaPath = Path.Combine(mapDirectory, MetaFileName);
            if (!File.Exists(metaPath))
                throw new FileNotFoundException($"找不到地图映射文件：{metaPath}", metaPath);

            using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
            var root = doc.RootElement;

            var gridEl = GetObject(root, "grid");
            var canvasEl = GetObject(root, "canvas");
            var centerEl = GetObject(root, "center_world");
            var originEl = TryGetObject(root, "origin_world");
            var tilesEl = TryGetObject(root, "tiles");

            var grid = new SilverMapGrid
            {
                Cols = GetInt(gridEl, "cols", 6),
                Rows = GetInt(gridEl, "rows", 4),
                SheetRows = GetInt(gridEl, "sheet_rows", 8),
                SheetCols = GetInt(gridEl, "sheet_cols", 10),
                LogicRowOffset = GetInt(gridEl, "logic_row_offset", 2),
                LogicColOffset = GetInt(gridEl, "logic_col_offset", 2),
            };
            var canvas = new SilverMapSize
            {
                Width = GetDouble(canvasEl, "width", 6144),
                Height = GetDouble(canvasEl, "height", 4096),
            };
            if (grid.Cols <= 0 || grid.Rows <= 0 || canvas.Width <= 0 || canvas.Height <= 0)
                throw new InvalidDataException($"map_meta.json 网格/画布参数非法：cols={grid.Cols} rows={grid.Rows} canvas={canvas.Width}x{canvas.Height}");

            double rate = GetDouble(root, "pixel_size_rate_cm", 0);
            if (rate <= 0) throw new InvalidDataException("map_meta.json 缺少有效的 pixel_size_rate_cm");
            int tileSize = GetInt(root, "tile_size", 1024);
            if (tileSize <= 0) throw new InvalidDataException("map_meta.json 缺少有效的 tile_size");

            var sheet = new List<IReadOnlyList<int>>();
            if (tilesEl.HasValue && tilesEl.Value.TryGetProperty("sheet", out var sheetEl) && sheetEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var rowEl in sheetEl.EnumerateArray())
                {
                    var row = new List<int>();
                    if (rowEl.ValueKind == JsonValueKind.Array)
                        foreach (var v in rowEl.EnumerateArray())
                            if (v.ValueKind == JsonValueKind.Number) row.Add(v.GetInt32());
                    sheet.Add(row);
                }
            }

            var subregions = new List<SilverMapSubRegion>();
            if (root.TryGetProperty("subregions", out var srEl) && srEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in srEl.EnumerateArray())
                {
                    subregions.Add(new SilverMapSubRegion
                    {
                        Id = GetULong(e, "id", 0),
                        Name = GetString(e, "name", ""),
                        UnlockChannel = (uint)GetInt(e, "unlock_channel", 0),
                        Tiles = ReadIntArray(e, "tiles"),
                        ExtraTiles = ReadIntArray(e, "extra_tiles"),
                        BoxPx = ReadDoubleArray(e, "box_px"),
                    });
                }
            }

            var landmarks = new List<SilverMapLandmark>();
            if (root.TryGetProperty("landmarks", out var lmEl) && lmEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in lmEl.EnumerateArray())
                {
                    var wEl = TryGetObject(e, "world");
                    landmarks.Add(new SilverMapLandmark
                    {
                        Id = GetInt(e, "id", 0),
                        MapId = GetULong(e, "map_id", 0),
                        TagType = GetInt(e, "tag_type", 0),
                        World = new SilverMapWorldPoint
                        {
                            X = wEl.HasValue ? GetDouble(wEl.Value, "x", 0) : 0,
                            Y = wEl.HasValue ? GetDouble(wEl.Value, "y", 0) : 0,
                            Z = wEl.HasValue ? GetDouble(wEl.Value, "z", 0) : 0,
                        },
                        Px = GetDouble(e, "px", 0),
                        Py = GetDouble(e, "py", 0),
                    });
                }
            }

            return new SilverMapMeta
            {
                MapDirectory = mapDirectory,
                TileSize = tileSize,
                Grid = grid,
                Canvas = canvas,
                PixelSizeRateCm = rate,
                CenterWorld = new SilverMapWorldPoint
                {
                    X = GetDouble(centerEl, "x", 0),
                    Y = GetDouble(centerEl, "y", 0),
                    Z = GetDouble(centerEl, "z", 0),
                },
                OriginWorld = originEl.HasValue
                    ? new SilverMapWorldPoint
                    {
                        X = GetDouble(originEl.Value, "x", 0),
                        Y = GetDouble(originEl.Value, "y", 0),
                        Z = 0,
                    }
                    : new SilverMapWorldPoint
                    {
                        X = GetDouble(centerEl, "x", 0) - canvas.Width / 2 * rate,
                        Y = GetDouble(centerEl, "y", 0) - canvas.Height / 2 * rate,
                        Z = 0,
                    },
                TilesDir = tilesEl.HasValue ? GetString(tilesEl.Value, "dir", "") : "",
                ThumbnailRelative = GetString(root, "thumbnail", ""),
                TileIdSheet = sheet,
                Subregions = subregions,
                Landmarks = landmarks,
            };
        }

        // ───────────────────────── 坐标换算（纯函数） ─────────────────────────

        /// <summary>世界坐标（cm）→ 全图像素（6144×4096，Y 同向不翻转）。</summary>
        public (double Px, double Py) WorldToPixel(double worldX, double worldY)
        {
            double px = Canvas.Width / 2.0 + (worldX - CenterWorld.X) / PixelSizeRateCm;
            double py = Canvas.Height / 2.0 + (worldY - CenterWorld.Y) / PixelSizeRateCm;
            return (px, py);
        }

        /// <summary>全图像素 → 世界坐标（cm）。</summary>
        public (double X, double Y) PixelToWorld(double px, double py)
        {
            double x = CenterWorld.X + (px - Canvas.Width / 2.0) * PixelSizeRateCm;
            double y = CenterWorld.Y + (py - Canvas.Height / 2.0) * PixelSizeRateCm;
            return (x, y);
        }

        /// <summary>全图像素 → 瓦片格（col, row，均从 0 起算，已夹紧到网格内）+ 瓦片内偏移。</summary>
        public (int Col, int Row, double LocalX, double LocalY) PixelToTile(double px, double py)
        {
            int col = (int)Math.Floor(px / TileSize);
            int row = (int)Math.Floor(py / TileSize);
            col = Math.Clamp(col, 0, Math.Max(0, Grid.Cols - 1));
            row = Math.Clamp(row, 0, Math.Max(0, Grid.Rows - 1));
            return (col, row, px - col * TileSize, py - row * TileSize);
        }

        /// <summary>像素是否落在大地图画布范围内。</summary>
        public bool Contains(double px, double py)
            => px >= 0 && px <= Canvas.Width && py >= 0 && py <= Canvas.Height;

        /// <summary>(col,row) → 官方 TileID（SP_WP_xxxx）；sheet 缺失时按 1000 + row*20 + col 兜底。</summary>
        public int TileIdAt(int col, int row)
        {
            if (row >= 0 && row < TileIdSheet.Count && col >= 0 && col < TileIdSheet[row].Count)
                return TileIdSheet[row][col];
            return 1000 + row * 20 + col;
        }

        /// <summary>按 UDP map_id（SubRegionID）查找子区域；未收录返回 null。</summary>
        public SilverMapSubRegion? FindSubregion(ulong mapId)
        {
            for (int i = 0; i < Subregions.Count; i++)
                if (Subregions[i].Id == mapId) return Subregions[i];
            return null;
        }

        // ───────────────────────── JSON 读取辅助 ─────────────────────────

        private static JsonElement GetObject(JsonElement parent, string name)
            => parent.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object
                ? v
                : throw new InvalidDataException($"map_meta.json 缺少对象字段：{name}");

        private static JsonElement? TryGetObject(JsonElement parent, string name)
            => parent.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v : null;

        private static double GetDouble(JsonElement e, string name, double fallback)
            => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : fallback;

        private static int GetInt(JsonElement e, string name, int fallback)
            => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : fallback;

        private static ulong GetULong(JsonElement e, string name, ulong fallback)
            => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetUInt64() : fallback;

        private static string GetString(JsonElement e, string name, string fallback)
            => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? fallback) : fallback;

        private static IReadOnlyList<int> ReadIntArray(JsonElement parent, string name)
        {
            if (!parent.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array)
                return Array.Empty<int>();
            var list = new List<int>();
            foreach (var v in arr.EnumerateArray())
                if (v.ValueKind == JsonValueKind.Number) list.Add(v.GetInt32());
            return list;
        }

        private static IReadOnlyList<double> ReadDoubleArray(JsonElement parent, string name)
        {
            if (!parent.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array)
                return Array.Empty<double>();
            var list = new List<double>();
            foreach (var v in arr.EnumerateArray())
                if (v.ValueKind == JsonValueKind.Number) list.Add(v.GetDouble());
            return list;
        }
    }
}