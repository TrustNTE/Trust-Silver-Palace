using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace TrustSP.Services.Net
{
    /// <summary>一条解密后的业务消息（CSMsgPkg 拆包结果）。</summary>
    public sealed class SilverNetMessage
    {
        public bool FromClient { get; init; }
        public uint Cmd { get; init; }
        public byte[] Body { get; init; } = Array.Empty<byte>();
        public uint Seq { get; init; }
        public DateTimeOffset Timestamp { get; init; }
    }

    /// <summary>
    /// 一条 TCP 连接的双向白银之城流解码器：字节流 → 帧 → AES-GCM 解密 → CSMsgPkg。
    ///
    /// 为什么需要“滑窗 resync”：抓包往往在连接建立之后才开始，流开头可能落在某帧中间。
    /// 端口过滤不具备区分度时还可能混入其它连接的数据。GCM 的 16 字节 tag 是天然的帧校验——
    /// 按 1 字节步进滑动，直到某处能解析出合法帧头且解密通过，就说明对齐成功。
    /// </summary>
    public sealed class SilverNetSession
    {
        private sealed class DirectionBuffer
        {
            public byte[] Buf = new byte[64 * 1024];
            public int Len;
            public readonly byte[] Key;
            public readonly bool FromClient;

            public DirectionBuffer(byte[] key, bool fromClient) { Key = key; FromClient = fromClient; }

            public void Append(ReadOnlySpan<byte> data)
            {
                if (Len + data.Length > Buf.Length)
                {
                    int cap = Buf.Length;
                    while (cap < Len + data.Length) cap *= 2;
                    Array.Resize(ref Buf, cap);
                }
                data.CopyTo(Buf.AsSpan(Len));
                Len += data.Length;
            }

            public void Drop(int n)
            {
                if (n >= Len) { Len = 0; return; }
                Buffer.BlockCopy(Buf, n, Buf, 0, Len - n);
                Len -= n;
            }
        }

        private readonly DirectionBuffer _c2s;
        private readonly DirectionBuffer _s2c;

        public byte[] C2sKey { get; }
        public byte[] S2cKey { get; }

        public long DecryptedFrames { get; private set; }
        public long HandshakeFrames { get; private set; }
        public long ResyncDroppedBytes { get; private set; }
        public long UdpFramesIfAny { get; private set; }

        /// <summary>业务消息回调（cmd + body）。</summary>
        public event Action<SilverNetMessage>? MessageDecoded;
        /// <summary>任意成功解密的 type5 明文（含 cmd=0 的未分类消息），用于排障。</summary>
        public event Action<bool, byte[], DateTimeOffset>? PlaintextDecoded;

        public SilverNetSession(byte[] s2cKey, byte[] c2sKey)
        {
            S2cKey = s2cKey;
            C2sKey = c2sKey;
            _c2s = new DirectionBuffer(c2sKey, true);
            _s2c = new DirectionBuffer(s2cKey, false);
        }

        public void Feed(bool fromClient, ReadOnlySpan<byte> tcpPayload, DateTimeOffset timestamp = default)
        {
            if (tcpPayload.Length == 0) return;
            var db = fromClient ? _c2s : _s2c;
            db.Append(tcpPayload);
            Drain(db, timestamp);
        }

        private void Drain(DirectionBuffer db, DateTimeOffset ts)
        {
            while (true)
            {
                if (db.Len < SilverFrameCodec.HeaderSize) return;
                byte type = db.Buf[0];
                uint len = BinaryPrimitives.ReadUInt32BigEndian(db.Buf.AsSpan(1, 4));

                bool headerPlausible = SilverFrameCodec.IsKnownType(type) && len <= SilverFrameCodec.MaxPayload;
                bool sealedFrame = type == (byte)SilverFrameType.Data || type == (byte)SilverFrameType.Heartbeat;
                if (headerPlausible && sealedFrame && len < SilverFrameCodec.NonceSize + SilverFrameCodec.TagSize) headerPlausible = false;
                if (!headerPlausible)
                {
                    db.Drop(1);
                    ResyncDroppedBytes++;
                    continue;
                }

                int total = SilverFrameCodec.HeaderSize + (int)len;
                if (db.Len < total) return; // 等后续 TCP 段补齐

                if (sealedFrame)
                {
                    var header = new ReadOnlySpan<byte>(db.Buf, 0, SilverFrameCodec.HeaderSize);
                    var payload = new ReadOnlySpan<byte>(db.Buf, SilverFrameCodec.HeaderSize, (int)len);
                    if (!SilverNetCipher.TryDecryptFrame(header, payload, db.Key, out var plain))
                    {
                        // 帧头像样但 GCM 校验失败：位置错位（或混入了别的流），滑动 1 字节重找
                        db.Drop(1);
                        ResyncDroppedBytes++;
                        continue;
                    }
                    uint seq = SilverNetCipher.ReadSeq(payload);
                    db.Drop(total);
                    DecryptedFrames++;
                    PlaintextDecoded?.Invoke(db.FromClient, plain, ts);
                    if (type == (byte)SilverFrameType.Data && SilverMsgPkg.TryParse(plain, out uint cmd, out byte[] body))
                    {
                        MessageDecoded?.Invoke(new SilverNetMessage
                        {
                            FromClient = db.FromClient,
                            Cmd = cmd,
                            Body = body,
                            Seq = seq,
                            Timestamp = ts,
                        });
                    }
                    // 心跳（type6）明文为空或 12B 计数器，无需业务分发
                }
                else
                {
                    db.Drop(total);
                    HandshakeFrames++;
                }
            }
        }
    }

    /// <summary>UDP 通道原始帧（解密/明文解析见 <see cref="TrustSP.Services.Position.Silver.SilverUdpCipher"/>）。</summary>
    public sealed class SilverUdpDatagram
    {
        public ushort SrcPort { get; init; }
        public ushort DstPort { get; init; }
        public byte[] Payload { get; init; } = Array.Empty<byte>();
        public DateTimeOffset Timestamp { get; init; }
        /// <summary>是否本机→服务器方向（决定用 c2s 还是 s2c 密钥解密）。</summary>
        public bool FromClient { get; init; }
    }

    /// <summary>
    /// UDP 帧布局（2026-12-20 对 定位.pcapng 55 帧全量解密验证）：
    /// <c>[connid 8B][nonce 12B][密文][tag 16B]</c>，其中 nonce = seq u32 LE + 8 字节 0。
    /// connid 与 TCP 登录会话的 connid 相同（如 01ac9a7dcc0a378e），但 UDP 用的是独立密钥（≠ TCP 会话密钥）：
    /// 密钥在游戏进程内存的 UDP 连接对象里，connid-0x70=s2c、connid-0x50=c2s。AES-256-GCM、AAD=connid 8 字节。
    /// 完整的解密+明文解析统一走 <see cref="TrustSP.Services.Position.Silver.SilverUdpCipher"/>。
    /// </summary>
    public static class SilverUdpFrame
    {
        public const int HeaderSize = 8 + 2 + 10;
        public const int TagSize = 16;

        public static bool TryParse(ReadOnlySpan<byte> payload, out byte[] connId, out ushort seq, out byte[] cipherWithTag)
        {
            connId = Array.Empty<byte>();
            seq = 0;
            cipherWithTag = Array.Empty<byte>();
            if (payload.Length < HeaderSize + TagSize) return false;
            connId = payload.Slice(0, 8).ToArray();
            seq = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(8, 2));
            cipherWithTag = payload.Slice(HeaderSize).ToArray();
            return true;
        }
    }
}