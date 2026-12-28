using System;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using TrustSP.Helpers;
using TrustSP.Models.Update;
using TrustSP.Services.Interfaces;

namespace TrustSP.Services
{
    public class UpdateService
    {
        private readonly HttpClient _httpClient;
        private readonly IConfigService _configService;
        private const string NoticeUrl = "https://raw.githubusercontent.com/TrustNTE/Trust-Silver-Palace/main/notice.json";

        // 更新器哈希不再写死在源码里：CI 先编更新器、算哈希，再把哈希作为编译参数
        // (-p:UpdaterSha256) 注入程序集元数据。见 GetPinnedUpdaterHash()。

        // Mirror酱：一期只支持全量 ZIP（os=win / arch 留空 / channel=stable）
        private const string MirrorApiUrl =
            "https://mirrorchyan.com/api/resources/TrustSP/latest?current_version=&os=win&arch=&channel=stable&user_agent=TrustSP&cdk={0}";

        public UpdateService(IConfigService configService)
        {
            _configService = configService;
            _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            _httpClient.DefaultRequestHeaders.Add("User-Agent", "TrustSP-Updater");
        }

        // 从程序集元数据读取 CI 构建期注入的更新器哈希。
        // 本地开发构建没有注入（csproj 在 UpdaterSha256 为空时不生成该特性），返回 null 表示跳过校验；
        // 发布构建始终带有此特性，此时校验为强制、失败即拒绝启动更新器（fail-closed）。
        private static string? GetPinnedUpdaterHash()
        {
            var attr = typeof(UpdateService).Assembly
                .GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(a => a.Key == "UpdaterSha256");
            return string.IsNullOrWhiteSpace(attr?.Value) ? null : attr!.Value;
        }

        private static string GetCurrentVersion()
        {
            var version = Assembly.GetExecutingAssembly().GetName().Version;
            if (version == null) return "0.0.1";
            return $"{version.Major}.{version.Minor}.{version.Build}";
        }

        public async Task<UpdateCheckResult> CheckUpdateAsync(UpdateOption option)
        {
            try
            {
                var (remoteVersion, releaseNote, downloadUrl, sha256, manifestUrl, manifestSha256) = await GetLatestVersionInfoAsync(option);
                string currentVersion = GetCurrentVersion();

                if (string.IsNullOrEmpty(remoteVersion))
                {
                    return new UpdateCheckResult
                    {
                        CurrentVersion = currentVersion,
                        Option = option,
                        NeedPrompt = false,
                        ShowUpToDateMessage = option.Trigger == UpdateTrigger.Manual
                    };
                }

                if (!Global.IsNewVersion(remoteVersion, currentVersion))
                {
                    return new UpdateCheckResult
                    {
                        RemoteVersion = remoteVersion,
                        CurrentVersion = currentVersion,
                        ReleaseNote = releaseNote ?? string.Empty,
                        DownloadUrl = downloadUrl,
                        Sha256 = sha256,
                        ManifestUrl = manifestUrl,
                        ManifestSha256 = manifestSha256,
                        Option = option,
                        NeedPrompt = false,
                        ShowUpToDateMessage = option.Trigger == UpdateTrigger.Manual
                    };
                }

                bool needPrompt = true;
                if (option.Trigger == UpdateTrigger.Auto)
                {
                    var config = _configService.Load();
                    if (!string.IsNullOrEmpty(config.NotShowNewVersionNoticeEndVersion)
                        && !Global.IsNewVersion(remoteVersion, config.NotShowNewVersionNoticeEndVersion))
                    {
                        needPrompt = false;
                    }
                }

                return new UpdateCheckResult
                {
                    RemoteVersion = remoteVersion,
                    CurrentVersion = currentVersion,
                    ReleaseNote = releaseNote ?? string.Empty,
                    DownloadUrl = downloadUrl,
                    Sha256 = sha256,
                    ManifestUrl = manifestUrl,
                    ManifestSha256 = manifestSha256,
                    Option = option,
                    NeedPrompt = needPrompt,
                    ShowUpToDateMessage = false
                };
            }
            catch (TaskCanceledException)
            {
                throw new TimeoutException("连接更新服务器超时，请检查网络连接。");
            }
        }

