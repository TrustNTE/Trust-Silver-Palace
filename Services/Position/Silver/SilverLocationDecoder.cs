using System;
using System.Buffers.Binary;
using System.Security.Cryptography;
using TrustSP.Services.Net;

namespace TrustSP.Services.Position.Silver
{
    /// <summary>CS_LocationSync（cmd 20002，UDP 通道）解码结果，字段对应 cs_map.proto。</summary>
    public sealed class SilverLocationSync
    {
        public int X { get; init; }
        public int Y { get; init; }
        public int Z { get; init; }
        public ulong MapId { get; init; }
        public uint UsingMemberSlot { get; init; }
        public uint MoveType { get; init; }
        public uint MoveVehicleType { get; init; }
    }

    /// <summary>
    /// UDP 数据报解密后的明文种类（首字节，2026-12-20 对 定位.pcapng 55 帧全量解密验证）：
    ///   0x01 = 业务包，后跟一个标准 CSMsgPkg（head{version,cmd,game_id}+body，cmd=20002 即 CS_LocationSync）
    ///   0x02 = 客户端 ping（后跟 2 个 BE u64：客户端时间 ms + 0）
    ///   0x03 = 服务端 pong（后跟 2 个 BE u64：回显的客户端时间 ms + 服务端时间 ms）
    /// 注意：UDP 上走的仍是 CSMsgPkg（不是 CSUdpMsgPkg）——proto 里另有 CSUdpMsgPkg 但实测未使用。
    /// </summary>
    public enum SilverUdpPacketKind : byte
    {
        Data = 1,
        Ping = 2,
        Pong = 3,
    }

    /// <summary>一条已解密的 UDP 数据报（明文解析结果）。</summary>
    public sealed class SilverUdpPacket
    {
        public SilverUdpPacketKind Kind { get; init; }
        /// <summary>帧头 8 字节 connid（线上原样，BE 字节序）。</summary>
        public byte[] ConnId { get; init; } = Array.Empty<byte>();
        public byte[] Plaintext { get; init; } = Array.Empty<byte>();
        /// <summary>Kind=Data 时的业务 cmd（CSMsgPkg.head.cmd）。</summary>
        public uint Cmd { get; init; }
        /// <summary>Kind=Data 时的业务 body 字节。</summary>
        public byte[] Body { get; init; } = Array.Empty<byte>();
        /// <summary>Kind=Data 且 Cmd=20002 时的定位数据，其它情况为 null。</summary>
        public SilverLocationSync? Location { get; init; }
        /// <summary>Kind=Ping/Pong：明文里的两个 BE u64（客户端时间 ms / 服务端时间 ms，实测为 Unix 毫秒）。</summary>
        public ulong TimeA { get; init; }
        public ulong TimeB { get; init; }
    }

    public static class SilverLocationDecoder
    {
        public static bool TryParseLocationSync(ReadOnlySpan<byte> body, out SilverLocationSync loc)
        {
            int x = 0, y = 0, z = 0;
            ulong mapId = 0;
            uint slot = 0, moveType = 0, vehicle = 0;
            var r = new PbReader(body);
            while (!r.IsEnd)
            {
                if (!r.TryReadTag(out int f, out int w)) { loc = null!; return false; }
                switch (f)
                {
                    case 1 when w == 2:
                        if (!r.TryReadBytes(out var v3)) { loc = null!; return false; }
                        var vr = new PbReader(v3);
                        while (!vr.IsEnd)
                        {
                            if (!vr.TryReadTag(out int vf, out int vw)) { loc = null!; return false; }
                            if (vf == 1 && vw == 0) { if (!vr.TryReadVarint(out ulong v)) { loc = null!; return false; } x = (int)v; }
                            else if (vf == 2 && vw == 0) { if (!vr.TryReadVarint(out ulong v)) { loc = null!; return false; } y = (int)v; }
                            else if (vf == 3 && vw == 0) { if (!vr.TryReadVarint(out ulong v)) { loc = null!; return false; } z = (int)v; }
                            else if (!vr.TrySkip(vw)) { loc = null!; return false; }
                        }
                        break;
                    case 2 when w == 0: if (!r.TryReadVarint(out ulong m)) { loc = null!; return false; } mapId = m; break;
                    case 3 when w == 0: if (!r.TryReadVarint(out ulong s)) { loc = null!; return false; } slot = (uint)s; break;
                    case 4 when w == 0: if (!r.TryReadVarint(out ulong t)) { loc = null!; return false; } moveType = (uint)t; break;
                    case 5 when w == 0: if (!r.TryReadVarint(out ulong vt)) { loc = null!; return false; } vehicle = (uint)vt; break;
                    default: if (!r.TrySkip(w)) { loc = null!; return false; } break;
                }
            }
            loc = new SilverLocationSync
            {
                X = x, Y = y, Z = z, MapId = mapId, UsingMemberSlot = slot,
                MoveType = moveType, MoveVehicleType = vehicle,
            };
            return true;
        }
    }

