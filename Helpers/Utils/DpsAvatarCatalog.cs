using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace TrustSP.Helpers.Utils
{
    /// <summary>
    /// DPS 角色头像目录:char_id → 头像 png 绝对路径(独立模块,与 CharacterCatalog 解耦)。
    /// 首选数据源:白银之城解包表 Assets\Toolbox\Silver_Dps\characters.csv 的 HeadIcon 列
    ///   → Assets\GameResources\characters\{HeadIcon}.png。解包表直接给出头像文件名，避免按 charId 拼文件名
    ///   的猜测（如 1001 对应 icon_character_head_1001，15011 有独立图标）。
    /// 兜底数据源:Assets\AvatarDataTable\AvatarDataTable.json(游戏本体拆包头像表)。
    /// 键=纯数字 char_id(角色头像);Fashion_/Like_/1/2(时装/羁遇/默认头像)自动排除。
    /// AssetPathName 尾段 player_XXX_256_1 ↔ 256 目录 player_XXX_256.png(先原名,再去 _1 兜底)。
    /// 查不到返回 null,调用方用属性色首字圆环兜底。
    /// </summary>
    public static class DpsAvatarCatalog
    {
        private static readonly Lazy<Dictionary<string, string>> Map = new(Load);

        /// <summary>解析角色头像绝对路径;无表/无文件/非角色 ID 返回 null。</summary>
        public static string? Resolve(uint charId)
        {
            // ⓪ 白银之城头像优先：Toolbox\Silver_Dps\characters.csv 的 HeadIcon 列 → GameResources\characters\{HeadIcon}.png
            //    旧 NTE 的 AvatarDataTable / Nte_Dps 已从源码 Assets 删除，这一步让白银 DPS 头像不再依赖残留文件
            try
            {
                var icon = TrustSP.Services.Dps.Silver.SilverNameTable.Default.HeadIconOf((int)charId);
                if (!string.IsNullOrEmpty(icon))
                {
                    var silverPath = Path.Combine(AppContext.BaseDirectory,
                        "Assets", "GameResources", "characters", icon + ".png");
                    if (File.Exists(silverPath)) return silverPath;
                }
            }
            catch { /* 白银表不可用时继续走旧链路兜底 */ }

            // ① 再查 AvatarDataTable.json 映射（player_XXX_256 系列）
            if (Map.Value.TryGetValue(charId.ToString(), out var p)) return p;

            // ①-b 按 charId 直查（如 1033 → player_1033_256.png，用户修正版头像）。
            //     仅当文件名恰好等于 charId 时命中；其它角色素材号是三位数(003/...)，不受影响。
            foreach (var size in new[] { "256", "200", "100" })
            {
                var direct = Path.Combine(AppContext.BaseDirectory,
                    "Assets", "AvatarDataTable", size, $"player_{charId}_{size}.png");
                if (File.Exists(direct)) return direct;
            }

            // ② 兜底：Nte_Dps/characters.json 的 avatar 字段（charId → player_XXX.png），
            //    覆盖 AvatarDataTable.json 未收录的 1033/1074/1075/1090 等角色。
            var fromTable = ResolveFromCharacterTable(charId);
            if (fromTable is not null) return fromTable;

            // ③ 最后兜底：Fashion 编号格式（256_Fashion_{charId}_0.png）。
            var baseDir256 = Path.Combine(AppContext.BaseDirectory, "Assets", "AvatarDataTable", "256");
            foreach (var name in new[]
            {
                $"256_Fashion_{charId}_0",
                $"Fashion_{charId}_0",
                $"256_Fashion_{charId}_1",
            })
            {
                var path = Path.Combine(baseDir256, name + ".png");
                if (File.Exists(path)) return path;
            }
            return null;
        }

        /// <summary>从 characters.json 的 avatar 字段解析头像，按 256→200→100 目录序找变体。</summary>
        private static string? ResolveFromCharacterTable(uint charId)
        {
            var jsonPath = Path.Combine(AppContext.BaseDirectory,
                "Assets", "Nte_Dps", "characters.json");
            if (!File.Exists(jsonPath)) return null;

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
                var root = doc.RootElement;
                var ch = root.TryGetProperty("characters", out var c) ? c : root;
                if (!ch.TryGetProperty(charId.ToString(), out var entry)) return null;
                if (!entry.TryGetProperty("avatar", out var av)) return null;
                var avatar = av.GetString();
                if (string.IsNullOrEmpty(avatar)) return null;

                var stem = Path.GetFileNameWithoutExtension(avatar);
                foreach (var candidate in NameVariants(stem))
                    foreach (var size in new[] { "256", "200", "100" })
                    {
                        var path = Path.Combine(AppContext.BaseDirectory,
                            "Assets", "AvatarDataTable", size, candidate + ".png");
                        if (File.Exists(path)) return path;
                    }
            }
            catch { /* 表损坏静默降级 */ }
            return null;
        }

        private static IEnumerable<string> NameVariants(string stem)
        {
            yield return stem;
            if (stem.EndsWith("_1", StringComparison.Ordinal)) yield return stem[..^2];
            foreach (var suffix in new[] { "_256", "_100" }) yield return stem + suffix;
            foreach (var prefix in new[] { "200_", "256_", "100_" })
                if (stem.StartsWith(prefix, StringComparison.Ordinal))
                    yield return "256_" + stem[prefix.Length..];
        }

        private static Dictionary<string, string> Load()
        {
            var dict = new Dictionary<string, string>();
            try
            {
                var jsonPath = Path.Combine(AppContext.BaseDirectory,
                    "Assets", "AvatarDataTable", "AvatarDataTable.json");
                var pngDir = Path.Combine(AppContext.BaseDirectory,
                    "Assets", "AvatarDataTable", "256");
                if (!File.Exists(jsonPath)) return dict;

                using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
                var rows = doc.RootElement.TryGetProperty("rows", out var rowsEl) ? rowsEl : doc.RootElement;
                foreach (var prop in rows.EnumerateObject())
                {
                    if (!uint.TryParse(prop.Name, out var charId) || charId < 1003)
                        continue; // 排除 Fashion_/Like_ 与默认头像(1/2),角色 ID 均 ≥1003

                    var asset = prop.Value.GetProperty("BigImage")
                                          .GetProperty("AssetPathName").GetString();
                    if (string.IsNullOrEmpty(asset) || asset == "None") continue;

                    // "/Game/UI/UI_Icon/AvatarImage/.../player_kaesi1_256_1.player_kaesi1_256_1" → "player_kaesi1_256_1"
                    var stem = asset.Split('/')[^1].Split('.')[0];
                    foreach (var candidate in new[] { stem, stem.EndsWith("_1") ? stem[..^2] : stem })
                    {
                        var path = Path.Combine(pngDir, candidate + ".png");
                        if (File.Exists(path)) { dict[charId.ToString()] = path; break; }
                    }
                }
            }
            catch { /* 表损坏或缺文件时静默降级为首字圆环兜底 */ }
            return dict;
        }
    }
}
