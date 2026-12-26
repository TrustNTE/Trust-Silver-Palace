using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace TrustSP.Services.Dps.Silver
{
    /// <summary>
    /// 战斗 ID → 中文名 的本地映射表。数据来自解包 CSV（2026-12-20 用户把目录移到 Assets\Toolbox\Silver_Dps）：
    ///   characters.csv → 角色ID,名称 + 附带的 元素 / HeadIcon 列（头像文件名，如 icon_character_head_1001）
    ///   enemies.csv    → 敌人ID,名称（31005 安保部队长、30010 暴力讨债者…）
    ///   skills.csv     → 技能组ID → 技能名（技能配置 id / 1000 即技能组，如 15014101 → 15014 灰姑娘·热接触）
    /// 表缺失时全部退化为 "角色{id}" 之类的占位名，不影响 DPS 数值统计。
    /// 为什么顺带读 元素 / HeadIcon：白银角色的属性名（重力/辐射/燃烧…）与头像文件本来就在这张表里，
    /// 直接读取可以让面板不依赖已从源码删除的 NTE 旧表（Nte_Dps / AvatarDataTable），也不会因 charId 与文件名
    /// 不一致（如 1001 与 icon_character_head_1001）猜错头像。
    /// </summary>
    public sealed class SilverNameTable
    {
        private readonly Dictionary<int, string> _characters = new();
        private readonly Dictionary<int, string> _enemies = new();
        private readonly Dictionary<int, string> _skills = new();
        private readonly Dictionary<int, string> _elements = new();
        private readonly Dictionary<int, string> _headIcons = new();

        public bool Loaded { get; private set; }

        /// <summary>全局共享实例（懒加载一次）：给 DPS 面板解析头像/属性用，避免每次刷新都重读 CSV。</summary>
        public static SilverNameTable Default { get; } = LoadDefault();

        public static SilverNameTable LoadDefault()
        {
            string dir = Path.Combine(AppContext.BaseDirectory, "Assets", "Toolbox", "Silver_Dps");
            return LoadFromDirectory(dir);
        }

        public static SilverNameTable LoadFromDirectory(string dir)
        {
            var t = new SilverNameTable();
            try
            {
                t.LoadCharacterFile(Path.Combine(dir, "characters.csv"));
                t.LoadEnemyFile(Path.Combine(dir, "enemies.csv"));
                t.LoadSkillFile(Path.Combine(dir, "skills.csv"));
                t.Loaded = t._characters.Count > 0 || t._enemies.Count > 0;
            }
            catch { /* 表不可用时退化为占位名 */ }
            return t;
        }

        public string CharacterName(int id) => _characters.TryGetValue(id, out var n) ? n : $"角色{id}";

        public bool IsKnownCharacter(int id) => _characters.ContainsKey(id);
        public bool IsKnownEnemy(int id) => _enemies.ContainsKey(id);

        /// <summary>敌人判定：优先敌人表；两表都没收录时按 id 段（≥30000 视为敌方配置）兜底。</summary>
        public bool IsEnemy(int id)
        {
            if (_characters.ContainsKey(id)) return false;
            if (_enemies.ContainsKey(id)) return true;
            return id >= 30000;
        }

        public string EnemyName(int id) => _enemies.TryGetValue(id, out var n) ? n : $"敌人{id}";

        /// <summary>白银角色属性名（如 重力/辐射/燃烧/电激/凝结/纯化/腐化）；未收录返回 null，由调用方兜底。</summary>
        public string? ElementOf(int id) => _elements.TryGetValue(id, out var v) ? v : null;

        /// <summary>白银角色头像文件名（不含扩展名，如 icon_character_head_1001）；未收录返回 null。</summary>
        public string? HeadIconOf(int id) => _headIcons.TryGetValue(id, out var v) ? v : null;

        /// <summary>技能名：skill_id / 1000 = 技能组ID（解包表约定），查不到返回 "技能{id}"。</summary>
        public string SkillName(int skillId)
        {
            if (skillId <= 0) return "";
            int group = skillId / 1000;
            return _skills.TryGetValue(group, out var n) ? n : $"技能{skillId}";
        }

        private void LoadCharacterFile(string path)
        {
            if (!File.Exists(path)) return;
            var rows = ReadCsv(File.ReadAllText(path, Encoding.UTF8));
            if (rows.Count < 2) return;
            var header = rows[0];
            int idCol = IndexOfColumn(header, "角色ID");
            int nameCol = IndexOfColumn(header, "名称");
            if (idCol < 0 || nameCol < 0) return;
            // 元素 / HeadIcon 是可选列：老版本 CSV 没有这两列时返回 -1，只影响属性与头像显示，不影响名字
            int elemCol = IndexOfColumn(header, "元素");
            int iconCol = IndexOfColumn(header, "HeadIcon");
            for (int i = 1; i < rows.Count; i++)
            {
                var r = rows[i];
                if (r.Count <= Math.Max(idCol, nameCol)) continue;
                if (!int.TryParse(r[idCol].Trim(), out int id)) continue;
                string name = r[nameCol].Trim();
                if (name.Length == 0) continue;
                _characters.TryAdd(id, name);
                if (elemCol >= 0 && r.Count > elemCol)
                {
                    string elem = r[elemCol].Trim();
                    if (elem.Length > 0) _elements.TryAdd(id, elem);
                }
                if (iconCol >= 0 && r.Count > iconCol)
                {
                    string icon = r[iconCol].Trim();
                    if (icon.Length > 0) _headIcons.TryAdd(id, icon);
                }
            }
        }

        private void LoadEnemyFile(string path)
        {
            if (!File.Exists(path)) return;
            var rows = ReadCsv(File.ReadAllText(path, Encoding.UTF8));
            if (rows.Count < 2) return;
            int idCol = IndexOfColumn(rows[0], "敌人ID");
            int nameCol = IndexOfColumn(rows[0], "名称");
            if (idCol < 0 || nameCol < 0) return;
            for (int i = 1; i < rows.Count; i++)
            {
                var r = rows[i];
                if (r.Count <= Math.Max(idCol, nameCol)) continue;
                if (!int.TryParse(r[idCol].Trim(), out int id)) continue;
                string name = r[nameCol].Trim();
                if (name.Length == 0) continue;
                _enemies.TryAdd(id, name);
            }
        }

        private void LoadSkillFile(string path)
        {
            if (!File.Exists(path)) return;
            var rows = ReadCsv(File.ReadAllText(path, Encoding.UTF8));
            if (rows.Count < 2) return;
            int groupCol = IndexOfColumn(rows[0], "技能组ID");
            int nameCol = IndexOfColumn(rows[0], "技能名");
            if (groupCol < 0 || nameCol < 0) return;
            for (int i = 1; i < rows.Count; i++)
            {
                var r = rows[i];
                if (r.Count <= Math.Max(groupCol, nameCol)) continue;
                if (!int.TryParse(r[groupCol].Trim(), out int gid)) continue;
                string name = r[nameCol].Trim();
                if (name.Length == 0) continue;
                _skills.TryAdd(gid, name);
            }
        }

        private static int IndexOfColumn(List<string> header, string name)
        {
            for (int i = 0; i < header.Count; i++)
                if (header[i].Trim().Trim('\uFEFF').Equals(name, StringComparison.Ordinal)) return i;
            return -1;
        }

        /// <summary>最小 CSV 解析：支持引号包裹、引号转义、字段内换行（敌人总表描述字段含多行文本）。</summary>
        internal static List<List<string>> ReadCsv(string text)
        {
            var rows = new List<List<string>>();
            var row = new List<string>();
            var cell = new StringBuilder();
            bool inQuotes = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (inQuotes)
                {
                    if (c == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                        else inQuotes = false;
                    }
                    else cell.Append(c);
                }
                else
                {
                    if (c == '"') inQuotes = true;
                    else if (c == ',') { row.Add(cell.ToString()); cell.Clear(); }
                    else if (c == '\r') { }
                    else if (c == '\n')
                    {
                        row.Add(cell.ToString()); cell.Clear();
                        if (row.Count > 1 || row[0].Length > 0) rows.Add(row);
                        row = new List<string>();
                    }
                    else cell.Append(c);
                }
            }
            if (cell.Length > 0 || row.Count > 0)
            {
                row.Add(cell.ToString());
                if (row.Count > 1 || row[0].Length > 0) rows.Add(row);
            }
            return rows;
        }
    }
}