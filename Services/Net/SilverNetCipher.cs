using System;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace TrustSP.Services.Net
{
    /// <summary>
    /// 白银之城数据帧的 AES-256-GCM 加解密。
    /// 经实测 oracle 验证（登录抓包 247/247 帧、战斗抓包 262/262 帧全部通过 tag 校验）：
    ///   • key   = 256bit，来自游戏进程内存里的会话状态结构（s2c = state+0x00，c2s = state+0x20）
    ///   • nonce = payload 前 12 字节（= seq u32 LE + 8 个 0）
    ///   • AAD   = 原始 5 字节帧头（type + BE payload_len），必须逐字节等于抓到的帧头
    ///   • tag   = payload 末尾 16 字节（GCM 认证依赖它，因此解密失败几乎必然是密钥/方向不对，
    ///             这也是下面流同步 resync 能可靠工作的前提）
    /// </summary>
    public static class SilverNetCipher
    {
        public const int KeySize = 32;

        public static bool TryDecryptFrame(ReadOnlySpan<byte> header, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> key, out byte[] plaintext)
        {
            plaintext = Array.Empty<byte>();
            if (header.Length != SilverFrameCodec.HeaderSize) return false;
            if (key.Length != KeySize) return false;
            int ctLen = payload.Length - SilverFrameCodec.NonceSize - SilverFrameCodec.TagSize;
            if (ctLen < 0) return false;

            var nonce = payload.Slice(0, SilverFrameCodec.NonceSize);
            var cipher = payload.Slice(SilverFrameCodec.NonceSize, ctLen);
            var tag = payload.Slice(SilverFrameCodec.NonceSize + ctLen, SilverFrameCodec.TagSize);
            var plain = new byte[ctLen];
            try
            {
                using var gcm = new AesGcm(key, SilverFrameCodec.TagSize);
                gcm.Decrypt(nonce, cipher, tag, plain, header);
                plaintext = plain;
                return true;
            }
            catch (CryptographicException)
            {
                // tag 校验失败 = 密钥/方向不对或帧错位，属于正常的探测分支，不记日志
                return false;
            }
        }

        /// <summary>加密（仅用于回放校验/测试；正常客户端只做解密，不回写流量）。</summary>
        public static byte[] EncryptFrame(byte type, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> key, uint seq)
        {
            if (key.Length != KeySize) throw new ArgumentException("AES-256 key must be 32 bytes", nameof(key));
            int payloadLen = SilverFrameCodec.NonceSize + plaintext.Length + SilverFrameCodec.TagSize;
            var header = new byte[SilverFrameCodec.HeaderSize];
            header[0] = type;
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(1, 4), (uint)payloadLen);

            var payload = new byte[payloadLen];
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0, 4), seq);
            // payload[4..12) 保持 0 = nonce 后 8 字节
            var cipher = payload.AsSpan(SilverFrameCodec.NonceSize, plaintext.Length);
            var tag = payload.AsSpan(SilverFrameCodec.NonceSize + plaintext.Length, SilverFrameCodec.TagSize);
            using (var gcm = new AesGcm(key, SilverFrameCodec.TagSize))
            {
                gcm.Encrypt(payload.AsSpan(0, SilverFrameCodec.NonceSize), plaintext, cipher, tag, header);
            }
            var frame = new byte[SilverFrameCodec.HeaderSize + payloadLen];
            header.CopyTo(frame.AsSpan(0, SilverFrameCodec.HeaderSize));
            payload.CopyTo(frame.AsSpan(SilverFrameCodec.HeaderSize));
            return frame;
        }

        /// <summary>从 nonce 头读出序号（用于日志与去重）。</summary>
        public static uint ReadSeq(ReadOnlySpan<byte> payload)
        {
            if (payload.Length < 4) return 0;
            return BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4));
        }
    }
}