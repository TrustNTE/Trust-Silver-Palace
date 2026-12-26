using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TrustSP.Models;
using TrustSP.Services.Interfaces;

namespace TrustSP.Services.Implementations
{
    /// <summary>兑奖码数据源：远端优先，本地 redeem-codes.json 兜底。</summary>
    public sealed class RedeemCodeService : IRedeemCodeService
    {
        private const string CodesJsonUrl = "https://raw.githubusercontent.com/TrustNTE/Trust-Silver-Palace/main/redeem-codes.json";
        private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
        private readonly HttpClient _httpClient;
        private readonly ILogService _log;
        private DateTime _lastRemoteErrorLogUtc = DateTime.MinValue;

        public RedeemCodeService(HttpClient httpClient, ILogService log)
        {
            _httpClient = httpClient;
            _httpClient.Timeout = TimeSpan.FromSeconds(10);
            _log = log;
        }

        public async Task<RedeemCodeFeed?> GetLatestFeedAsync(CancellationToken token = default)
        {
            try
            {
                using var response = await _httpClient.GetAsync(CodesJsonUrl, token);
                response.EnsureSuccessStatusCode();
                string json = await response.Content.ReadAsStringAsync(token);
                var remote = Parse(json);
                if (remote != null) return remote;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
            catch (Exception ex)
            {
                if (DateTime.UtcNow - _lastRemoteErrorLogUtc >= TimeSpan.FromMinutes(5))
                {
                    _lastRemoteErrorLogUtc = DateTime.UtcNow;
                    _log.LogDebug($"[自动兑换码] 远端兑奖码拉取失败，使用本地数据源：{ex.Message}");
                }
            }

            return LoadLocal(token);
        }

        private RedeemCodeFeed? LoadLocal(CancellationToken token)
        {
            try
            {
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "redeem-codes.json");
                if (!File.Exists(path)) return null;
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                string json = reader.ReadToEnd();
                token.ThrowIfCancellationRequested();
                return Parse(json);
            }
            catch (OperationCanceledException) { return null; }
            catch (Exception ex)
            {
                _log.LogWarning($"[自动兑换码] 本地 redeem-codes.json 读取失败：{ex.Message}");
                return null;
            }
        }

        private static RedeemCodeFeed? Parse(string json)
        {
            try
            {
                var feed = JsonSerializer.Deserialize<RedeemCodeFeed>(json, JsonOptions);
                if (feed == null) return null;
                feed.Items ??= new System.Collections.Generic.List<RedeemCodeItem>();
                foreach (var item in feed.Items)
                {
                    item.Codes ??= new System.Collections.Generic.List<string>();
                    if (string.IsNullOrWhiteSpace(item.Server)) item.Server = "CN";
                }
                if (feed.Items.Count > 20) feed.Items = feed.Items.GetRange(0, 20);
                feed.RefreshContentVersion();
                return feed;
            }
            catch (JsonException) { return null; }
        }
    }
}
