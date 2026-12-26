using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace TrustSP.Update
{
    class Program
    {
        private const string UpdaterExeName = "TrustSP.update.exe";

        // 更新器是稳定引导器，永不自我替换：一旦自更新成功，新 exe 哈希会与主程序内置的
        // pin 常量不一致，旧版主程序将永久拒绝拉起更新器（更新通道静默死亡）。
        private static readonly string[] SkipFileNames =
        {
            "config.json",
            UpdaterExeName,
            "TrustSP.update.pdb"
        };

        private static readonly string[] SkipDirNames =
        {
            "Logs", "log", "UserData", "Data"
        };

        private static Mutex? _mutex;
        private static readonly CancellationTokenSource _cts = new();
        private static string _logPath = string.Empty;

        public static string? GithubUrl { get; private set; }
        public static string? TencentUrl { get; private set; }
        public static string? ExpectedSha256 { get; private set; }
        public static string? TargetVersion { get; private set; }
        public static string SelectedUrl { get; set; } = string.Empty;
        public static CancellationToken CancelToken => _cts.Token;

        public static void CancelUpdate()
        {
            try { _cts.Cancel(); } catch { }
        }

        public static void ReleaseMutex() => _mutex?.Dispose();

        // 不能放在 %LocalAppData%\TrustSP：setup.iss 的 {app} 正是该目录，卸载会删掉备份。
        // ProgramData 是全机共享的：按安装路径哈希分子目录，避免多份安装互相覆盖备份/日志。
        private static string WorkRoot = string.Empty;

        private static string BuildWorkRoot()
        {
            string dir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string appId = Convert.ToHexString(SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(dir)))[..12];
            string root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "TrustSP", appId);

            // 逐级检测重解析点：低权限进程抢先创建 junction 时拒绝写入。
            string cursor = Path.GetDirectoryName(root)!;
            while (!string.IsNullOrEmpty(cursor) && cursor.Length >= 3)
            {
                if (Directory.Exists(cursor) &&
                    (File.GetAttributes(cursor) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("更新工作目录被重定向，已拒绝写入。");
                var parent = Path.GetDirectoryName(cursor);
                if (parent == cursor) break;
                cursor = parent!;
            }
            Directory.CreateDirectory(root);
            return root;
        }

        public static async Task Start(string[] args)
        {
            bool createdNew;
            try
            {
                _mutex = new Mutex(true, @"Global\TrustSP_Update_Lock", out createdNew);
            }
            catch (UnauthorizedAccessException)
            {
                _mutex = new Mutex(true, @"Local\TrustSP_Update_Lock", out createdNew);
            }
            if (!createdNew)
            {
                MessageBox.Show("更新程序已经在运行中。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                Application.Current.Shutdown();
                return;
            }

            try
            {
                WorkRoot = BuildWorkRoot();
            }
            catch (Exception ex)
            {
                MessageBox.Show("无法初始化更新工作目录：" + ex.Message, "更新程序", MessageBoxButton.OK, MessageBoxImage.Error);
                Application.Current.Shutdown();
                return;
            }

            Log("Updater 启动。参数：" + string.Join(" ", args));

            var win = new UpdateWindow();
            Application.Current.MainWindow = win;
            win.Show();

            try
            {
                var p = ParseArgs(args);

#if DEBUG
                if (UpdateToken.TryParse(p.ManifestToken, out var debugPayload, out _))
                {
                    GithubUrl = debugPayload.U;
                    ExpectedSha256 = debugPayload.S;
                    TargetVersion = debugPayload.V;
                }
                else
                {
                    GithubUrl = p.GithubUrl ?? p.DownloadUrl;
                    TencentUrl = p.TencentUrl;
                    ExpectedSha256 = p.Sha256;
                }
#else
                if (!UpdateToken.TryParse(p.ManifestToken, out var payload, out string manifestError))
                {
                    Log("清单校验失败：" + manifestError);
                    win.UpdateStatus(manifestError, isError: true);
                    win.SetCloseOnly();
                    return;
                }
                GithubUrl = payload.U;
                ExpectedSha256 = payload.S;
                TargetVersion = payload.V;
#endif
                SelectedUrl = GithubUrl ?? TencentUrl ?? string.Empty;

                if (string.IsNullOrWhiteSpace(SelectedUrl))
                {
                    Log("未提供有效的更新地址。");
                    win.UpdateStatus("未获取到有效的更新地址，请从主程序启动。", isError: true);
                    win.SetCloseOnly();
                    return;
                }

                if (!UpdateToken.IsValidSha256(ExpectedSha256))
                {
                    win.UpdateStatus("更新清单缺少有效的 SHA256，已中止更新。", isError: true);
                    win.SetCloseOnly();
                    return;
                }

                if (!await WaitMainExitedAsync(p.RestartFromPid))
                {
                    Log("主程序或子进程未在 45 秒内退出，中止更新。");
                    win.UpdateStatus("主程序或其子进程仍在运行，请完全退出 TrustSP 后重试。", isError: true);
                    win.SetCloseOnly();
                    return;
                }

                win.InitSources(GithubUrl, TencentUrl, (url) => SelectedUrl = url);
                if (string.IsNullOrWhiteSpace(TencentUrl))
                {
                    win.BeginUpdate();
                }
                else
                {
                    win.UpdateStatus("请选择安装源后点击更新");
                }
            }
            catch (Exception ex)
            {
                Log("初始化致命错误：" + ex);
                win.UpdateStatus($"初始化失败：{ex.Message}", isError: true);
                win.SetCloseOnly();
            }
        }

        public static async Task<bool> StartUpdateAsync(UpdateWindow win)
        {
            string tempRoot = Path.Combine(WorkRoot, "UpdateTemp", $"_update_{Guid.NewGuid():N}");
            string backupDir = Path.Combine(WorkRoot, "UpdateBackup", DateTime.Now.ToString("yyyyMMdd_HHmmss"));
            var journal = new List<FileAction>();

            try
            {
                CancelToken.ThrowIfCancellationRequested();

                if (!UpdateToken.IsValidSha256(ExpectedSha256))
                    throw new Exception("缺少有效的 SHA256 校验值，已中止更新。");

                string zipPath = Path.Combine(tempRoot, "update.zip");
                string extractDir = Path.Combine(tempRoot, "extract");
                Directory.CreateDirectory(tempRoot);
                Directory.CreateDirectory(backupDir);

                string? sourceDir = null;

                // 清单令牌（URL 以 .json 结尾）走文件级增量：按清单逐个比对本地哈希，只下载变化的文件。
                // 清单本身的 SHA256 已由主程序的签名令牌锁定；增量任一步失败都回退到清单里的完整 zip，
                // 保证玩家最终一定能更新成功，不会卡在半路。
                if (IsManifestUrl(SelectedUrl))
                {
                    UpdateManifest manifest = await DownloadAndVerifyManifestAsync(SelectedUrl, ExpectedSha256!, tempRoot, win, CancelToken);
                    try
                    {
                        sourceDir = await PrepareIncrementalSourceDirAsync(manifest, extractDir, win, CancelToken);
                        if (sourceDir == null)
                        {
                            Log("增量比对完成：本地文件已与清单一致，无需替换。");
                            win.UpdateStatus("当前文件已是最新版本");
                            win.UpdateProgress(100);
                            win.ShowDoneState(false, manifest.Version ?? TargetVersion);
                            try { Directory.Delete(tempRoot, true); } catch { }
                            return true;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Log("增量更新失败，回退完整包：" + ex);
                        win.UpdateStatus("增量下载失败，正在切换完整包...");
                        if (manifest.Full == null
                            || !UpdateToken.IsAllowedUrl(manifest.Full.Url)
                            || !UpdateToken.IsValidSha256(manifest.Full.Sha256))
                            throw new Exception("增量更新失败，且清单中缺少可用的完整包地址：" + ex.Message);

                        SelectedUrl = manifest.Full.Url!;
                        ExpectedSha256 = manifest.Full.Sha256!;
                        if (string.IsNullOrEmpty(TargetVersion) && !string.IsNullOrEmpty(manifest.Version))
                            TargetVersion = manifest.Version;
                    }
                }

                if (sourceDir == null)
                {
                    // 整包流程（首次安装、大版本或增量回退时使用）
                    if (Directory.Exists(extractDir)) Directory.Delete(extractDir, true);

                    win.UpdateStatus("正在连接服务器...");
                    await DownloadAsync(SelectedUrl, zipPath, win, CancelToken);

                    win.UpdateStatus("正在校验文件完整性...");
                    string actual = await Task.Run(() => ComputeFileSha256(zipPath), CancelToken);
                    if (!string.Equals(actual, ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                        throw new Exception("文件校验失败，更新包可能已损坏。");

                    win.UpdateStatus("正在检查更新包结构...");
                    await Task.Run(() => ValidateZip(zipPath), CancelToken);

                    win.UpdateStatus("正在解压更新包...");
                    win.UpdateProgress(40);
                    await Task.Run(() => ZipFile.ExtractToDirectory(zipPath, extractDir, true), CancelToken);

                    sourceDir = NormalizeExtractRoot(extractDir);
                    if (!File.Exists(Path.Combine(sourceDir, "TrustSP.exe")))
                        throw new Exception("更新包内未找到 TrustSP.exe，无法替换。");
                }

                win.UpdateStatus("正在替换程序文件...");
                win.UpdateProgress(60);
                bool ok = await Task.Run(
                    () => ReplaceFiles(sourceDir, AppContext.BaseDirectory, backupDir, journal), CancelToken);
                if (!ok)
                {
                    Log("部分文件替换失败，开始回滚...");
                    var (rollbackOk, errors) = Rollback(journal, backupDir, AppContext.BaseDirectory);
                    string hint = rollbackOk
                        ? "回滚已完成。"
                        : "回滚不完整：" + string.Join("；", errors);
                    throw new Exception($"部分文件替换失败，{hint} 备份仍保留在：{backupDir}");
                }

                try { Directory.Delete(tempRoot, true); } catch { }
                Log("更新完成。备份保留于 " + backupDir);

                win.UpdateStatus("更新完成");
                win.UpdateProgress(100);
                win.ShowDoneState(true, TargetVersion);
                return true;
            }
            catch (OperationCanceledException)
            {
                Log("更新已取消。");
                win.UpdateStatus("更新已取消。", true);
                try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
                return false;
            }
            catch (Exception ex)
            {
                Log("更新失败：" + ex);
                win.UpdateStatus($"更新失败：{ex.Message}", isError: true);
                try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
                return false;
            }
        }

        private sealed class UpdateManifest
        {
            public string? Version { get; set; }
            public FullPackage? Full { get; set; }
            public List<ManifestFile>? Files { get; set; }
        }

        private sealed class FullPackage
        {
            public string? Url { get; set; }
            public string? Sha256 { get; set; }
            public long Size { get; set; }
        }

        private sealed class ManifestFile
        {
            public string? Path { get; set; }
            public long Size { get; set; }
            public string? Sha256 { get; set; }
            public string? Url { get; set; }
        }

        private static readonly JsonSerializerOptions ManifestJsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        private static bool IsManifestUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
            return uri.AbsolutePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>下载增量清单并校验其 SHA256（哈希来自主程序签名的更新令牌，清单内容不可被篡改）。</summary>
        private static async Task<UpdateManifest> DownloadAndVerifyManifestAsync(
            string url, string expectedSha256, string tempRoot, UpdateWindow win, CancellationToken ct)
        {
            if (!UpdateToken.IsAllowedUrl(url))
                throw new Exception("更新清单地址不合法。");

            string manifestPath = Path.Combine(tempRoot, "files.json");
            win.UpdateStatus("正在获取增量文件清单...");
            using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) })
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd("TrustSP-Updater/1.0");
                using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!resp.IsSuccessStatusCode)
                    throw new Exception($"获取更新清单失败 (HTTP {(int)resp.StatusCode})");
                if (resp.Content.Headers.ContentLength is > 20 * 1024 * 1024)
                    throw new Exception("更新清单体积异常，已拒绝。");
                await using var dst = File.Create(manifestPath);
                await resp.Content.CopyToAsync(dst, ct);
            }

            string actual = await Task.Run(() => ComputeFileSha256(manifestPath), ct);
            if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new Exception("更新清单校验失败，清单可能已损坏或被篡改。");

            UpdateManifest? manifest;
            try
            {
                string json = await File.ReadAllTextAsync(manifestPath, ct);
                manifest = JsonSerializer.Deserialize<UpdateManifest>(json, ManifestJsonOptions);
            }
            catch (Exception ex)
            {
                throw new Exception("更新清单解析失败：" + ex.Message);
            }

            if (manifest?.Files == null || manifest.Files.Count == 0)
                throw new Exception("更新清单为空。");
            if (manifest.Files.Count > 5000)
                throw new Exception("更新清单条目数异常，已拒绝。");
            return manifest;
        }

        /// <summary>
        /// 按清单比对本地文件哈希，只把缺失或不一致的文件下载到 extractDir。
        /// 返回 null 表示本地已与清单完全一致、无需替换。
        /// </summary>
        private static async Task<string?> PrepareIncrementalSourceDirAsync(
            UpdateManifest manifest, string extractDir, UpdateWindow win, CancellationToken ct)
        {
            string installDir = AppContext.BaseDirectory;
            var manifestFiles = manifest.Files!;
            var need = new List<(ManifestFile File, string RelPath, string DestPath)>();
            long totalBytes = 0;
            int skippedEntries = 0;

            // 第一步只做本地校验：哈希一致的文件直接跳过，不产生任何网络请求
            await Task.Run(() =>
            {
                foreach (var f in manifestFiles)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!TryNormalizeManifestPath(f.Path, out string rel))
                    {
                        skippedEntries++;
                        continue;
                    }
                    if (!UpdateToken.IsValidSha256(f.Sha256) || !UpdateToken.IsAllowedUrl(f.Url))
                        throw new Exception($"更新清单条目非法：{f.Path}");

                    string local = Path.Combine(installDir, rel);
                    if (File.Exists(local) && new FileInfo(local).Length == f.Size
                        && string.Equals(ComputeFileSha256(local), f.Sha256, StringComparison.OrdinalIgnoreCase))
                        continue;

                    // 待落地的新版更新器：主程序换完会把 .new 移走，但若已安装的更新器本身内容相同，
                    // 说明这个 .new 已经生效过，直接跳过，避免每次更新都重复下载几十 MB 的更新器
                    if (string.Equals(rel, "TrustSP.update.exe.new", StringComparison.OrdinalIgnoreCase))
                    {
                        string installedUpdater = Path.Combine(installDir, "TrustSP.update.exe");
                        if (File.Exists(installedUpdater) && new FileInfo(installedUpdater).Length == f.Size
                            && string.Equals(ComputeFileSha256(installedUpdater), f.Sha256, StringComparison.OrdinalIgnoreCase))
                            continue;
                    }

                    need.Add((f, rel, Path.Combine(extractDir, rel)));
                    totalBytes += Math.Max(0, f.Size);
                }
            }, ct);

            Log($"增量清单：共 {manifestFiles.Count} 个文件，需下载 {need.Count} 个（{totalBytes / 1024.0 / 1024.0:F2} MB），跳过 {skippedEntries} 个条目");
            if (need.Count == 0) return null;

            if (!File.Exists(Path.Combine(installDir, "TrustSP.exe"))
                && !need.Any(x => string.Equals(x.RelPath, "TrustSP.exe", StringComparison.OrdinalIgnoreCase)))
                throw new Exception("安装目录缺少 TrustSP.exe，无法增量更新。");

            Directory.CreateDirectory(extractDir);
            long doneBytes = 0;
            int doneFiles = 0;
            object progressLock = new();

            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("TrustSP-Updater/1.0");
            using var sem = new SemaphoreSlim(4);

            var downloads = need.Select(async item =>
            {
                await sem.WaitAsync(ct);
                try
                {
                    string? dir = Path.GetDirectoryName(item.DestPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                    using (var resp = await http.GetAsync(item.File.Url, HttpCompletionOption.ResponseHeadersRead, ct))
                    {
                        if (!resp.IsSuccessStatusCode)
                            throw new Exception($"下载失败 (HTTP {(int)resp.StatusCode})：{item.RelPath}");
                        await using var src = await resp.Content.ReadAsStreamAsync(ct);
                        await using var dst = File.Create(item.DestPath);
                        var buffer = new byte[81920];
                        int n;
                        while ((n = await src.ReadAsync(buffer, ct)) > 0)
                        {
                            ct.ThrowIfCancellationRequested();
                            await dst.WriteAsync(buffer.AsMemory(0, n), ct);
                            lock (progressLock)
                            {
                                doneBytes += n;
                                if (totalBytes > 0)
                                {
                                    double gotMb = doneBytes / 1024.0 / 1024.0;
                                    double totalMb = totalBytes / 1024.0 / 1024.0;
                                    win.UpdateStatus($"正在增量下载 ({gotMb:F1}MB / {totalMb:F1}MB，文件 {doneFiles}/{need.Count})...");
                                    win.UpdateProgress(Math.Min(55, doneBytes * 55.0 / totalBytes));
                                }
                            }
                        }
                    }

                    string actual = await Task.Run(() => ComputeFileSha256(item.DestPath), ct);
                    if (!string.Equals(actual, item.File.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new Exception($"文件校验失败：{item.RelPath}");
                    lock (progressLock) { doneFiles++; }
                }
                finally
                {
                    sem.Release();
                }
            }).ToArray();

            await Task.WhenAll(downloads);
            return extractDir;
        }

        /// <summary>校验清单中的相对路径：拒绝绝对路径、盘符、.. 等越界写法，并沿用整包替换的跳过规则。</summary>
        private static bool TryNormalizeManifestPath(string? raw, out string relPath)
        {
            relPath = string.Empty;
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string p = raw.Replace('\\', '/').Trim();
            if (p.StartsWith('/') || p.Contains(':')) return false;

            string[] parts = p.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return false;
            foreach (var part in parts)
            {
                if (part == "." || part == "..") return false;
                if (part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
            }
            if (SkipFileNames.Any(s => string.Equals(parts[^1], s, StringComparison.OrdinalIgnoreCase))) return false;
            if (SkipDirNames.Any(d => string.Equals(parts[0], d, StringComparison.OrdinalIgnoreCase))) return false;

            relPath = string.Join(Path.DirectorySeparatorChar, parts);
            return true;
        }

        private sealed record FileAction(string RelPath, bool IsNew, string? BackupHash);

        private sealed class Params
        {
            public int? RestartFromPid;
            public string? DownloadUrl;
            public string? GithubUrl;
            public string? TencentUrl;
            public string? Sha256;
            public string? ManifestToken;
        }

        private static Params ParseArgs(string[] args)
        {
            var p = new Params();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a.StartsWith("--restart-from-pid=", StringComparison.Ordinal) && int.TryParse(a[(a.IndexOf('=') + 1)..], out int pid1))
                    p.RestartFromPid = pid1;
                else if (a.StartsWith("--url=", StringComparison.Ordinal))
                    p.DownloadUrl = a[(a.IndexOf('=') + 1)..];
                else if (a.StartsWith("--gh-url=", StringComparison.Ordinal))
                    p.GithubUrl = a[(a.IndexOf('=') + 1)..];
                else if (a.StartsWith("--tx-url=", StringComparison.Ordinal))
                    p.TencentUrl = a[(a.IndexOf('=') + 1)..];
                else if (a.StartsWith("--sha256=", StringComparison.Ordinal))
                    p.Sha256 = a[(a.IndexOf('=') + 1)..];
                else if (a.StartsWith("--manifest=", StringComparison.Ordinal))
                    p.ManifestToken = a[(a.IndexOf('=') + 1)..];
            }
            return p;
        }

        private static async Task<bool> WaitMainExitedAsync(int? pid)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            try
            {
                if (pid.HasValue)
                {
                    using var proc = Process.GetProcessById(pid.Value);
                    if (!string.Equals(proc.ProcessName, "TrustSP", StringComparison.OrdinalIgnoreCase))
                        return true; // PID 已被复用，视为主程序已退出
                    await proc.WaitForExitAsync(cts.Token);
                }
                else
                {
                    foreach (var p in Process.GetProcessesByName("TrustSP"))
                        using (p) await p.WaitForExitAsync(cts.Token);
                }

                foreach (var name in new[] { "Nte-Dps", "Nte-Dps-Sidecar" })
                    foreach (var p in Process.GetProcessesByName(name))
                        using (p) await p.WaitForExitAsync(cts.Token);

                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception)
            {
                return true; // 进程已不存在
            }
        }

        private static async Task DownloadAsync(string url, string dest, UpdateWindow win, CancellationToken ct)
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("TrustSP-Updater/1.0");

            using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
                    throw new Exception("服务器上找不到该文件 (404)。");
                throw new Exception($"服务器拒绝连接 ({(int)resp.StatusCode})");
            }

            long? total = resp.Content.Headers.ContentLength;
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(dest);
            var buffer = new byte[81920];
            long read = 0;
            int n;
            while ((n = await src.ReadAsync(buffer, ct)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                await dst.WriteAsync(buffer.AsMemory(0, n), ct);
                read += n;
                if (total is > 0)
                {
                    int pct = (int)(read * 100 / total.Value);
                    win.UpdateStatus($"正在下载 ({read / 1024 / 1024}MB / {total / 1024 / 1024}MB)...");
                    win.UpdateProgress(pct * 0.4);
                }
            }
            Log($"下载完成: {dest}");
        }

        private static void ValidateZip(string zipPath)
        {
            using var archive = ZipFile.OpenRead(zipPath);
            int count = 0;
            long total = 0;
            foreach (var entry in archive.Entries)
            {
                count++;
                if (count > 2000) throw new Exception("更新包条目数过多，已拒绝解压。");

                string full = entry.FullName.Replace('\\', '/');
                if (full.StartsWith("/", StringComparison.Ordinal) || full.Contains(":"))
                    throw new Exception("更新包包含非法路径，已拒绝解压。");
                if (full.Split('/').Any(s => s == ".."))
                    throw new Exception("更新包包含路径穿越，已拒绝解压。");

                total += entry.Length;
                if (total > 2L * 1024 * 1024 * 1024)
                    throw new Exception("更新包解压后体积超过 2GB，已拒绝解压。");
            }
        }

        private static string ComputeFileSha256(string path)
        {
            using var sha = SHA256.Create();
            using var fs = File.OpenRead(path);
            return Convert.ToHexString(sha.ComputeHash(fs));
        }

        private static string NormalizeExtractRoot(string root)
        {
            var dirs = Directory.GetDirectories(root)
                .Where(d => !string.Equals(Path.GetFileName(d), "__MACOSX", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            var files = Directory.GetFiles(root)
                .Where(f => !string.Equals(Path.GetFileName(f), ".DS_Store", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (dirs.Length == 1 && files.Length == 0) return dirs[0];
            return root;
        }

        private static bool ReplaceFiles(string srcDir, string dstDir, string backupDir, List<FileAction> journal)
        {
            Directory.CreateDirectory(backupDir);
            bool allOk = true;

            foreach (var srcFile in Directory.EnumerateFiles(srcDir, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(srcDir, srcFile);
                string fileName = Path.GetFileName(rel);
                string[] parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

                if (SkipFileNames.Any(s => string.Equals(s, fileName, StringComparison.OrdinalIgnoreCase)) ||
                    SkipDirNames.Any(d => string.Equals(parts[0], d, StringComparison.OrdinalIgnoreCase)))
                    continue;

                string dstFile = Path.Combine(dstDir, rel);
                string tmp = dstFile + ".new";

                try
                {
                    string? dir = Path.GetDirectoryName(dstFile);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                    bool existed = File.Exists(dstFile);
                    string? backupHash = null;
                    if (existed)
                    {
                        string bakFile = Path.Combine(backupDir, rel);
                        string? bakDir = Path.GetDirectoryName(bakFile);
                        if (!string.IsNullOrEmpty(bakDir)) Directory.CreateDirectory(bakDir);
                        File.Copy(dstFile, bakFile, true);
                        backupHash = ComputeFileSha256(bakFile);
                    }

                    File.Copy(srcFile, tmp, true);

                    if (File.Exists(dstFile))
                    {
                        try { File.Replace(tmp, dstFile, null, true); }
                        catch (IOException ex)
                        {
                            Log($"原子替换失败，回退复制：{rel} -> {ex.Message}");
                            File.Copy(tmp, dstFile, true);
                            File.Delete(tmp);
                        }
                    }
                    else
                    {
                        File.Move(tmp, dstFile);
                    }

                    journal.Add(new FileAction(rel, !existed, backupHash));
                }
                catch (Exception ex)
                {
                    Log($"替换失败: {rel} -> {ex.Message}");
                    allOk = false;
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                }
            }

            return allOk;
        }

        private static (bool Ok, List<string> Errors) Rollback(
            List<FileAction> journal, string backupDir, string dstDir)
        {
            var errors = new List<string>();
            for (int i = journal.Count - 1; i >= 0; i--)
            {
                var action = journal[i];
                string dstFile = Path.Combine(dstDir, action.RelPath);
                try
                {
                    if (action.IsNew)
                    {
                        if (File.Exists(dstFile)) File.Delete(dstFile);
                        continue;
                    }

                    string bakFile = Path.Combine(backupDir, action.RelPath);
                    if (!File.Exists(bakFile))
                    {
                        errors.Add($"{action.RelPath}: 备份缺失");
                        continue;
                    }

                    File.Copy(bakFile, dstFile, true);
                    if (!string.IsNullOrEmpty(action.BackupHash) &&
                        !string.Equals(ComputeFileSha256(dstFile), action.BackupHash, StringComparison.OrdinalIgnoreCase))
                        errors.Add($"{action.RelPath}: 回滚校验失败");
                }
                catch (Exception ex)
                {
                    Log($"回滚失败: {action.RelPath} -> {ex.Message}");
                    errors.Add($"{action.RelPath}: {ex.Message}");
                }
            }
            return (errors.Count == 0, errors);
        }

        // 保留方法但不再自动拉起主程序 —— 由完成页按钮接管。
        public static void RestartMain()
        {
            var mainExe = Path.Combine(AppContext.BaseDirectory, "TrustSP.exe");
            if (!File.Exists(mainExe)) return;
            try
            {
                Process.Start(new ProcessStartInfo(mainExe, $"--restart-from-pid={Environment.ProcessId}")
                {
                    UseShellExecute = true,
                    WorkingDirectory = AppContext.BaseDirectory
                });
            }
            catch { }
        }

        private static void Log(string msg)
        {
            try
            {
                if (string.IsNullOrEmpty(_logPath))
                {
                    string logDir = Path.Combine(WorkRoot, "Logs");
                    Directory.CreateDirectory(logDir);
                    _logPath = Path.Combine(logDir, $"update_{DateTime.Now:yyyyMMdd_HHmmss}.log");
                }
                File.AppendAllText(_logPath, $"[{DateTime.Now:HH:mm:ss}] {msg}\n");
            }
            catch { }
        }
    }
}
