using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using TrustSP.Helpers;
using TrustSP.Models.Update;
using TrustSP.Services;
using TrustSP.Services.Interfaces;
using TrustSP.Views.Windows;

namespace TrustSP.ViewModels
{
    public partial class CheckUpdateWindowViewModel : ObservableObject
    {
        private readonly UpdateService _updateService;
        private readonly IConfigService _configService;
        private readonly IDialogService _dialogService;
        private readonly IWindowService _windowService;
        private readonly string _remoteVersion;
        private readonly string? _sha256;
        private readonly string? _githubDownloadUrl;
        private readonly string? _githubManifestUrl;
        private readonly string? _githubManifestSha256;
        private readonly string? _cnbDownloadUrl;
        private readonly string? _cnbManifestUrl;
        private readonly string? _cnbManifestSha256;

        [ObservableProperty]
        private string _windowTitle = string.Empty;

        [ObservableProperty]
        private string _releaseNote = string.Empty;

        public bool? DialogResult { get; private set; }

        public event EventHandler? CloseRequested;
        public event EventHandler? CloseApplicationRequested;

        public CheckUpdateWindowViewModel(
            UpdateCheckResult result,
            UpdateService updateService,
            IConfigService configService,
            IDialogService dialogService,
            IWindowService windowService)
        {
            _remoteVersion = result.RemoteVersion;
            _sha256 = result.Sha256;
            _githubDownloadUrl = result.GithubDownloadUrl ?? result.DownloadUrl;
            _githubManifestUrl = result.GithubManifestUrl ?? result.ManifestUrl;
            _githubManifestSha256 = result.GithubManifestSha256 ?? result.ManifestSha256;
            _cnbDownloadUrl = result.CnbDownloadUrl;
            _cnbManifestUrl = result.CnbManifestUrl;
            _cnbManifestSha256 = result.CnbManifestSha256;
            _updateService = updateService;
            _configService = configService;
            _dialogService = dialogService;
            _windowService = windowService;

            WindowTitle = $"TrustSP ! 发现新版本 {result.RemoteVersion}";
            string finalReleaseNote = result.ReleaseNote;
            string localTxtPath = Path.Combine(AppContext.BaseDirectory, "Assets", "TrustSP.update.txt");
            if (File.Exists(localTxtPath))
            {
                try { finalReleaseNote = File.ReadAllText(localTxtPath); } catch { }
            }
            ReleaseNote = string.IsNullOrWhiteSpace(finalReleaseNote)
                ? "更新内容：\n暂无详细说明。"
                : $"更新内容：\n{finalReleaseNote}";
        }

        // ===== GitHub 更新：只使用 GitHub 清单与 GitHub 整包 =====
        [RelayCommand]
        private async Task UpdateFromGithubAsync()
        {
            bool confirmed = await _dialogService.ShowConfirmAsync("警告", "国外服务器下载可能较慢，确定继续吗？");
            if (!confirmed) return;
            string args;
            try { args = BuildUpdaterArgs("github", _githubDownloadUrl, _githubManifestUrl, _githubManifestSha256); }
            catch (Exception ex) { await _dialogService.ShowInfoAsync("错误", ex.Message); return; }
            if (_updateService.TryLaunchUpdater(args, out string? error))
                CloseApplicationRequested?.Invoke(this, EventArgs.Empty);
            else
                await _dialogService.ShowInfoAsync("错误", error ?? "启动更新程序失败！");
        }

