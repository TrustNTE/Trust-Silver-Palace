using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;
using TrustSP.Helpers;

namespace TrustSP.Services
{
    public partial class AutomationService
    {
        public void Start()
        {
            _lastUserEngineActionUtc = DateTime.UtcNow;

            if (IsEngineRunning && CurrentHwnd != IntPtr.Zero)
            {
                _logService.LogInfo("[引擎] 已在运行，忽略重复启动请求。");
                return;
            }

            if (!_workflowLock.Wait(0))
            {
                _logService.LogWarning("[引擎] 正在启动或停止中，已忽略本次启动请求（稍后可再试）。");
                return;
            }

            _captureEverStarted = true;
            EnsureIdleGuardStarted();
            _cts = new CancellationTokenSource();
            _dispatchCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            var token = _cts.Token;

            OnRunningStateChanged?.Invoke(true);

            _workflowTask = Task.Run(async () =>
            {
                try
                {
                    await WorkflowLoopAsync(token);
                }
                catch (OperationCanceledException)
                {
                    _logService.Log("自动化任务已手动停止。");
                }
                catch (Exception ex)
                {
                    _logService.LogError($"自动化任务发生错误: {ex.Message}");
                }
                finally
                {
                    // 引擎因任何原因结束（手动停止/崩溃/异常）都先清场，保证不会有残留任务继续注入操作
                    InvokeStopDependentJobs();
                    if (_engineStartUtc != DateTime.MinValue)
                    {
                        var run = DateTime.UtcNow - _engineStartUtc;
                        string dur = $"{(int)run.TotalHours}:{run.Minutes:D2}:{run.Seconds:D2}";
                        _logService.LogInfo($"[引擎] 本次运行 {dur} | 处理 {Interlocked.Read(ref _frameCount):N0} 帧 | 已安全收摊。");
                        _engineStartUtc = DateTime.MinValue;
                    }

                    _gameService.StopCapture();
                    _dispatchCts?.Cancel();
                    await WaitForBizIdleAsync(TimeSpan.FromSeconds(1.5));
                    try { _router.ReleaseAllHeldKeys(CurrentHwnd); } catch { }
                    _workflowLock.Release();
                    CurrentHwnd = IntPtr.Zero;
                    OnRunningStateChanged?.Invoke(false);
                    lock (_frameLock)
                    {
                        _latestFrame?.Dispose();
                        _latestFrame = null;
                    }
                    _dispatchCts?.Dispose();
                    _dispatchCts = null;
                }
            });
        }

        public void Stop()
        {
            _lastUserEngineActionUtc = DateTime.UtcNow;
            _logService.Log("正在停止自动化引擎...");
            // 先立即取消所有依赖引擎的任务（同步发取消信号），再取消引擎自身令牌；
            // 不等引擎 finally 的 WaitForBizIdle，避免收尾空窗期里任务还在点击/按键。
            InvokeStopDependentJobs();
            _cts?.Cancel();
            _dispatchCts?.Cancel();
        }

        /// <summary>触发全局清场钩子；钩子内部各自幂等，重复调用安全。</summary>
        private void InvokeStopDependentJobs()
        {
            var hook = StopDependentJobs;
            if (hook == null) return;
            try { hook(); }
            catch (Exception ex) { _logService.LogWarning($"[引擎] 停止关联任务时出错（忽略继续）: {ex.Message}"); }
        }

        public void ShutdownForExit()
        {
            try { _idleGuardCts.Cancel(); } catch { }
            try { _cts?.Cancel(); } catch { }
            try { _dispatchCts?.Cancel(); } catch { }
            // 软件退出：不管引擎线程是否来得及收尾，都先把游戏窗口还原（幂等）
            try { _gameService.RestoreGameWindow(); } catch { }
        }

        public void WaitForExit(int timeoutMs)
        {
            var t = _workflowTask;
            if (t == null) return;
            try { t.Wait(timeoutMs); } catch { }
        }

        private async Task WaitForBizIdleAsync(TimeSpan budget)
        {
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < budget)
            {
                if (Volatile.Read(ref _isBizRunning) == 0 && Volatile.Read(ref _isUiRunning) == 0) return;
                await Task.Delay(20);
            }
        }

        private void EnsureIdleGuardStarted()
        {
            if (Interlocked.Exchange(ref _idleGuardStarted, 1) == 1) return;
            _ = Task.Run(() => IdleGuardLoopAsync(_idleGuardCts.Token));
        }

        private async Task IdleGuardLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(1000, token);
                    if (!_captureEverStarted) continue;
                    if (!_configService.Load().IdleGuardEnabled) continue;

                    if (IsEngineRunning || TaskRuntimeRegistry.Count > 0) continue;
                    if ((DateTime.UtcNow - _lastUserEngineActionUtc).TotalSeconds < 30) continue;

                    var cfg = _configService.Load();

                    if (!Process.GetProcessesByName(Path.GetFileNameWithoutExtension(GameConstants.GameExe)).Any())
                    {
                        if (!_everBoundGame) continue;
                        if (cfg.AutoRestartOnCrash) await _supervisor.RestartAfterCrashAsync(cfg, token, fromIdleGuard: true);
                        continue;
                    }


                    var hwnd = CurrentHwnd != IntPtr.Zero ? CurrentHwnd : FindGameWindowQuiet();
                    if (hwnd == IntPtr.Zero) continue;

                    // 空闲守护只在引擎未运行时执行，与主循环不会同时截图；
                    // 多个截图调用方之间的串行化由 GameService 内部的截图锁负责，这里不再需要额外的闸门。
                    Mat? frame = _gameService.CaptureWindowOf(hwnd);

                    if (frame == null || frame.Empty()) { frame?.Dispose(); continue; }

                    if (Win32Input.GetClientRect(hwnd, out var crc) && crc.Right > crc.Left)
                        _nteRenderCtx.UpdateNteContext(crc.Right - crc.Left, crc.Bottom - crc.Top);
                    // 已是 1080P 标准帧时直接复用，避免整帧克隆
                    if (frame.Width != NteRenderContextManager.NteBaseWidth || frame.Height != NteRenderContextManager.NteBaseHeight)
                    {
                        var synced = _nteRenderCtx.SyncNteRenderFrame(frame);
                        frame.Dispose();
                        frame = synced;
                    }

                    try { await _supervisor.InspectIdleFrameAsync(frame, hwnd, cfg, token); }
                    finally { frame.Dispose(); }
                }
                catch (OperationCanceledException) { break; }
                catch { }
            }
        }

        private IntPtr FindGameWindowQuiet()
        {
            var p = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(GameConstants.GameExe)).FirstOrDefault();
            return p == null ? IntPtr.Zero : _gameService.FindWindowForProcess(p.Id, GameConstants.GameWindowClass, GameConstants.GameWindowTitle);
        }
    }
}