        private async Task<(string? version, string? releaseNote, string? downloadUrl, string? sha256, string? manifestUrl, string? manifestSha256)> GetLatestVersionInfoAsync(UpdateOption option)
        {
            try
            {
                var response = await _httpClient.GetStringAsync(NoticeUrl);
                using var doc = JsonDocument.Parse(response);
                var root = doc.RootElement;

                int gray = root.TryGetProperty("gray", out var grayProp) && grayProp.ValueKind == JsonValueKind.Number
                    ? grayProp.GetInt32()
                    : 100;
                if (gray < 100)
                {
                    string deviceId = DeviceIdHelper.GetDeviceId();
                    var hash = MD5.HashData(Encoding.UTF8.GetBytes(deviceId));
                    var bucket = BitConverter.ToUInt32(hash, 0) % 100;
                    if (bucket >= gray) return (null, null, null, null, null, null);
                }

                string version = root.GetProperty("version").GetString() ?? "";
                string releaseNote = "";
                if (root.TryGetProperty("release_note", out var noteProp))
                {
                    releaseNote = noteProp.GetString() ?? "";
                }

                string? downloadUrl = null;
                if (root.TryGetProperty("download_url_template", out var urlProp))
                {
                    downloadUrl = urlProp.GetString()?.Replace("{version}", version);
                }

                string? sha256 = null;
                if (root.TryGetProperty("sha256", out var shaProp)
                    && shaProp.ValueKind == JsonValueKind.Object
                    && shaProp.TryGetProperty(version, out var versionSha))
                {
                    sha256 = versionSha.GetString();
                }

                // 文件级增量清单：优先走 CNB 旁路清单（国内镜像通道）；
                // 老客户端只认 manifest_url_template，因此 notice 里仍保留一份 GitHub 镜像清单字段给它
                string? manifestUrl = null;
                string? manifestSha256 = null;
                if (root.TryGetProperty("cnb_manifest_url_template", out var cnbManifestUrlProp)
                    && root.TryGetProperty("cnb_manifest_sha256", out var cnbManifestShaProp)
                    && cnbManifestShaProp.ValueKind == JsonValueKind.Object
                    && cnbManifestShaProp.TryGetProperty(version, out var cnbVersionSha))
                {
                    manifestUrl = cnbManifestUrlProp.GetString()?.Replace("{version}", version);
                    manifestSha256 = cnbVersionSha.GetString();
                }
                if (string.IsNullOrWhiteSpace(manifestUrl) || !UpdateToken.IsValidSha256(manifestSha256))
                {
                    manifestUrl = root.TryGetProperty("manifest_url_template", out var manifestUrlProp)
                        ? manifestUrlProp.GetString()?.Replace("{version}", version)
                        : null;
                    manifestSha256 = root.TryGetProperty("manifest_sha256", out var manifestShaProp)
                        && manifestShaProp.ValueKind == JsonValueKind.Object
                        && manifestShaProp.TryGetProperty(version, out var manifestVersionSha)
                        ? manifestVersionSha.GetString()
                        : null;
                }

                return (version, releaseNote, downloadUrl, sha256, manifestUrl, manifestSha256);
            }
            catch (TaskCanceledException)
            {
                throw new TimeoutException("连接更新服务器超时，请检查网络连接。");
            }
        }

        // ===== Mirror酱 =====
        // 注意：Mirror酱 在 HTTP 403 / 404 等状态下也会返回 JSON 错误体（code=7001~7005 等），
        // 不能用 GetStringAsync（HTTP 非 2xx 直接抛 HttpRequestException，读不到 body），
        // 必须先 GetAsync 再 ReadAsStringAsync，统一交给 ViewModel 按 code/msg 提示。
        public async Task<MirrorChyanResponse> CheckMirrorAsync(string cdk)
        {
            string url = string.Format(MirrorApiUrl, Uri.EscapeDataString(cdk));
            try
            {
                using var resp = await _httpClient.GetAsync(url);
                string body = await resp.Content.ReadAsStringAsync();

                MirrorChyanResponse? parsed;
                try
                {
                    parsed = JsonSerializer.Deserialize<MirrorChyanResponse>(body,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                }
                catch (JsonException)
                {
                    throw new Exception($"Mirror酱 返回数据无法解析 (HTTP {(int)resp.StatusCode})。");
                }

                return parsed ?? throw new Exception("Mirror酱 返回空数据。");
            }
            catch (TaskCanceledException)
            {
                throw new TimeoutException("连接 Mirror酱 服务器超时，请检查网络连接。");
            }
        }

        public bool TryLaunchUpdater(string baseArgs, out string? error)
        {
            error = null;
            var updaterPath = Path.Combine(AppContext.BaseDirectory, "TrustSP.update.exe");
            if (!File.Exists(updaterPath))
            {
                error = "更新程序不存在，请重新下载完整安装包。";
                return false;
            }

            // 只有发布构建（CI 注入了 UpdaterSha256）才做更新器哈希校验；
            // 本地开发构建没有注入值，跳过——否则写死任何常量都会随每次编译漂移而死锁。
            var pinned = GetPinnedUpdaterHash();
            if (pinned is not null)
            {
                try
                {
                    using var sha = SHA256.Create();
                    using var fs = File.OpenRead(updaterPath);
                    string actual = Convert.ToHexString(sha.ComputeHash(fs));
                    if (!string.Equals(actual, pinned, StringComparison.OrdinalIgnoreCase))
                    {
                        error = "更新程序校验失败，请重新下载完整安装包。";
                        return false;
                    }
                }
                catch (Exception ex)
                {
                    error = $"无法校验更新程序：{ex.Message}";
                    return false;
                }
            }

            string fullArgs = $"{baseArgs} --restart-from-pid={Environment.ProcessId}";

            try
            {
                var psi = new ProcessStartInfo(updaterPath, fullArgs)
                {
                    UseShellExecute = false,
                    WorkingDirectory = AppContext.BaseDirectory
                };
                using var proc = Process.Start(psi);
                if (proc == null || proc.HasExited)
                {
                    error = "更新程序启动失败！";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = $"启动更新程序失败：{ex.Message}";
                return false;
            }
        }
    }
}
