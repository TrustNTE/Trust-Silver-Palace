using System;
using System.Collections.Generic;
using TrustSP.Services.Net;

namespace TrustSP.Services.Gacha.Silver
{
    public sealed class SilverGachaCost
    {
        public uint ItemId { get; init; }
        public uint Count { get; init; }
    }

    public sealed class SilverGachaPoolInfo
    {
        public uint Ret { get; init; }
        public uint PoolId { get; init; }
        public uint ActivityId { get; init; }
        public List<uint> CurrencyIds { get; init; } = new();
        public uint SingleCost { get; init; }
        public uint MultCost { get; init; }
        public ulong StartTime { get; init; }
        public ulong EndTime { get; init; }
        public uint DailyDrawLimit { get; init; }
        /// <summary>五星小保底还需抽数。</summary>
        public uint SsrTriggerLeftDraw { get; init; }
        /// <summary>五星大保底还需抽数。</summary>
        public uint SsrUpTriggerLeftDraw { get; init; }
        public uint MaxDrawCount { get; init; }
        public uint TakeRebateMaxDraws { get; init; }
        public uint TakeSelfSelectDraws { get; init; }
        public bool IsTakeSelfSelectReward { get; init; }
        public List<uint> SelfSelectItemList { get; init; } = new();
        public uint AccumulateDrawCount { get; init; }
    }

    /// <summary>SC_Gacha_Result (cmd 10721)：抽卡请求回包（消耗 + 更新后的卡池信息）。</summary>
    public sealed class SilverGachaResult
    {
        public int Result { get; init; }
        public List<SilverGachaCost> Cost { get; init; } = new();
        public List<SilverGachaPoolInfo> PoolInfos { get; init; } = new();
    }

    /// <summary>SC_Get_Pool_Info_Ack (cmd 10723)。</summary>
    public sealed class SilverGachaPoolInfoAck
    {
        public int Result { get; init; }
        public List<SilverGachaPoolInfo> PoolInfos { get; init; } = new();
        public bool IsFirstGacha { get; init; }
        public bool IsFirstMult { get; init; }
    }

    /// <summary>抽卡消息的统一解码出口（按 cmd 分派）。</summary>
    public sealed class SilverGachaDecoded
    {
        public uint Cmd { get; init; }
        public SilverGachaResult? Result { get; init; }
        public SilverGachaPoolInfoAck? PoolInfoAck { get; init; }
        public uint PoolId { get; init; }
        public bool IsMult { get; init; }
        public ulong ActionId { get; init; }
        public uint CountTrigger { get; init; }
        public uint SelectedItemId { get; init; }
        public int SimpleResult { get; init; }
    }

    /// <summary>
    /// 抽卡协议解码（字段号对应解包 cs_gacha.proto）。
    /// 说明：SC_Gacha_Result(10721) 只带 result / cost / pool_info，真正的“抽到了什么”
    /// 大概率走邮件或物品变化通知（如 10720 的响应体里没有道具列表），后续需要再对照
    /// cs_reward.proto / 物品变更 cmd 补齐“抽卡记录”。
    /// </summary>
    public static class SilverGachaDecoder
    {
        public static bool TryParseDoGachaReq(ReadOnlySpan<byte> body, out uint poolId, out bool isMult, out ulong actionId)
        {
            poolId = 0; isMult = false; actionId = 0;
            var r = new PbReader(body);
            while (!r.IsEnd)
            {
                if (!r.TryReadTag(out int f, out int w)) return false;
                switch (f)
                {
                    case 1 when w == 0: if (!r.TryReadVarint(out ulong v)) return false; poolId = (uint)v; break;
                    case 2 when w == 0: if (!r.TryReadVarint(out ulong m)) return false; isMult = m != 0; break;
                    case 3 when w == 0: if (!r.TryReadVarint(out ulong a)) return false; actionId = a; break;
                    default: if (!r.TrySkip(w)) return false; break;
                }
            }
            return true;
        }

        public static bool TryParsePoolInfoReq(ReadOnlySpan<byte> body, out List<uint> poolIds)
        {
            poolIds = new List<uint>();
            var r = new PbReader(body);
            while (!r.IsEnd)
            {
                if (!r.TryReadTag(out int f, out int w)) return false;
                if (f == 1)
                {
                    if (w == 2) { if (!r.TryReadBytes(out var pk)) return false; AddPackedUInts(pk, poolIds); }
                    else if (w == 0) { if (!r.TryReadVarint(out ulong v)) return false; poolIds.Add((uint)v); }
                    else return false;
                }
                else if (!r.TrySkip(w)) return false;
            }
            return true;
        }

