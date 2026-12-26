using System;
using System.Collections.Generic;
using TrustSP.Services.Net;

namespace TrustSP.Services.Dps.Silver
{
    /// <summary>PBBattleEvent.event_data 的 oneof 取值（字段号 10..24）。</summary>
    public enum SilverBattleEventKind
    {
        None = 0,
        SkillCast = 10,
        AddBuff = 11,
        AddAffix = 12,
        ActivateAffix = 13,
        PawnDeath = 14,
        AttackHit = 15,
        BattleEnd = 16,
        SummonSpawn = 17,
        PerfectDodge = 18,
        StunTriggered = 19,
        ElementReaction = 20,
        ParryStreakReached = 21,
        RemoveBuff = 22,
        DeactivateAffix = 23,
        ParrySuccess = 24,
    }

    /// <summary>
    /// 单条 PBBattleEvent（只解出 DPS 统计与展示需要的字段，其余 oneof 仅记录类型）。
    /// 字段号严格对应解包 cs_battle_verify.proto；未知字段按 wire type 跳过保证向前兼容。
    /// </summary>
    public sealed class SilverBattleEvent
    {
        public uint FrameId;
        public long TsMs;
        public int SeqInFrame;
        public SilverBattleEventKind Kind;

        // 通用：多数子消息都有 inst_id(1) / character_id
        public ulong InstId;
        public int CharacterId;

        // skill_cast(10)
        public int SkillId;
        public int SkillLevel;
        public uint SkillType;

        // attack_hit(15)
        public long AttackUid;
        public int AttackInfoId;
        public readonly List<ulong> TargetInstIds = new();
        public readonly List<int> TargetCharacterIds = new();
        public uint AttackSourceType;
        public int AttackSourceId;
        public string AttackSourceName = "";
        public uint BuffLevel;
        public int AttackSourceSubId;
        public ulong DamageValue;

        // pawn_death(14) / perfect_dodge(18) / stun_triggered(19) / element_reaction(20)
        public ulong TargetInstId;
        public int TargetCharacterId;
        public ulong KillerInstId;
        public int KillerCharacterId;
        public int CauseAttackInfoId;
        public uint ElementType;
        public int Count;

        // summon_spawn(17)
        public string SummonedId = "";
        // add_buff(11) / remove_buff(22)
        public uint BuffId;
        public uint AddStacks;
        public uint RemovedStacks;
        public uint RemainingStacks;
    }

    /// <summary>CS_Battle_Log_Report (cmd 23800) 解码结果。</summary>
    public sealed class SilverBattleLogReport
    {
        public ulong BattleUid;
        public uint SegmentId;
        public uint StartFrame;
        public uint EndFrame;
        public readonly List<SilverBattleEvent> Events = new();
        public bool HasState;
        /// <summary>PBBattleState 中的角色快照数量（用于调试/后续血量面板）。</summary>
        public int StateCharacterCount;
    }

    public static class SilverBattleLogParser
    {
        public static bool TryParseReport(ReadOnlySpan<byte> body, out SilverBattleLogReport report)
        {
            report = new SilverBattleLogReport();
            var r = new PbReader(body);
            bool ok = false;
            while (!r.IsEnd)
            {
                if (!r.TryReadTag(out int f, out int w)) return false;
                switch (f)
                {
                    case 1 when w == 0:
                        if (!r.TryReadVarint(out ulong bu)) return false;
                        report.BattleUid = bu; ok = true; break;
                    case 2 when w == 0:
                        if (!r.TryReadVarint(out ulong seg)) return false;
                        report.SegmentId = (uint)seg; break;
                    case 3 when w == 0:
                        if (!r.TryReadVarint(out ulong sf)) return false;
                        report.StartFrame = (uint)sf; break;
                    case 4 when w == 0:
                        if (!r.TryReadVarint(out ulong ef)) return false;
                        report.EndFrame = (uint)ef; break;
                    case 5 when w == 2:
                        if (!r.TryReadBytes(out var ev)) return false;
                        var e = ParseEvent(ev);
                        if (e != null) report.Events.Add(e);
                        ok = true; break;
                    case 6 when w == 2:
                        if (!r.TryReadBytes(out var st)) return false;
                        report.HasState = true;
                        report.StateCharacterCount += CountStateCharacters(st);
                        break;
                    default:
                        if (!r.TrySkip(w)) return false;
                        break;
                }
            }
            return ok;
        }

        private static int CountStateCharacters(ReadOnlySpan<byte> state)
        {
            int n = 0;
            var r = new PbReader(state);
            while (!r.IsEnd)
            {
                if (!r.TryReadTag(out int f, out int w)) break;
                if ((f == 4 || f == 5) && w == 2) { if (!r.TryReadBytes(out _)) break; n++; }
                else if (!r.TrySkip(w)) break;
            }
            return n;
        }

