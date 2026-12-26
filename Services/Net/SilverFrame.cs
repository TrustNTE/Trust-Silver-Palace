using System;
using System.Buffers.Binary;

namespace TrustSP.Services.Net
{
    /// <summary>白银之城 TCP 传输帧类型（取自解包 transport proto）。</summary>
    public enum SilverFrameType : byte
    {
        ClientHello = 1,
        ServerHello = 2,
        ClientFinished = 3,
        ServerFinished = 4,
        Data = 5,
        Heartbeat = 6,
    }

    public readonly struct SilverFrame
    {
        public readonly byte Type;
        public readonly byte[] Payload;
        public SilverFrame(byte type, byte[] payload) { Type = type; Payload = payload; }
    }

    /// <summary>
    /// 帧格式：<c>[u8 type][u32 BE payload_len][payload]</c>。
    /// 握手帧 (1-4) 承载 X25519 公钥/完成确认；数据帧 (5) 与心跳 (6) 的 payload 是
    /// <c>[12B nonce][密文][16B GCM tag]</c>，AAD 就是这 5 字节帧头。
    /// </summary>
    public static class SilverFrameCodec
    {
        public const int HeaderSize = 5;
        public const int NonceSize = 12;
        public const int TagSize = 16;
        /// <summary>单个帧上限：超过即认为流已错位（正常战斗帧最大 ~20KB）。</summary>
        public const int MaxPayload = 4 * 1024 * 1024;

        public static bool IsKnownType(byte t) => t >= (byte)SilverFrameType.ClientHello && t <= (byte)SilverFrameType.Heartbeat;

        /// <summary>
        /// 从缓冲区头部解析一帧。返回 true 时 consumed 为整帧（含 5B 头）的字节数；
        /// 数据不足返回 false 且 consumed=0（调用方继续等数据）。
        /// </summary>
        public static bool TryReadFrame(ReadOnlySpan<byte> buf, out SilverFrame frame, out int consumed)
        {
            frame = default;
            consumed = 0;
            if (buf.Length < HeaderSize) return false;
            byte type = buf[0];
            if (!IsKnownType(type)) return false; // 让上层走 resync
            uint len = BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(1, 4));
            if (len > MaxPayload) return false;
            if (buf.Length < HeaderSize + (int)len) return false;
            // 数据/心跳帧必须至少容纳 nonce+tag，否则是错位垃圾
            if ((type == (byte)SilverFrameType.Data || type == (byte)SilverFrameType.Heartbeat) && len < NonceSize + TagSize)
                return false;
            var payload = buf.Slice(HeaderSize, (int)len).ToArray();
            frame = new SilverFrame(type, payload);
            consumed = HeaderSize + (int)len;
            return true;
        }

        public static byte[] Build(byte type, ReadOnlySpan<byte> payload)
        {
            var frame = new byte[HeaderSize + payload.Length];
            frame[0] = type;
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(1, 4), (uint)payload.Length);
            payload.CopyTo(frame.AsSpan(HeaderSize));
            return frame;
        }
    }
}