        public static bool TryParseGachaResult(ReadOnlySpan<byte> body, out SilverGachaResult result)
        {
            int res = 0;
            var cost = new List<SilverGachaCost>();
            var pools = new List<SilverGachaPoolInfo>();
            var r = new PbReader(body);
            while (!r.IsEnd)
            {
                if (!r.TryReadTag(out int f, out int w)) { result = null!; return false; }
                if (f == 1 && w == 0) { if (!r.TryReadVarint(out ulong v)) { result = null!; return false; } res = (int)v; }
                else if (f == 2 && w == 2)
                {
                    if (!r.TryReadBytes(out var sub)) { result = null!; return false; }
                    cost.Add(ParseCost(sub));
                }
                else if (f == 3 && w == 2)
                {
                    if (!r.TryReadBytes(out var sub)) { result = null!; return false; }
                    pools.Add(ParsePoolInfo(sub));
                }
                else if (!r.TrySkip(w)) { result = null!; return false; }
            }
            result = new SilverGachaResult { Result = res, Cost = cost, PoolInfos = pools };
            return true;
        }

        public static bool TryParsePoolInfoAck(ReadOnlySpan<byte> body, out SilverGachaPoolInfoAck ack)
        {
            int res = 0; bool first = false, firstMult = false;
            var pools = new List<SilverGachaPoolInfo>();
            var r = new PbReader(body);
            while (!r.IsEnd)
            {
                if (!r.TryReadTag(out int f, out int w)) { ack = null!; return false; }
                if (f == 1 && w == 0) { if (!r.TryReadVarint(out ulong v)) { ack = null!; return false; } res = (int)v; }
                else if (f == 2 && w == 2) { if (!r.TryReadBytes(out var sub)) { ack = null!; return false; } pools.Add(ParsePoolInfo(sub)); }
                else if (f == 3 && w == 0) { if (!r.TryReadVarint(out ulong v)) { ack = null!; return false; } first = v != 0; }
                else if (f == 4 && w == 0) { if (!r.TryReadVarint(out ulong v)) { ack = null!; return false; } firstMult = v != 0; }
                else if (!r.TrySkip(w)) { ack = null!; return false; }
            }
            ack = new SilverGachaPoolInfoAck { Result = res, PoolInfos = pools, IsFirstGacha = first, IsFirstMult = firstMult };
            return true;
        }

        private static SilverGachaCost ParseCost(ReadOnlySpan<byte> sub)
        {
            uint item = 0, count = 0;
            var r = new PbReader(sub);
            while (!r.IsEnd)
            {
                if (!r.TryReadTag(out int f, out int w)) break;
                if (f == 1 && w == 0) { r.TryReadVarint(out ulong v); item = (uint)v; }
                else if (f == 2 && w == 0) { r.TryReadVarint(out ulong v); count = (uint)v; }
                else if (!r.TrySkip(w)) break;
            }
            return new SilverGachaCost { ItemId = item, Count = count };
        }

        private static SilverGachaPoolInfo ParsePoolInfo(ReadOnlySpan<byte> sub)
        {
            var p = new SilverGachaPoolInfo();
            var currency = new List<uint>();
            var selfSelect = new List<uint>();
            uint ret = 0, poolId = 0, activityId = 0, single = 0, mult = 0, daily = 0, ssrLeft = 0, ssrUpLeft = 0, maxDraw = 0, rebateMax = 0, selfDraws = 0, accum = 0;
            ulong start = 0, end = 0; bool taken = false;
            var r = new PbReader(sub);
            while (!r.IsEnd)
            {
                if (!r.TryReadTag(out int f, out int w)) break;
                switch (f)
                {
                    case 1 when w == 0: r.TryReadVarint(out ulong v1); ret = (uint)v1; break;
                    case 2 when w == 0: r.TryReadVarint(out ulong v2); poolId = (uint)v2; break;
                    case 3 when w == 0: r.TryReadVarint(out ulong v3); activityId = (uint)v3; break;
                    case 4:
                        if (w == 2 && r.TryReadBytes(out var pk)) AddPackedUInts(pk, currency);
                        else if (w == 0 && r.TryReadVarint(out ulong cv)) currency.Add((uint)cv);
                        break;
                    case 5 when w == 0: r.TryReadVarint(out ulong v5); single = (uint)v5; break;
                    case 6 when w == 0: r.TryReadVarint(out ulong v6); mult = (uint)v6; break;
                    case 7 when w == 0: r.TryReadVarint(out ulong v7); start = v7; break;
                    case 8 when w == 0: r.TryReadVarint(out ulong v8); end = v8; break;
                    case 9 when w == 0: r.TryReadVarint(out ulong v9); daily = (uint)v9; break;
                    case 10 when w == 0: r.TryReadVarint(out ulong v10); ssrLeft = (uint)v10; break;
                    case 11 when w == 0: r.TryReadVarint(out ulong v11); ssrUpLeft = (uint)v11; break;
                    case 12 when w == 0: r.TryReadVarint(out ulong v12); maxDraw = (uint)v12; break;
                    case 13 when w == 0: r.TryReadVarint(out ulong v13); rebateMax = (uint)v13; break;
                    case 14 when w == 0: r.TryReadVarint(out ulong v14); selfDraws = (uint)v14; break;
                    case 15 when w == 0: r.TryReadVarint(out ulong v15); taken = v15 != 0; break;
                    case 16:
                        if (w == 2 && r.TryReadBytes(out var pk2)) AddPackedUInts(pk2, selfSelect);
                        else if (w == 0 && r.TryReadVarint(out ulong sv)) selfSelect.Add((uint)sv);
                        break;
                    case 17 when w == 0: r.TryReadVarint(out ulong v17); accum = (uint)v17; break;
                    default: r.TrySkip(w); break;
                }
            }
            return new SilverGachaPoolInfo
            {
                Ret = ret, PoolId = poolId, ActivityId = activityId, CurrencyIds = currency,
                SingleCost = single, MultCost = mult, StartTime = start, EndTime = end,
                DailyDrawLimit = daily, SsrTriggerLeftDraw = ssrLeft, SsrUpTriggerLeftDraw = ssrUpLeft,
                MaxDrawCount = maxDraw, TakeRebateMaxDraws = rebateMax, TakeSelfSelectDraws = selfDraws,
                IsTakeSelfSelectReward = taken, SelfSelectItemList = selfSelect, AccumulateDrawCount = accum,
            };
        }

