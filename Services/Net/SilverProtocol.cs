using System;
using System.Buffers.Binary;

namespace TrustSP.Services.Net
{
    /// <summary>
    /// 白银之城 (SilverNet) 业务命令号。取值来自解包 <c>Proto/comm/cmd_id.proto</c>，
    /// 只列出本工程当前要消费的条目，避免把 1200+ 行枚举整表搬进代码。
    /// </summary>
    public static class SilverCmd
    {
        // 抽卡：[10720,10740)
        public const uint CsDoGachaReq = 10720;
        public const uint ScGachaResult = 10721;
        public const uint CsGetPoolInfoReq = 10722;
        public const uint ScGetPoolInfoAck = 10723;
        public const uint CsGachaRebateClaimReq = 10724;
        public const uint ScGachaRebateClaimRsp = 10725;
        public const uint CsGachaSelfSelectClaimReq = 10726;
        public const uint ScGachaSelfSelectClaimRsp = 10727;

        // 定位（UDP 通道）
        public const uint CsLocationSync = 20002;

        // 邮件：登录时服务端主动推 20601 全量列表；20602/20603 读邮件；20604/20605 领取附件
        public const uint CsMailListReq = 20600;
        public const uint ScMailListAck = 20601;
        public const uint CsMailReadReq = 20602;
        public const uint ScMailReadAck = 20603;
        public const uint CsMailClaimReq = 20604;
        public const uint ScMailClaimAck = 20605;

        // 战斗日志（DPS 数据来源：客户端上报，服务端仅回执）
        public const uint CsBattleLogReport = 23800;
        public const uint ScBattleLogReport = 23801;
    }

    /// <summary>
    /// 极简 protobuf 读取器（ref struct，零堆分配）。只实现白银之城协议实际用到的
    /// wire type：0=varint、1=64bit、2=length-delimited、5=32bit。
    /// 不引入 Google.Protobuf 的原因：解包只有 .proto 没有生成代码，而 hand-rolled 读取器
    /// 可以直接按协议号写解码器，避免为 97 个 proto 文件生成整套消息类造成编译膨胀。
    /// </summary>
    public ref struct PbReader
    {
        private readonly ReadOnlySpan<byte> _buf;
        private int _pos;

        public PbReader(ReadOnlySpan<byte> buffer)
        {
            _buf = buffer;
            _pos = 0;
        }

        public int Position => _pos;
        public bool IsEnd => _pos >= _buf.Length;

        /// <summary>读一个 tag（字段号 + wire type）。正常读完或数据损坏返回 false。</summary>
        public bool TryReadTag(out int fieldNumber, out int wireType)
        {
            fieldNumber = 0;
            wireType = 0;
            if (!TryReadVarint(out ulong tag)) return false;
            wireType = (int)(tag & 0x7);
            fieldNumber = (int)(tag >> 3);
            return fieldNumber > 0;
        }

        public bool TryReadVarint(out ulong value)
        {
            value = 0;
            int shift = 0;
            while (_pos < _buf.Length && shift < 70)
            {
                byte b = _buf[_pos++];
                value |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return true;
                shift += 7;
            }
            return false;
        }

        /// <summary>读 length-delimited 字段（返回切片，不复制）。</summary>
        public bool TryReadBytes(out ReadOnlySpan<byte> bytes)
        {
            bytes = default;
            if (!TryReadVarint(out ulong len)) return false;
            if (len > (ulong)(_buf.Length - _pos)) return false;
            bytes = _buf.Slice(_pos, (int)len);
            _pos += (int)len;
            return true;
        }

        public bool TryReadFixed32(out uint value)
        {
            value = 0;
            if (_pos + 4 > _buf.Length) return false;
            value = BinaryPrimitives.ReadUInt32LittleEndian(_buf.Slice(_pos, 4));
            _pos += 4;
            return true;
        }

        public bool TryReadFixed64(out ulong value)
        {
            value = 0;
            if (_pos + 8 > _buf.Length) return false;
            value = BinaryPrimitives.ReadUInt64LittleEndian(_buf.Slice(_pos, 8));
            _pos += 8;
            return true;
        }

        /// <summary>跳过未知字段，保证解码器对未来新增字段向前兼容。</summary>
        public bool TrySkip(int wireType)
        {
            switch (wireType)
            {
                case 0: return TryReadVarint(out _);
                case 1: return TryReadFixed64(out _);
                case 2: return TryReadBytes(out _);
                case 5: return TryReadFixed32(out _);
                default: return false;
            }
        }

        /// <summary>proto3 packed repeated varint（目标列表等字段在线上是 wire=2 的打包块）。</summary>
        public static void ReadPackedVarints(ReadOnlySpan<byte> packed, System.Collections.Generic.List<ulong> output)
        {
            var r = new PbReader(packed);
            while (!r.IsEnd)
            {
                if (!r.TryReadVarint(out ulong v)) break;
                output.Add(v);
            }
        }
    }

    /// <summary>
    /// <c>msg.CSMsgPkg{ head=1, body=2 }</c> 的顶层解包。
    /// 关键坑（已在实测抓包上验证）：客户端→服务端序列化时把 body(2) 写在 head(1) 前面
    /// （如 12.. 开头、末尾才出现 0a..），服务端→客户端则 head 在前。
    /// 所以这里必须按字段号遍历，绝不能假设顺序。
    /// </summary>
    public static class SilverMsgPkg
    {
        public static bool TryParse(ReadOnlySpan<byte> plaintext, out uint cmd, out byte[] body)
        {
            cmd = 0;
            body = Array.Empty<byte>();
            var r = new PbReader(plaintext);
            bool sawAny = false;
            while (!r.IsEnd)
            {
                if (!r.TryReadTag(out int field, out int wire)) return false;
                sawAny = true;
                if (field == 1 && wire == 2)
                {
                    if (!r.TryReadBytes(out var head)) return false;
                    var hr = new PbReader(head);
                    while (!hr.IsEnd)
                    {
                        if (!hr.TryReadTag(out int hf, out int hw)) return false;
                        if (hf == 2 && hw == 0)
                        {
                            if (!hr.TryReadVarint(out ulong v)) return false;
                            cmd = (uint)v;
                        }
                        else if (!hr.TrySkip(hw)) return false;
                    }
                }
                else if (field == 2 && wire == 2)
                {
                    if (!r.TryReadBytes(out var b)) return false;
                    body = b.ToArray();
                }
                else if (!r.TrySkip(wire)) return false;
            }
            return sawAny;
        }
    }
}