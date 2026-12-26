using OpenCvSharp;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using TrustSP.Helpers;
using TrustSP.Views.Windows;
using TrustSP.Models;

namespace TrustSP.Services
{
    public partial class AutomationService
    {


        // 主循环进程降频检查字段
        private DateTime _lastProcCheckUtc = DateTime.MinValue;
        private bool _gameProcessAlive = true;
        private DateTime _lastWindowRestoreWarnUtc = DateTime.MinValue;

        private async Task WorkflowLoopAsync(CancellationToken token)
        {
            var config = _configService.Load();
            IntPtr hwnd = config.StartGameTogether ? await _supervisor.RunStartupFlowAsync(config, token) : await _gameService.WaitForGameWindowAsync(token);

            if (token.IsCancellationRequested) return;
            if (hwnd == IntPtr.Zero)
            {
                if (token.IsCancellationRequested) return;
                _logService.LogError("❌ 没有找到白银之城游戏窗口！");
                if (!App.IsAutoStartCommand)
                {
                    // 统一走 EngineGuard 单例弹窗，避免与快捷键路线重复弹
                    EngineGuard.ForceShowGuide();
                }
                return;
            }

            CurrentHwnd = hwnd;
            _engineStartUtc = DateTime.UtcNow;
            Interlocked.Exchange(ref _frameCount, 0);
            _lastHeartbeatUtc = _engineStartUtc;
            _heartbeatBaseFrames = 0;
            _heartbeatBaseCaptured = 0;
            _heartbeatMaxFrameAgeMs = 0;
            _everBoundGame = true;
            _logService.Log("成功绑定白银之城窗口句柄");
            if (Win32Input.GetClientRect(hwnd, out var initialRc))
            {
                _lastTrackedW = initialRc.Right - initialRc.Left;
                _lastTrackedH = initialRc.Bottom - initialRc.Top;
                _lastTrackedDpi = Win32Input.GetDpiForWindow(hwnd) / 96.0;
                _logService.LogInfo($"[白银之城分辨率归一化] 已绑定渲染窗口 0x{hwnd.ToInt64():X} | 视口尺寸: {_lastTrackedW}x{_lastTrackedH} | 缩放DPI: {_lastTrackedDpi:F2}");
            }

            LogClickModeIfChanged(config.MouseDriveType);
            Application.Current?.Dispatcher.Invoke(() => OnWindowBound?.Invoke());

            int bootInterval = int.TryParse(config.TriggerInterval, out int bootMs) ? Math.Clamp(bootMs, 10, 2000) : 50;
            _gameService.StartCapture(hwnd, config.CaptureMode, bootInterval);

            while (!token.IsCancellationRequested)
            {
                var cfgNow = _configService.Load();
                LogClickModeIfChanged(cfgNow.MouseDriveType);

                // 运行任何依赖引擎的功能期间，游戏窗口不允许最小化/隐藏：被最小化或隐藏就立刻强制弹回。
                if (TrustSP.Services.Game.GameWindowVisibilityGuard.EnsureRestored(CurrentHwnd)
                    && (DateTime.UtcNow - _lastWindowRestoreWarnUtc).TotalSeconds >= 3)
                {
                    _lastWindowRestoreWarnUtc = DateTime.UtcNow;
                    _logService.LogWarning("[引擎] 运行功能期间游戏窗口被最小化/隐藏 → 已强制恢复显示（运行期间不允许隐藏）");
                }

                //    进程存活检查降频：每帧枚举全进程表太贵（5~30ms），3 秒一次足够
                if ((DateTime.UtcNow - _lastProcCheckUtc).TotalSeconds >= 3)
                {
                    _lastProcCheckUtc = DateTime.UtcNow;
                    _gameProcessAlive = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(GameConstants.GameExe)).Any();
                }
                if (!_gameProcessAlive)
                {
                    // 首屏流程正在接管（点了「重新启动游戏」确认后等游戏自动重启，或 30s 超时后重新唤醒启动器）：
                    // 这段空窗期交给它处理，不要当成崩溃去走 15s 重启，也别把截图引擎停掉
                    if (_supervisor.IsFirstScreenFlowActive)
                    {
                        await Task.Delay(300, token);
                        continue;
                    }
                    if (!cfgNow.AutoRestartOnCrash) { _logService.LogWarning("⚠️ 检测到游戏已退出，自动停止截图引擎。"); break; }
                    _gameService.StopCapture();
                    var newHwnd = await _supervisor.RestartAfterCrashAsync(cfgNow, token);
                    if (newHwnd is IntPtr nh)
                    {
                        CurrentHwnd = nh;
                        hwnd = nh;

                        if (Win32Input.GetClientRect(nh, out var rrc))
                        {
                            _lastTrackedW = rrc.Right - rrc.Left;
                            _lastTrackedH = rrc.Bottom - rrc.Top;
                            _lastTrackedDpi = Win32Input.GetDpiForWindow(nh) / 96.0;
                            _logService.LogInfo($"[白银之城分辨率归一化] 崩溃重启，重新绑定 0x{nh.ToInt64():X} | 视口 {_lastTrackedW}x{_lastTrackedH} | DPI {_lastTrackedDpi:F2}");
                        }

                        int restartInterval = int.TryParse(cfgNow.TriggerInterval, out int rMs) ? Math.Clamp(rMs, 10, 2000) : 50;
                        _gameService.StartCapture(nh, cfgNow.CaptureMode, restartInterval);

                        continue;
                    }
                    break;
                }

                
                int currentInterval = int.TryParse(cfgNow.TriggerInterval, out int parsedMs) ? Math.Clamp(parsedMs, 10, 2000) : 50;

                _gameService.UpdateCaptureInterval(currentInterval);
                var utcNow = DateTime.UtcNow;
                if ((utcNow - _lastHeartbeatUtc).TotalSeconds >= 60)
                {
                    double elapsed = (utcNow - _lastHeartbeatUtc).TotalSeconds;
                    long frames = Interlocked.Read(ref _frameCount);
                    double fps = (frames - _heartbeatBaseFrames) / elapsed;
                    // 预览延迟：截图时刻 → 预览窗口显示时刻（由 ReportPreviewShown 逐帧回报）
                    string latencyText = DrainPreviewLatencyText() ?? "预览延迟 无（预览窗口未显示画面）";
                    _logService.LogInfo($"[引擎] 心跳 | 区间 {fps:F1} FPS | 累计 {frames:N0} 帧 | {latencyText}");

                    // 截图诊断心跳：每轮主动截一张，所以"截图帧率"与上面的引擎帧率应基本一致；
                    // 若截图帧率明显低于引擎帧率，说明有相当比例的轮次截图失败（窗口最小化/句柄失效）。
                    // "单帧最大耗时"是区间内最慢一次截图的耗时，直接反映截图引擎是否卡顿。
                    long capturedNow = _gameService.GetCapturedFrameCount();
                    double captureFps = (capturedNow - _heartbeatBaseCaptured) / elapsed;
                    double avgCost = _gameService.ConsumeAvgCaptureCostMs();
                    _logService.LogCapture(
                        $"[截图] 心跳 | 引擎 {TrustSP.Services.Game.ScreenCapturer.DescribeEngine(_gameService.CurrentModeDisplay)}" +
                        $" | 截图 {captureFps:F1} FPS | 单帧截图耗时 均 {avgCost:F0} ms{_gameService.GetCaptureEngineDiagnostics()}" +
                        $" | 单帧最大耗时 {_heartbeatMaxFrameAgeMs} ms | {latencyText}");
                    _heartbeatBaseCaptured = capturedNow;
                    _heartbeatMaxFrameAgeMs = 0;

                    _lastHeartbeatUtc = utcNow;
                    _heartbeatBaseFrames = frames;
                }

                // 以本轮开始时刻为基准计算剩余可等待时间：截图 + 处理用掉的时间从节拍里扣除，
                // 这样节拍表示"两轮起点之间的间隔"，而不是"处理完再固定等 N 毫秒"。
                // 旧写法每轮固定空等 TriggerInterval，与截图耗时叠加后把帧率压得很低；新写法在处理耗时超过节拍时不再等待、立即进入下一轮。
                long tickStartMs = Environment.TickCount64;

                Mat? raw = null;        // 本轮截图得到的原始帧（未归一化）
                Mat? processMat = null; // 归一化后的 1080P 标准帧；发布后所有权交给 _latestFrame
                try
                {
                    // 本轮唯一一次截图：主动向游戏窗口现截一张，拿到即为最新画面，不经过任何中间缓存。
                    // ShotAtMs 是这一帧的拍摄时刻，预览延迟、画面年龄都从它算起。
                    var (shotFrame, shotAtMs) = _gameService.CaptureFrame();
                    raw = shotFrame;
                    if (raw == null || raw.Empty())
                    {
                        // 截不到图（窗口最小化/句柄失效/引擎瞬时失败）：短暂退避后重试，不进入巡检，避免拿空帧误判。
                        raw?.Dispose(); raw = null;
                        long backoff = Math.Min(currentInterval, 100);
                        if (backoff > 0) await Task.Delay((int)backoff, token);
                        continue;
                    }

                    Interlocked.Increment(ref _frameCount);

                    // 画面年龄：拍摄时刻到现在过了多久。主动截图模式下它约等于单帧截图耗时；
                    // 若明显偏大说明截图引擎本身变慢（PrintWindow 卡顿 / WGC 回读阻塞），可作为引擎降速的告警依据。
                    long frameAge = Math.Max(0, Environment.TickCount64 - shotAtMs);
                    if (frameAge > _heartbeatMaxFrameAgeMs) _heartbeatMaxFrameAgeMs = frameAge;
                    if (frameAge > Math.Max(currentInterval * 5, 500))
                    {
                        if ((DateTime.Now - _lastStaleWarnTime).TotalSeconds > 5)
                        {
                            _lastStaleWarnTime = DateTime.Now;
                            _logService.LogCapture($"[截图] 本帧截图耗时 {frameAge}ms（截图引擎慢或游戏画面未响应）");
                        }
                    }

                    if (Win32Input.GetClientRect(CurrentHwnd, out var crc) && crc.Right > crc.Left)
                    {
                        int w = crc.Right - crc.Left;
                        int h = crc.Bottom - crc.Top;
                        double dpi = Win32Input.GetDpiForWindow(CurrentHwnd) / 96.0;

                        bool changed = w != _lastTrackedW || h != _lastTrackedH || Math.Abs(dpi - _lastTrackedDpi) > 0.01;
                        if (changed)
                        {
                            if (_lastTrackedW > 0 && (DateTime.Now - _lastResizeLogAt).TotalMilliseconds > 1000)
                            {
                                _logService.LogInfo($"[白银之城分辨率归一化] 检测到窗口变化: 视口 {_lastTrackedW}x{_lastTrackedH} → {w}x{h} | DPI {_lastTrackedDpi:F2} → {dpi:F2} | 归一化系数已实时同步");
                                _lastResizeLogAt = DateTime.Now;

                                double aspect = (double)w / h;
                                if (Math.Abs(aspect - 16.0 / 9.0) > 0.05)
                                {
                                    _logService.LogWarning($"[白银之城分辨率归一化] 当前视口 {w}x{h} 宽高比偏离 16:9，模板匹配可能失准，建议恢复 16:9 分辨率！");
                                }
                            }
                            _lastTrackedW = w;
                            _lastTrackedH = h;
                            _lastTrackedDpi = dpi;
                        }
                        _nteRenderCtx.UpdateNteContext(w, h);
                    }
                    else
                    {
                        _nteRenderCtx.UpdateNteContext(raw.Width, raw.Height);
                    }

                    // 归一化为 1080P 标准帧。尺寸已是标准时直接接管 raw 的所有权，不再整帧克隆：
                    // 一帧 1080P 彩色图约 6MB，旧实现"取帧 Clone → 处理 Clone → 发布 Clone → 预览 Clone"每帧复制三四份，
                    // 全部落在大对象堆上，是 GC 卡顿和预览掉帧的来源之一。这里把每帧的整帧复制压到"归一化 1 次 + 预览 1 次"。
                    if (raw.Width == NteRenderContextManager.NteBaseWidth && raw.Height == NteRenderContextManager.NteBaseHeight)
                    {
                        processMat = raw;   // 所有权转移
                        raw = null;
                    }
                    else
                    {
                        processMat = _nteRenderCtx.SyncNteRenderFrame(raw);
                        raw.Dispose();      // 原始帧已用完，立即释放
                        raw = null;
                    }

                    // 先发布再巡检：业务代码通过 GetLatestFrame() 读取的就是本轮这张新帧，
                    // 不必等巡检（模板匹配/自动剧情等，可能耗时几十到上百毫秒）结束才能看到最新画面。
                    // 巡检只读这张图，发布方（本循环）在本轮结束前不会替换或释放它，所以并发读取是安全的。
                    lock (_frameLock) { _latestFrame?.Dispose(); _latestFrame = processMat; }
                    Mat published = processMat;
                    processMat = null;    // 所有权已交给 _latestFrame，finally 不再释放它

                    // 预览推送限流：≤30fps。预览窗口显示不需要引擎全帧率，
                    // 超频推送只会拖垮 GC 与渲染线程（整窗卡死的元凶），跳过的帧直接不转换。
                    // 推送放在巡检之前：预览显示的是"刚截到"的画面，不再被巡检耗时拖后，
                    // 这是预览比游戏画面慢半秒到一秒的主要原因之一。
                    int nowTick = Environment.TickCount;
                    if (IsPreviewWindowOpen && OnFrameCaptured != null
                        && (uint)(nowTick - _lastUiPushTick) >= 33
                        && Interlocked.Exchange(ref _isUiRunning, 1) == 0)
                    {
                        _lastUiPushTick = nowTick;
                        var uiMat = published.Clone();   // 预览在后台线程转换，必须持有独立副本
                        var dispatchToken = _dispatchCts!.Token;
                        _ = Task.Run(() =>
                        {
                            try { dispatchToken.ThrowIfCancellationRequested(); OnFrameCaptured?.Invoke(ImageHelper.MatToBitmapSource(uiMat), shotAtMs); }
                            catch (OperationCanceledException) { }
                            finally { uiMat.Dispose(); Interlocked.Exchange(ref _isUiRunning, 0); }
                        });
                    }

                    await _supervisor.InspectGameFrameAsync(published, hwnd, cfgNow, token);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { _logService.LogError($"主循环异常: {ex.Message}"); }
                finally
                {
                    // 只有尚未转移所有权的帧才会在这里被释放；已发布的帧由 _latestFrame 的下一次替换负责释放
                    raw?.Dispose();
                    processMat?.Dispose();
                }

                // 自适应节拍：本轮总耗时不足一个节拍才补足差额；已经超过节拍（截图慢/巡检重）则不等待、立刻下一轮。
                // 保证慢机器上帧率不会被"处理时间 + 固定等待"双重拖慢，快机器上仍严格按 TriggerInterval 节流。
                long remainMs = currentInterval - (Environment.TickCount64 - tickStartMs);
                if (remainMs > 0) await Task.Delay((int)Math.Min(remainMs, 2000), token);
            }
        }
    }
}