        // ===== CNB 国内镜像更新：优先走 CNB 清单增量，失败回退 CNB 整包 =====
        [RelayCommand]
        private async Task UpdateFromCnbAsync()
        {
            if (!HasCnbChannel())
            {
                await _dialogService.ShowInfoAsync("提示", "当前版本未配置 CNB 更新渠道，请使用其他方式更新。");
                return;
            }

            bool confirmed = await _dialogService.ShowConfirmAsync(
                "CNB 更新",
                "将从 CNB 国内镜像更新，优先只下载变化的文件，失败时自动回退完整包。确定继续吗？");
            if (!confirmed) return;

            string args;
            try { args = BuildUpdaterArgs("cnb", _cnbDownloadUrl, _cnbManifestUrl, _cnbManifestSha256); }
            catch (Exception ex) { await _dialogService.ShowInfoAsync("错误", ex.Message); return; }
            if (_updateService.TryLaunchUpdater(args, out string? error))
                CloseApplicationRequested?.Invoke(this, EventArgs.Empty);
            else
                await _dialogService.ShowInfoAsync("错误", error ?? "启动更新程序失败！");
        }

        private bool HasCnbChannel()
        {
            bool hasManifest = !string.IsNullOrWhiteSpace(_cnbManifestUrl)
                && UpdateToken.IsValidSha256(_cnbManifestSha256);
            bool hasFullPackage = !string.IsNullOrWhiteSpace(_cnbDownloadUrl)
                && UpdateToken.IsValidSha256(_sha256);
            return hasManifest || hasFullPackage;
        }

        // ===== Mirror酱 更新：声明 → CDK 输入 → 校验 → 启动更新器 =====
        [RelayCommand]
        private async Task UpdateFromMirrorAsync()
        {
            // 1. 声明弹窗
            if (!_windowService.ShowMirrorDisclaimerDialog()) return;

            // 2. CDK 输入弹窗
            string? cdk = _windowService.ShowMirrorCdkInputDialog();
            if (string.IsNullOrWhiteSpace(cdk)) return;

            // 3. 调 Mirror酱 接口
            MirrorChyanResponse resp;
            try { resp = await _updateService.CheckMirrorAsync(cdk); }
            catch (TimeoutException tex) { await _dialogService.ShowInfoAsync("错误", tex.Message); return; }
            catch (Exception ex) { await _dialogService.ShowInfoAsync("错误", $"查询 Mirror酱 失败：{ex.Message}"); return; }

            if (resp.Code != 0)
            {
                await _dialogService.ShowInfoAsync("提示", $"Mirror酱：{resp.Msg}（code={resp.Code}）");
                return;
            }

            var data = resp.Data;
            if (data == null || string.IsNullOrWhiteSpace(data.VersionName))
            {
                await _dialogService.ShowInfoAsync("提示", "Mirror酱 未返回版本号，请稍后重试。");
                return;
            }

            // 去掉 v 前缀后比较，Mirror酱 版本不得低于弹窗目标版本
            string mirrorVer = data.VersionName.TrimStart('v', 'V');
            string remoteVer = _remoteVersion.TrimStart('v', 'V');
            if (Global.IsNewVersion(remoteVer, mirrorVer))
            {
                await _dialogService.ShowInfoAsync("提示", $"Mirror酱尚未同步到 {remoteVer}，当前镜像版本：{mirrorVer}。");
                return;
            }
            if (string.IsNullOrWhiteSpace(data.Url))
            {
                await _dialogService.ShowInfoAsync("提示", "CDK 无效、已过期或次数用尽，未获取到下载地址。");
                return;
            }
            if (string.IsNullOrWhiteSpace(data.Sha256))
            {
                await _dialogService.ShowInfoAsync("提示", "下载地址或校验值缺失，已取消更新。");
                return;
            }
            if (!string.Equals(data.UpdateType, "full", StringComparison.OrdinalIgnoreCase))
            {
                await _dialogService.ShowInfoAsync("提示", "Mirror酱 当前提供的是增量包，本版本暂不支持，请使用 CNB 或 GitHub 更新。");
                return;
            }

            // 4. 复用现有更新器：CDK 不传给更新器，URL/SHA256 打包进带签名的清单令牌
            string args;
            try
            {
                string manifest = UpdateToken.Create(mirrorVer, data.Url, data.Sha256, TimeSpan.FromMinutes(30));
                args = $"-I --source mirror --manifest=\"{manifest}\"";
            }
            catch (Exception ex)
            {
                await _dialogService.ShowInfoAsync("错误", ex.Message);
                return;
            }

            if (_updateService.TryLaunchUpdater(args, out string? error))
                CloseApplicationRequested?.Invoke(this, EventArgs.Empty);
            else
                await _dialogService.ShowInfoAsync("错误", error ?? "启动更新程序失败！");
        }

