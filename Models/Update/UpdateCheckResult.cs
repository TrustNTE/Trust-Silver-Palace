namespace TrustSP.Models.Update
{
    /// <summary>
    /// 检查更新后的结构化结果，供调用方决定如何展示。
    /// </summary>
    public sealed class UpdateCheckResult
    {
        /// <summary>
        /// 远端最新版本号。
        /// </summary>
        public string RemoteVersion { get; init; } = string.Empty;

        /// <summary>
        /// 当前本地版本号。
        /// </summary>
        public string CurrentVersion { get; init; } = string.Empty;

        /// <summary>
        /// 远端发布的更新说明。
        /// </summary>
        public string ReleaseNote { get; init; } = string.Empty;

        public string? TencentUrl { get; init; }
        /// <summary>
        /// 默认更新包下载地址（GitHub 渠道；兼容旧调用方）。
        /// </summary>
        public string? DownloadUrl { get; init; }

        /// <summary>
        /// 更新包 SHA256 校验值（各渠道整包为同一构建产物）。
        /// </summary>
        public string? Sha256 { get; init; }

        /// <summary>
        /// 默认文件级增量清单地址（GitHub 渠道；兼容旧调用方）。
        /// </summary>
        public string? ManifestUrl { get; init; }

        /// <summary>
        /// 默认增量清单 SHA256，由签名令牌锁定。
        /// </summary>
        public string? ManifestSha256 { get; init; }

        /// <summary>
        /// GitHub 渠道的完整更新包下载地址。
        /// </summary>
        public string? GithubDownloadUrl { get; init; }

        /// <summary>
        /// GitHub 渠道的文件级增量清单地址。
        /// </summary>
        public string? GithubManifestUrl { get; init; }

        /// <summary>
        /// GitHub 渠道的增量清单 SHA256。
        /// </summary>
        public string? GithubManifestSha256 { get; init; }

        /// <summary>
        /// CNB 国内镜像渠道的完整更新包下载地址。
        /// </summary>
        public string? CnbDownloadUrl { get; init; }

        /// <summary>
        /// CNB 国内镜像渠道的文件级增量清单地址。
        /// </summary>
        public string? CnbManifestUrl { get; init; }

        /// <summary>
        /// CNB 国内镜像渠道的增量清单 SHA256。
        /// </summary>
        public string? CnbManifestSha256 { get; init; }

        /// <summary>
        /// 触发本次检查的选项。
        /// </summary>
        public UpdateOption Option { get; init; } = new();

        /// <summary>
        /// 是否需要向用户弹窗提示。false 表示已是最新或用户已忽略该版本。
        /// </summary>
        public bool NeedPrompt { get; init; }

        /// <summary>
        /// 是否需要向用户显示"已是最新版本"信息。仅在手动触发且无新版本时为 true。
        /// </summary>
        public bool ShowUpToDateMessage { get; init; }
    }
}