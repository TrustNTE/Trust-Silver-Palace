using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using TrustSP.Services.Net;

namespace TrustSP.Services.Dps.Silver
{
    public sealed class SilverDpsSkillEntry
    {
        public string Key { get; init; } = "";
        public string Name { get; set; } = "";
        public ulong Damage { get; set; }
        public int Hits { get; set; }
    }

    public sealed class SilverDpsCharacterEntry
    {
        public int CharacterId { get; init; }
        public string Name { get; set; } = "";
        public bool IsEnemy { get; init; }
        public ulong Damage { get; set; }
        public int Hits { get; set; }
        public int SkillCasts { get; set; }
        /// <summary>伤害占比（玩家侧 = 该角色 / 玩家总伤害；敌人侧 = 该敌人 / 敌方总伤害）。</summary>
        public double Share { get; set; }
        public List<SilverDpsSkillEntry> Skills { get; init; } = new();
    }

    /// <summary>一场战斗的 DPS 快照（不可变；由 <see cref="SilverDpsEngine.Snapshot"/> 生成）。</summary>
    public sealed class SilverDpsSnapshot
    {
        public ulong BattleUid { get; init; }
        public int SegmentCount { get; init; }
        public int EventCount { get; init; }
        public uint StartFrame { get; init; }
        public uint EndFrame { get; init; }
        public long FirstTsMs { get; init; }
        public long LastTsMs { get; init; }
        public ulong TotalPlayerDamage { get; init; }
        public ulong TotalEnemyDamage { get; init; }
        public bool BattleEnded { get; init; }
        public int Deaths { get; init; }
        public int ParrySuccess { get; init; }
        public int ElementReactions { get; init; }
        public IReadOnlyList<SilverDpsCharacterEntry> Players { get; init; } = Array.Empty<SilverDpsCharacterEntry>();
        public IReadOnlyList<SilverDpsCharacterEntry> Enemies { get; init; } = Array.Empty<SilverDpsCharacterEntry>();

        public double DurationSeconds => LastTsMs > FirstTsMs ? (LastTsMs - FirstTsMs) / 1000.0 : 0;
        public double PlayerDps => DurationSeconds > 0 ? TotalPlayerDamage / DurationSeconds : 0;
        public double EnemyDps => DurationSeconds > 0 ? TotalEnemyDamage / DurationSeconds : 0;