        private static SilverBattleEvent? ParseEvent(ReadOnlySpan<byte> data)
        {
            var ev = new SilverBattleEvent();
            var r = new PbReader(data);
            while (!r.IsEnd)
            {
                if (!r.TryReadTag(out int f, out int w)) return null;
                switch (f)
                {
                    case 1 when w == 0: if (!r.TryReadVarint(out ulong fr)) return null; ev.FrameId = (uint)fr; break;
                    case 2 when w == 0: if (!r.TryReadVarint(out ulong ts)) return null; ev.TsMs = (long)ts; break;
                    case 3 when w == 0: if (!r.TryReadVarint(out ulong sq)) return null; ev.SeqInFrame = (int)sq; break;
                    case 4:
                    case 5:
                        // character_attrib_deltas / attribute_mutations：DPS 当前不消费，整块跳过
                        if (!r.TrySkip(w)) return null;
                        break;
                    default:
                        if (f >= 10 && f <= 24)
                        {
                            ev.Kind = (SilverBattleEventKind)f;
                            if (!r.TryReadBytes(out var sub)) return null;
                            DecodeEventData(ev, sub);
                        }
                        else if (!r.TrySkip(w)) return null;
                        break;
                }
            }
            return ev.Kind == SilverBattleEventKind.None ? null : ev;
        }