        /// <summary>按 cmd 分派解码；非抽卡消息返回 null。</summary>
        public static SilverGachaDecoded? Decode(SilverNetMessage msg)
        {
            if (!msg.FromClient)
            {
                switch (msg.Cmd)
                {
                    case SilverCmd.ScGachaResult:
                        return TryParseGachaResult(msg.Body, out var res)
                            ? new SilverGachaDecoded { Cmd = msg.Cmd, Result = res }
                            : null;
                    case SilverCmd.ScGetPoolInfoAck:
                        return TryParsePoolInfoAck(msg.Body, out var ack)
                            ? new SilverGachaDecoded { Cmd = msg.Cmd, PoolInfoAck = ack }
                            : null;
                    case SilverCmd.ScGachaRebateClaimRsp:
                    case SilverCmd.ScGachaSelfSelectClaimRsp:
                        return TryParseSimpleResult(msg.Body, out int sr)
                            ? new SilverGachaDecoded { Cmd = msg.Cmd, SimpleResult = sr }
                            : null;
                }
            }
            else
            {
                switch (msg.Cmd)
                {
                    case SilverCmd.CsDoGachaReq:
                        if (!TryParseDoGachaReq(msg.Body, out uint pid, out bool isMult, out ulong action)) return null;
                        return new SilverGachaDecoded { Cmd = msg.Cmd, PoolId = pid, IsMult = isMult, ActionId = action };
                    case SilverCmd.CsGetPoolInfoReq:
                        return TryParsePoolInfoReq(msg.Body, out _) ? new SilverGachaDecoded { Cmd = msg.Cmd } : null;
                    case SilverCmd.CsGachaRebateClaimReq:
                        return TryParseTwoUints(msg.Body, out uint rp, out uint ct)
                            ? new SilverGachaDecoded { Cmd = msg.Cmd, PoolId = rp, CountTrigger = ct } : null;
                    case SilverCmd.CsGachaSelfSelectClaimReq:
                        return TryParseTwoUints(msg.Body, out uint sp, out uint sel)
                            ? new SilverGachaDecoded { Cmd = msg.Cmd, PoolId = sp, SelectedItemId = sel } : null;
                }
            }
            return null;
        }

        /// <summary>SC_Gacha_Rebate_Claim_Rsp / SC_Gacha_Self_Select_Claim_Rsp：{ int32 result = 1; }。</summary>
        public static bool TryParseSimpleResult(ReadOnlySpan<byte> body, out int result)
        {
            result = 0;
            var r = new PbReader(body);
            while (!r.IsEnd)
            {
                if (!r.TryReadTag(out int f, out int w)) return false;
                if (f == 1 && w == 0) { if (!r.TryReadVarint(out ulong v)) return false; result = (int)v; }
                else if (!r.TrySkip(w)) return false;
            }
            return true;
        }

        private static bool TryParseTwoUints(ReadOnlySpan<byte> body, out uint a, out uint b)
        {
            a = 0; b = 0;
            var r = new PbReader(body);
            while (!r.IsEnd)
            {
                if (!r.TryReadTag(out int f, out int w)) return false;
                if (f == 1 && w == 0) { if (!r.TryReadVarint(out ulong v)) return false; a = (uint)v; }
                else if (f == 2 && w == 0) { if (!r.TryReadVarint(out ulong v)) return false; b = (uint)v; }
                else if (!r.TrySkip(w)) return false;
            }
            return true;
        }

        private static void AddPackedUInts(ReadOnlySpan<byte> packed, List<uint> list)
        {
            var r = new PbReader(packed);
            while (!r.IsEnd)
            {
                if (!r.TryReadVarint(out ulong v)) break;
                list.Add((uint)v);
            }
        }
    }
}