        /// <summary>生成人可读的战斗统计文本（数值为协议原始万分比单位）。</summary>
        public string Format()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"battle_uid={BattleUid}  段={SegmentCount}  事件={EventCount}  帧={StartFrame}~{EndFrame}  时长={DurationSeconds:F1}s  结束={BattleEnded}");
            sb.AppendLine($"玩家总伤害={TotalPlayerDamage:N0}  DPS={PlayerDps:N0}   敌方总伤害={TotalEnemyDamage:N0}  死亡={Deaths}");
            sb.AppendLine("— 玩家角色 —");
            foreach (var p in Players)
                sb.AppendLine($"  {p.CharacterId} {p.Name}  {p.Damage:N0}  {p.Share * 100:F2}%  命中{p.Hits}  施法{p.SkillCasts}");
            sb.AppendLine("— 敌方 —");
            foreach (var e in Enemies)
                sb.AppendLine($"  {e.CharacterId} {e.Name}  {e.Damage:N0}  {e.Share * 100:F2}%  命中{e.Hits}");
            return sb.ToString();
        }
    }

    /// <summary>
    /// 白银之城 DPS 引擎：消费 <c>CS_Battle_Log_Report(23800)</c> 明文 body，按角色/技能聚合伤害。
    /// 结构对齐 TrustNTE 的 Dps 服务范式（抓包 Hub → 协议解码 → 引擎聚合 → 快照给 UI）。
    ///
    /// 关键设计：
    ///   • 战斗日志是分段上报（segment_id 1-based，同一段服务端回执后可能重发），用 (battle_uid, segment_id) 去重；
    ///   • 伤害归因到 attacker 的 character_id（攻击者配置ID，不是 inst_id——同名角色多实例时按角色合并）；
    ///   • 玩家/敌人划分走 <see cref="SilverNameTable"/>（角色总表 vs 敌人总表），表缺失时 ≥30000 视为敌人；
    ///   • 天生可重放：ApplyBody 可以离线喂抓包导出的 body（见 tools 回放测试）。
    /// </summary>
    public sealed class SilverDpsEngine
    {
        private sealed class CharAcc
        {
            public int Id;
            public ulong Damage;
            public int Hits;
            public int SkillCasts;
            public readonly Dictionary<string, SilverDpsSkillEntry> Skills = new();
        }

        private sealed class BattleAcc
        {
            public ulong BattleUid;
            public readonly HashSet<uint> Segments = new();
            public int EventCount;
            public uint StartFrame = uint.MaxValue;
            public uint EndFrame;
            public long FirstTsMs = long.MaxValue;
            public long LastTsMs = long.MinValue;
            public bool Ended;
            public int Deaths, ParrySuccess, ElementReactions;
            public ulong TotalPlayer, TotalEnemy;
            public readonly Dictionary<int, CharAcc> Players = new();
            public readonly Dictionary<int, CharAcc> Enemies = new();
        }

        private readonly object _lock = new();
        private readonly SilverNameTable _names;
        private readonly Dictionary<ulong, BattleAcc> _battles = new();
        private ulong _lastUid;

        public SilverNameTable Names => _names;

        /// <summary>有新的段被合入时触发（参数为受影响战斗的最新快照）。</summary>
        public event Action<SilverDpsSnapshot>? Updated;

        public SilverDpsEngine(SilverNameTable? names = null)
        {
            _names = names ?? SilverNameTable.LoadDefault();
        }

        public bool ProcessMessage(SilverNetMessage msg)
        {
            if (msg.Cmd != SilverCmd.CsBattleLogReport) return false;
            return ApplyBody(msg.Body);
        }

        /// <summary>喂一个 CS_Battle_Log_Report 的 body。返回 true 表示该段是新的并已合入。</summary>
        public bool ApplyBody(ReadOnlySpan<byte> body)
        {
            if (!SilverBattleLogParser.TryParseReport(body, out var report)) return false;
            if (report.BattleUid == 0 || report.SegmentId == 0) return false;

            SilverDpsSnapshot snap;
            lock (_lock)
            {
                if (!_battles.TryGetValue(report.BattleUid, out var acc))
                {
                    acc = new BattleAcc { BattleUid = report.BattleUid };
                    _battles[report.BattleUid] = acc;
                }
                if (!acc.Segments.Add(report.SegmentId)) return false; // 重发段去重

                _lastUid = report.BattleUid;
                acc.EventCount += report.Events.Count;
                if (report.EndFrame > 0)
                {
                    if (acc.StartFrame == uint.MaxValue) acc.StartFrame = report.StartFrame;
                    else acc.StartFrame = Math.Min(acc.StartFrame, report.StartFrame);
                    acc.EndFrame = Math.Max(acc.EndFrame, report.EndFrame);
                }

                foreach (var ev in report.Events) ApplyEvent(acc, ev);
                snap = BuildSnapshot(acc);
            }
            Updated?.Invoke(snap);
            return true;
        }

        private void ApplyEvent(BattleAcc acc, SilverBattleEvent ev)
        {
            if (ev.TsMs > 0)
            {
                if (ev.TsMs < acc.FirstTsMs) acc.FirstTsMs = ev.TsMs;
                if (ev.TsMs > acc.LastTsMs) acc.LastTsMs = ev.TsMs;
            }

            switch (ev.Kind)
            {
                case SilverBattleEventKind.AttackHit:
                    ApplyAttackHit(acc, ev);
                    break;
                case SilverBattleEventKind.SkillCast:
                    // 施法次数双方都统计（敌方也会上报 skill_cast），与协议事件口径一致
                    if (ev.CharacterId != 0)
                    {
                        var castsDict = _names.IsEnemy(ev.CharacterId) ? acc.Enemies : acc.Players;
                        GetChar(castsDict, ev.CharacterId).SkillCasts++;
                    }
                    break;
                case SilverBattleEventKind.PawnDeath:
                    acc.Deaths++;
                    break;
                case SilverBattleEventKind.BattleEnd:
                    acc.Ended = true;
                    break;
                case SilverBattleEventKind.ParrySuccess:
                    acc.ParrySuccess++;
                    break;
                case SilverBattleEventKind.ElementReaction:
                    acc.ElementReactions++;
                    break;
            }
        }

        private void ApplyAttackHit(BattleAcc acc, SilverBattleEvent ev)
        {
            if (ev.CharacterId == 0) return; // 攻击者未知（0=未采集）不参与归因

            bool attackerIsEnemy = _names.IsEnemy(ev.CharacterId);
            var dict = attackerIsEnemy ? acc.Enemies : acc.Players;
            var c = GetChar(dict, ev.CharacterId);
            // 命中次数统计全部 attack_hit 事件（含 0 伤害命中：护盾/控制/免疫等），与协议事件口径一致（整场=498）
            c.Hits++;
            if (ev.DamageValue == 0) return; // 0 伤害只计命中，不参与伤害/技能聚合
            c.Damage += ev.DamageValue;
            if (attackerIsEnemy) acc.TotalEnemy += ev.DamageValue; else acc.TotalPlayer += ev.DamageValue;

            var (key, display, isSkill) = DescribeAttackSource(ev);
            if (!c.Skills.TryGetValue(key, out var sk))
            {
                sk = new SilverDpsSkillEntry { Key = key, Name = display };
                c.Skills[key] = sk;
            }
            sk.Damage += ev.DamageValue;
            sk.Hits++;
        }

        /// <summary>
        /// 把 attack_hit 的来源归类成“技能 / Buff / 词缀 / 召唤物名”。
        /// attack_source_type 取值见 proto：1=SkillAttackTask、2=Buff、3=Affix、4=SkillSummonTask、5=Summon…
        /// 技能类优先用 skill 配置 id 查中文技能名（id/1000 → 技能组）；其余用 attack_source_name 原文。
        /// </summary>
        private (string key, string display, bool isSkill) DescribeAttackSource(SilverBattleEvent ev)
        {
            if (ev.AttackSourceType == 1 && ev.AttackSourceId > 0)
            {
                string n = _names.SkillName(ev.AttackSourceId);
                if (n.StartsWith("技能") && ev.AttackSourceName.Length > 0) n = ev.AttackSourceName;
                return ($"skill:{ev.AttackSourceId}", n, true);
            }
            if (ev.AttackSourceName.Length > 0)
                return ($"name:{ev.AttackSourceName}", ev.AttackSourceName, false);
            if (ev.AttackSourceId > 0)
            {
                string prefix = ev.AttackSourceType switch
                {
                    2 => "buff",
                    3 => "affix",
                    5 or 4 => "summon",
                    _ => $"src{ev.AttackSourceType}",
                };
                return ($"{prefix}:{ev.AttackSourceId}:{ev.AttackSourceSubId}", $"{prefix} {ev.AttackSourceId}", false);
            }
            return ($"type:{ev.AttackSourceType}", $"来源{ev.AttackSourceType}", false);
        }

        private static CharAcc GetChar(Dictionary<int, CharAcc> dict, int id)
        {
            if (!dict.TryGetValue(id, out var c)) { c = new CharAcc { Id = id }; dict[id] = c; }
            return c;
        }

        /// <summary>最近一场战斗的快照（没有则 null）。</summary>
        public SilverDpsSnapshot? Snapshot()
        {
            lock (_lock)
            {
                if (_lastUid == 0 || !_battles.TryGetValue(_lastUid, out var acc)) return null;
                return BuildSnapshot(acc);
            }
        }

        public SilverDpsSnapshot? Snapshot(ulong battleUid)
        {
            lock (_lock)
                return _battles.TryGetValue(battleUid, out var acc) ? BuildSnapshot(acc) : null;
        }

        public void Reset()
        {
            lock (_lock) { _battles.Clear(); _lastUid = 0; }
        }

        private SilverDpsSnapshot BuildSnapshot(BattleAcc acc)
        {
            var players = BuildEntries(acc.Players, acc.TotalPlayer, false);
            var enemies = BuildEntries(acc.Enemies, acc.TotalEnemy, true);
            return new SilverDpsSnapshot
            {
                BattleUid = acc.BattleUid,
                SegmentCount = acc.Segments.Count,
                EventCount = acc.EventCount,
                StartFrame = acc.StartFrame == uint.MaxValue ? 0 : acc.StartFrame,
                EndFrame = acc.EndFrame,
                FirstTsMs = acc.FirstTsMs == long.MaxValue ? 0 : acc.FirstTsMs,
                LastTsMs = acc.LastTsMs == long.MinValue ? 0 : acc.LastTsMs,
                TotalPlayerDamage = acc.TotalPlayer,
                TotalEnemyDamage = acc.TotalEnemy,
                BattleEnded = acc.Ended,
                Deaths = acc.Deaths,
                ParrySuccess = acc.ParrySuccess,
                ElementReactions = acc.ElementReactions,
                Players = players,
                Enemies = enemies,
            };
        }

        private List<SilverDpsCharacterEntry> BuildEntries(Dictionary<int, CharAcc> src, ulong total, bool enemy)
        {
            var list = new List<SilverDpsCharacterEntry>(src.Count);
            foreach (var c in src.Values)
            {
                var skills = c.Skills.Values
                    .OrderByDescending(s => s.Damage)
                    .Select(s => new SilverDpsSkillEntry { Key = s.Key, Name = s.Name, Damage = s.Damage, Hits = s.Hits })
                    .ToList();
                list.Add(new SilverDpsCharacterEntry
                {
                    CharacterId = c.Id,
                    Name = enemy ? _names.EnemyName(c.Id) : _names.CharacterName(c.Id),
                    IsEnemy = enemy,
                    Damage = c.Damage,
                    Hits = c.Hits,
                    SkillCasts = c.SkillCasts,
                    Share = total > 0 ? c.Damage / (double)total : 0,
                    Skills = skills,
                });
            }
            list.Sort((a, b) => b.Damage.CompareTo(a.Damage));
            return list;
        }
    }
}