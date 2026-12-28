using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TrustSP.Helpers
{
    /// <summary>
    /// 无第三方依赖的更新清单令牌：HMAC-SHA256 签名 + 过期时间 + HTTPS/域名白名单。
    /// 主程序与更新器内置同一密钥；发布时只需替换密钥常量即可轮换。
    /// </summary>
    public static class UpdateToken
    {
        internal const string SharedKeyHex = "174825b75d8a6d0258112f6a3e2897f08647f925ae3a88b382a7a6b17c0d1b09";
        private static readonly byte[] Key = Convert.FromHexString(SharedKeyHex);

        private static readonly string[] AllowedHosts =
        {
            "github.com", "raw.githubusercontent.com", "objects.githubusercontent.com",
            "release-assets.githubusercontent.com", "mirrorchyan.com", "api.mirrorchyan.com",
            // CNB 旁路清单通道：增量清单与变化文件都放在 CNB updates 分支
            "cnb.cool"
        };

        private static readonly string[] AllowedSuffixes =
        {
            ".githubusercontent.com", ".mirrorchyan.com", ".myqcloud.com", ".tencentcos.cn"
        };

        public sealed class Payload
        {
            public string V { get; set; } = string.Empty;
            public string U { get; set; } = string.Empty;
            public string S { get; set; } = string.Empty;
            public long E { get; set; }
        }

        public static string Create(string version, string url, string sha256, TimeSpan lifetime)
        {
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
                throw new ArgumentException("更新地址不是有效的绝对 URL。");
            if (uri.Scheme != Uri.UriSchemeHttps)
                throw new ArgumentException("更新地址必须使用 HTTPS。");
            if (!IsAllowedHost(uri.Host))
                throw new ArgumentException("更新地址主机不在白名单内。");
            if (!IsValidSha256(sha256))
                throw new ArgumentException("缺少有效的 SHA256 校验值。");

            var payload = new Payload
            {
                V = version ?? string.Empty,
                U = url,
                S = sha256.ToLowerInvariant(),
                E = DateTimeOffset.UtcNow.Add(lifetime).ToUnixTimeSeconds()
            };
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(payload);
            byte[] mac = HMACSHA256.HashData(Key, data);
            return Base64Url(data) + "." + Base64Url(mac);
        }

        public static bool TryParse(string? token, out Payload payload, out string error)
        {
            payload = new Payload();
            error = string.Empty;
            try
            {
                if (string.IsNullOrWhiteSpace(token))
                {
                    error = "缺少更新清单令牌，请从主程序启动更新。";
                    return false;
                }

                string[] parts = token.Split('.');
                if (parts.Length != 2)
                {
                    error = "更新清单令牌格式错误。";
                    return false;
                }

                byte[] data = FromBase64Url(parts[0]);
                byte[] mac = FromBase64Url(parts[1]);
                byte[] expected = HMACSHA256.HashData(Key, data);
                if (!CryptographicOperations.FixedTimeEquals(mac, expected))
                {
                    error = "更新清单签名校验失败，已中止更新。";
                    return false;
                }

                var parsed = JsonSerializer.Deserialize<Payload>(data);
                if (parsed == null)
                {
                    error = "更新清单为空。";
                    return false;
                }
                if (parsed.E <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                {
                    error = "更新清单已过期，请重新检查更新。";
                    return false;
                }
                if (!IsValidSha256(parsed.S))
                {
                    error = "更新清单中的 SHA256 非法。";
                    return false;
                }
                if (!Uri.TryCreate(parsed.U, UriKind.Absolute, out var uri)
                    || uri.Scheme != Uri.UriSchemeHttps || !IsAllowedHost(uri.Host))
                {
                    error = "更新清单中的下载地址不合法。";
                    return false;
                }

                payload = parsed;
                return true;
            }
            catch (Exception ex)
            {
                error = "解析更新清单失败：" + ex.Message;
                return false;
            }
        }

        public static bool IsValidSha256(string? value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length != 64) return false;
            foreach (char c in value)
                if (!Uri.IsHexDigit(c)) return false;
            return true;
        }

        private static bool IsAllowedHost(string host)
        {
            foreach (var h in AllowedHosts)
                if (string.Equals(host, h, StringComparison.OrdinalIgnoreCase)) return true;
            foreach (var s in AllowedSuffixes)
                if (host.EndsWith(s, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static string Base64Url(byte[] bytes) =>
            Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static byte[] FromBase64Url(string text)
        {
            string s = text.Replace('-', '+').Replace('_', '/');
            switch (s.Length % 4)
            {
                case 2: s += "=="; break;
                case 3: s += "="; break;
            }
            return Convert.FromBase64String(s);
        }
    }
}