    /// <summary>
    /// UDP 通道（定位/心跳）帧加解密。2026-12-20 对 定位.pcapng 的 55 帧（44 条定位 + 1 条 38B 定位 + 5 对 ping/pong）全部通过 GCM tag 校验：
    ///   • 帧布局 = [connid 8B][nonce 12B][密文][tag 16B]
    ///     nonce = payload[8..20]（前 4 字节是 seq u32 LE，后 8 字节 0——与 TCP 的 nonce 同构）
    ///   • AAD   = connid 8 字节（线上原样，也是 payload[0..8]）
    ///   • 算法  = AES-256-GCM，key 32B 为 UDP 连接独立密钥（≠ TCP 会话密钥，也不是 state+0x40/+0x60 槽）
    ///   • 密钥位置：游戏进程内存里 UDP 连接对象中，connid 前后相邻——
    ///       connid-0x70 = 服务端→客户端密钥(s2c)，connid-0x50 = 客户端→服务端密钥(c2s)，见 <see cref="SilverUdpKeySource"/>。
    /// GCM 的 16B tag 保证错 key/错 nonce/错 AAD 不可能误通过，因此单次尝试即可判定。
    /// </summary>
    public static class SilverUdpCipher
    {
        public const int ConnIdSize = 8;
        public const int NonceSize = 12;
        public const int HeaderSize = ConnIdSize + NonceSize; // 20
        public const int TagSize = 16;
        public const int MinFrameSize = HeaderSize + TagSize;

        /// <summary>用指定方向密钥解密一帧 UDP 数据报；tag 校验失败返回 false（不抛异常）。</summary>
        public static bool TryDecrypt(ReadOnlySpan<byte> udpPayload, ReadOnlySpan<byte> key, out byte[] plaintext)
        {
            plaintext = Array.Empty<byte>();
            if (udpPayload.Length < MinFrameSize) return false;
            if (key.Length != SilverNetCipher.KeySize) return false;

            var aad = udpPayload.Slice(0, ConnIdSize);
            var nonce = udpPayload.Slice(ConnIdSize, NonceSize);
            int ctLen = udpPayload.Length - HeaderSize - TagSize;
            var cipher = udpPayload.Slice(HeaderSize, ctLen);
            var tag = udpPayload.Slice(HeaderSize + ctLen, TagSize);
            var plain = new byte[ctLen];
            try
            {
                using var gcm = new AesGcm(key, TagSize);
                gcm.Decrypt(nonce, cipher, tag, plain, aad);
                plaintext = plain;
                return true;
            }
            catch (CryptographicException)
            {
                return false;
            }
        }

        /// <summary>解密并解析一条 UDP 数据报（定位 / ping / pong）。</summary>
        public static bool TryDecode(ReadOnlySpan<byte> udpPayload, ReadOnlySpan<byte> key, out SilverUdpPacket packet)
        {
            packet = null!;
            if (!TryDecrypt(udpPayload, key, out var plain) || plain.Length < 2) return false;

            var connId = udpPayload.Slice(0, ConnIdSize).ToArray();
            var kind = (SilverUdpPacketKind)plain[0];
            switch (kind)
            {
                case SilverUdpPacketKind.Data:
                {
                    // 首字节后是完整 CSMsgPkg；cmd=20002 时 body 为 CS_LocationSync
                    if (!SilverMsgPkg.TryParse(plain.AsSpan(1), out uint cmd, out var body)) return false;
                    SilverLocationSync? loc = null;
                    if (cmd == SilverCmd.CsLocationSync)
                    {
                        if (!SilverLocationDecoder.TryParseLocationSync(body, out var parsed)) return false;
                        loc = parsed;
                    }
                    packet = new SilverUdpPacket
                    {
                        Kind = kind, ConnId = connId, Plaintext = plain, Cmd = cmd, Body = body, Location = loc,
                    };
                    return true;
                }
                case SilverUdpPacketKind.Ping:
                case SilverUdpPacketKind.Pong:
                {
                    // 1 + 8 + 8：两个 BE u64 时间戳（实测为 Unix 毫秒；ping 的第 2 个为 0，pong 回显 ping 时间+服务端时间）
                    if (plain.Length != 17) return false;
                    packet = new SilverUdpPacket
                    {
                        Kind = kind, ConnId = connId, Plaintext = plain,
                        TimeA = BinaryPrimitives.ReadUInt64BigEndian(plain.AsSpan(1, 8)),
                        TimeB = BinaryPrimitives.ReadUInt64BigEndian(plain.AsSpan(9, 8)),
                    };
                    return true;
                }
                default:
                    return false;
            }
        }
    }
}