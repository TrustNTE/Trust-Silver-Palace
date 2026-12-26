using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace TrustSP.Models
{
    /// <summary>一组同一活动、同一区服的兑奖码。</summary>
    public sealed class RedeemCodeItem
    {
        public string Title { get; set; } = string.Empty;
        public List<string> Codes { get; set; } = new();
        public string Date { get; set; } = string.Empty;
        public string Server { get; set; } = "CN";
    }

    /// <summary>
    /// 顶部兑换窗口和实时触发共用的数据模型。
    /// ContentVersion 由实际兑奖码集合计算；远端只改版本号但没有新码时不会误触发。
    /// </summary>
    public sealed class RedeemCodeFeed
    {
        public string Version { get; set; } = string.Empty;
        public List<RedeemCodeItem> Items { get; set; } = new();

        [JsonIgnore]
        public string ContentVersion { get; private set; } = string.Empty;

        public void RefreshContentVersion()
        {
            string canonical = string.Join("|", Items
                .SelectMany(item => item.Codes)
                .Select(code => code.Trim().ToUpperInvariant())
                .Where(code => code.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(code => code, StringComparer.Ordinal));
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
            ContentVersion = Convert.ToHexString(hash);
        }

        public IReadOnlyList<string> GetDistinctCodes()
        {
            return Items.SelectMany(item => item.Codes)
                .Select(code => code.Trim())
                .Where(code => code.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }
}