        // ===== 网盘 / QQ 群 / 跳过 / 忽略 / 取消 =====
        [RelayCommand]
        // 蓝奏云分享链接更新为新版地址（https://www.ilanzou.com/s/Wu1ypoHc1），避免旧链接失效导致下载入口不可用
        private void OpenLanZou() => Process.Start(new ProcessStartInfo("https://www.ilanzou.com/s/Wu1ypoHc1") { UseShellExecute = true });

        [RelayCommand]
        private void OpenQuark() => Process.Start(new ProcessStartInfo("https://pan.quark.cn/s/efefad6d7475") { UseShellExecute = true });

        [RelayCommand]
        private void OpenBaidu() => Process.Start(new ProcessStartInfo("https://pan.baidu.com/s/1qGPoVe8ODdm3_Chkh7Iasw?pwd=ibrz") { UseShellExecute = true });

        [RelayCommand]
        private void JoinQQGroup()
        {
            try
            {
                string htmlPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "Docs", "Web", "Nte_QQGroup.html");
                if (System.IO.File.Exists(htmlPath))
                    Process.Start(new ProcessStartInfo(htmlPath) { UseShellExecute = true });
                else
                    // 兜底链接与交流社区页保持一致：官方加群链接（1140863015 群）
                    Process.Start(new ProcessStartInfo("https://qm.qq.com/q/LOFjdqvQI2") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                _ = _dialogService.ShowInfoAsync("提示", $"无法打开群组页面: {ex.Message}");
            }
        }

        [RelayCommand]
        private void SkipVersion()
        {
            DialogResult = false;
            CloseRequested?.Invoke(this, EventArgs.Empty);
        }

        [RelayCommand]
        private void IgnoreVersion()
        {
            _configService.Update(c => c.NotShowNewVersionNoticeEndVersion = _remoteVersion);
            DialogResult = false;
            CloseRequested?.Invoke(this, EventArgs.Empty);
        }

        [RelayCommand]
        private void Cancel()
        {
            DialogResult = false;
            CloseRequested?.Invoke(this, EventArgs.Empty);
        }

        private string BuildUpdaterArgs(string source, string? downloadUrl, string? manifestUrl, string? manifestSha256)
        {
            // 优先走文件级增量：把对应渠道的清单地址和清单哈希放进签名令牌，更新器按清单只下载变化的文件；
            // 清单缺失或不合法时，只回退到同一渠道的整包 zip，不跨渠道
            if (!string.IsNullOrWhiteSpace(manifestUrl) && UpdateToken.IsValidSha256(manifestSha256))
            {
                try
                {
                    string manifestToken = UpdateToken.Create(_remoteVersion, manifestUrl!, manifestSha256!, TimeSpan.FromMinutes(30));
                    return $"-I --source {source} --manifest=\"{manifestToken}\"";
                }
                catch (ArgumentException)
                {
                    // 清单地址不在白名单或格式非法时，继续尝试同渠道整包
                }
            }

            if (string.IsNullOrWhiteSpace(downloadUrl) || !UpdateToken.IsValidSha256(_sha256))
                throw new InvalidOperationException("更新地址或 SHA256 校验值缺失，已取消更新。");

            string manifest = UpdateToken.Create(_remoteVersion, downloadUrl, _sha256!, TimeSpan.FromMinutes(30));
            return $"-I --source {source} --manifest=\"{manifest}\"";
        }
    }
}