        private static void DecodeEventData(SilverBattleEvent ev, ReadOnlySpan<byte> sub)
        {
            var r = new PbReader(sub);
            while (!r.IsEnd)
            {
                if (!r.TryReadTag(out int f, out int w)) return;
                switch (ev.Kind)
                {
                    case SilverBattleEventKind.SkillCast:
                        switch (f)
                        {
                            case 1: ev.InstId = ReadVarint(ref r); break;
                            case 2: ev.SkillId = (int)ReadVarint(ref r); break;
                            case 3: ev.SkillLevel = (int)ReadVarint(ref r); break;
                            case 4: ev.CharacterId = (int)ReadVarint(ref r); break;
                            case 5: ev.SkillType = (uint)ReadVarint(ref r); break;
                            default: Skip(ref r, w); break;
                        }
                        break;
                    case SilverBattleEventKind.AttackHit:
                        switch (f)
                        {
                            case 1: ev.InstId = ReadVarint(ref r); break;
                            case 2: ev.AttackUid = (long)ReadVarint(ref r); break;
                            case 3: ev.AttackInfoId = (int)ReadVarint(ref r); break;
                            case 4:
                                // target_inst_ids 是 packed repeated uint64（wire=2），兼容未打包的 wire=0
                                if (w == 2) { if (r.TryReadBytes(out var pk)) PbReader.ReadPackedVarints(pk, ToUlong(ev.TargetInstIds)); }
                                else ev.TargetInstIds.Add(ReadVarint(ref r));
                                break;
                            case 5: ev.CharacterId = (int)ReadVarint(ref r); break;
                            case 6:
                                if (w == 2) { if (r.TryReadBytes(out var pk)) ev.TargetCharacterIds.AddPackedInts(pk); }
                                else ev.TargetCharacterIds.Add((int)ReadVarint(ref r));
                                break;
                            case 7: ev.AttackSourceType = (uint)ReadVarint(ref r); break;
                            case 8: ev.AttackSourceId = (int)ReadVarint(ref r); break;
                            case 9: ev.AttackSourceName = ReadString(ref r); break;
                            case 10: ev.BuffLevel = (uint)ReadVarint(ref r); break;
                            case 11: ev.AttackSourceSubId = (int)ReadVarint(ref r); break;
                            case 12: ev.DamageValue = ReadVarint(ref r); break;
                            default: Skip(ref r, w); break;
                        }
                        break;
                    case SilverBattleEventKind.PawnDeath:
                        switch (f)
                        {
                            case 1: ev.InstId = ReadVarint(ref r); break;
                            case 2: ev.KillerInstId = ReadVarint(ref r); break;
                            case 3: ev.CauseAttackInfoId = (int)ReadVarint(ref r); break;
                            case 4: ev.CharacterId = (int)ReadVarint(ref r); break;
                            case 5: ev.KillerCharacterId = (int)ReadVarint(ref r); break;
                            default: Skip(ref r, w); break;
                        }
                        break;
                    case SilverBattleEventKind.SummonSpawn:
                        switch (f)
                        {
                            case 1: ev.InstId = ReadVarint(ref r); break;
                            case 2: ev.CharacterId = (int)ReadVarint(ref r); break;
                            case 3: ev.SummonedId = ReadString(ref r); break;
                            case 4: ev.SkillId = (int)ReadVarint(ref r); break;
                            default: Skip(ref r, w); break;
                        }
                        break;
                    case SilverBattleEventKind.ElementReaction:
                        switch (f)
                        {
                            case 1: ev.InstId = ReadVarint(ref r); break;
                            case 2: ev.CharacterId = (int)ReadVarint(ref r); break;
                            case 3: ev.TargetInstId = ReadVarint(ref r); break;
                            case 4: ev.TargetCharacterId = (int)ReadVarint(ref r); break;
                            case 5: ev.SkillId = (int)ReadVarint(ref r); break;
                            case 6: ev.AttackUid = (long)ReadVarint(ref r); break;
                            case 7: ev.ElementType = (uint)ReadVarint(ref r); break;
                            default: Skip(ref r, w); break;
                        }
                        break;
                    case SilverBattleEventKind.StunTriggered:
                    case SilverBattleEventKind.PerfectDodge:
                        switch (f)
                        {
                            case 1: ev.InstId = ReadVarint(ref r); break;
                            case 2: ev.CharacterId = (int)ReadVarint(ref r); break;
                            case 3: ev.TargetInstId = ReadVarint(ref r); break;
                            case 4: ev.TargetCharacterId = (int)ReadVarint(ref r); break;
                            case 5: ev.SkillId = (int)ReadVarint(ref r); break;
                            case 6: ev.AttackUid = (long)ReadVarint(ref r); break;
                            default: Skip(ref r, w); break;
                        }
                        break;
                    case SilverBattleEventKind.ParrySuccess:
                        switch (f)
                        {
                            case 1: ev.InstId = ReadVarint(ref r); break;
                            case 2: ev.CharacterId = (int)ReadVarint(ref r); break;
                            default: Skip(ref r, w); break;
                        }
                        break;
                    case SilverBattleEventKind.ParryStreakReached:
                        switch (f)
                        {
                            case 1: ev.InstId = ReadVarint(ref r); break;
                            case 2: ev.CharacterId = (int)ReadVarint(ref r); break;
                            case 3: ev.Count = (int)ReadVarint(ref r); break;
                            default: Skip(ref r, w); break;
                        }
                        break;
                    case SilverBattleEventKind.AddBuff:
                        switch (f)
                        {
                            case 1: ev.InstId = ReadVarint(ref r); break;
                            case 2: ev.BuffId = (uint)ReadVarint(ref r); break;
                            case 5: ev.CharacterId = (int)ReadVarint(ref r); break;
                            case 9: ev.AddStacks = (uint)ReadVarint(ref r); break;
                            default: Skip(ref r, w); break;
                        }
                        break;
                    case SilverBattleEventKind.RemoveBuff:
                        switch (f)
                        {
                            case 1: ev.InstId = ReadVarint(ref r); break;
                            case 2: ev.BuffId = (uint)ReadVarint(ref r); break;
                            case 3: ev.CharacterId = (int)ReadVarint(ref r); break;
                            case 4: ev.RemovedStacks = (uint)ReadVarint(ref r); break;
                            case 5: ev.RemainingStacks = (uint)ReadVarint(ref r); break;
                            default: Skip(ref r, w); break;
                        }
                        break;
                    case SilverBattleEventKind.AddAffix:
                    case SilverBattleEventKind.ActivateAffix:
                    case SilverBattleEventKind.DeactivateAffix:
                        switch (f)
                        {
                            case 1: ev.InstId = ReadVarint(ref r); break;
                            case 4: ev.CharacterId = (int)ReadVarint(ref r); break;
                            default: Skip(ref r, w); break;
                        }
                        break;
                    case SilverBattleEventKind.BattleEnd:
                    default:
                        Skip(ref r, w); break;
                }
            }
        }

        private static ulong ReadVarint(ref PbReader r)
        {
            r.TryReadVarint(out ulong v);
            return v;
        }

        private static string ReadString(ref PbReader r)
        {
            if (!r.TryReadBytes(out var b)) return "";
            return System.Text.Encoding.UTF8.GetString(b);
        }

        private static void Skip(ref PbReader r, int w)
        {
            // 对已消费失败的字段不做重试：解析错误由上层 TryParse 的返回值判定
            if (!r.TrySkip(w)) { /* 结束解析循环 */ }
        }

        // List<ulong> 与 List<int> 无法直接共用 PackedVarints 签名，这里统一走 ulong 再转换
        private static List<ulong> ToUlong(List<ulong> list) => list;
    }

    internal static class PbListHelper
    {
        public static void AddPackedInts(this List<int> list, ReadOnlySpan<byte> packed)
        {
            var r = new PbReader(packed);
            while (!r.IsEnd)
            {
                if (!r.TryReadVarint(out ulong v)) break;
                list.Add((int)v);
            }
        }
    }
}