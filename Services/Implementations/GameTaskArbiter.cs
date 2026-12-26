using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TrustSP.Services.Interfaces;
using TrustSP.Services.MainUi;

namespace TrustSP.Services.Implementations
{
    /// <summary>
    /// 画面控制权仲裁器实现。优先级与空闲规则：
    /// · 手动一键兑换最高：BeginManualOverride 立即取消当前后台 Lease，_manualRefCount 归零前剧情与战斗全部让路；
    /// · 后台菜单（邮箱 / 自动兑换码）只在主界面空闲（非战斗、无 Skip 类强剧情锚点、剧情静默超过阈值）时发放唯一 Lease；
    /// · 自动兑换码 &gt; 自动领取邮箱：有待兑码且处于优先窗口内时邮箱让路（窗口封顶 90 秒防邮箱饿死）；
    /// · 后台 Lease 执行期间看护循环检测到 Skip / SkipStory 强剧情锚点，立即取消该 Lease 交还自动剧情，后台侧不得再补按 ESC 自救。
    /// 注意：跨线程取消只调 Cts.Cancel()，绝不在仲裁器侧 Dispose 仍被持有者使用的 CTS（持有者退出时自行 Dispose）。
    /// </summary>
    public sealed class GameTaskArbiter : IGameTaskArbiter
    {
        private const double StoryMatchThreshold = 0.8;
        private const int StoryQuietMs = 2500;
        private const int AutoRedeemPriorityHoldMs = 90_000;
        private const int WatchIntervalMs = 300;
        private const int IdleCacheMs = 200;
        private const int DeferLogIntervalMs = 15_000;

        private sealed record StoryAnchor(string Name, Rect Roi, Mat? Template);

        private readonly AutomationService _automation;
        private readonly IMainUiService _mainUi;
        private readonly ILogService _log;

        private readonly List<StoryAnchor> _storyAnchors = new();

        private readonly object _sync = new();
        private readonly CancellationTokenSource _watchCts = new();
        private readonly Task _watchTask;
        private bool _disposed;

        private volatile bool _battleInProgress;
        private long _lastStoryClickTickMs;
        private int _manualRefCount;
        private GameMenuOwner _menuOwner = GameMenuOwner.None;
        private MenuLease? _activeLease;
        private long _autoRedeemHoldUntilMs;

        // 空闲探测结果短缓存（避免邮箱与兑换码同一拍重复扫主界面 16 张模板）
        private long _lastIdleCheckMs;
        private bool _lastIdleCachedResult;
        private string _lastIdleCachedReason = "";

        // DEBUG 让路日志限流时间戳
        private long _lastDeferLogMs;

        public GameTaskArbiter(AutomationService automation, IMainUiService mainUi, ILogService log)
        {
            _automation = automation;
            _mainUi = mainUi;
            _log = log;

            // 仅选用纯剧情「跳过」按钮作为强剧情锚点，避免邮箱/兑换面板自身的「继续/已获得」模板误触发抢占
            LoadAnchor("Btu__Skip", "Btu__Skip.bmp", new Rect(1800, 38, 70, 75));
            LoadAnchor("Btu_SkipStory", "Btu_SkipStory.png", new Rect(1191, 808, 128, 76));

            _watchTask = Task.Run(() => WatchLoopAsync(_watchCts.Token));
        }

        public bool IsManualOverrideActive
        {
            get { lock (_sync) return _manualRefCount > 0; }
        }

        public bool CanStoryClick
        {
            get { lock (_sync) return _manualRefCount == 0 && _menuOwner == GameMenuOwner.None; }
        }

        public bool CanBattleAct
        {
            get { lock (_sync) return _manualRefCount == 0 && _menuOwner == GameMenuOwner.None; }
        }

        public void ReportBattleState(bool inBattle) => _battleInProgress = inBattle;

        public void ReportStoryClicked() => Interlocked.Exchange(ref _lastStoryClickTickMs, Environment.TickCount64);

        public void NotifyAutoRedeemPending()
        {
            lock (_sync) _autoRedeemHoldUntilMs = Environment.TickCount64 + AutoRedeemPriorityHoldMs;
        }

        public void ClearAutoRedeemPending()
        {
            lock (_sync) _autoRedeemHoldUntilMs = 0;
        }

        public bool IsIdleForBackgroundMenu(out string reason)
        {
            lock (_sync)
            {
                if (_disposed) { reason = "仲裁器已释放"; return false; }
                if (_manualRefCount > 0) { reason = "手动一键兑换执行中"; return false; }
                if (_menuOwner != GameMenuOwner.None) { reason = "其他菜单任务执行中"; return false; }
                if (Environment.TickCount64 - _lastIdleCheckMs <= IdleCacheMs)
                {
                    reason = _lastIdleCachedReason;
                    return _lastIdleCachedResult;
                }
            }

            bool ok = ProbeIdleFrame(out string probeReason);

            lock (_sync)
            {
                _lastIdleCheckMs = Environment.TickCount64;
                _lastIdleCachedResult = ok;
                _lastIdleCachedReason = probeReason;
                reason = probeReason;
                return ok;
            }
        }

        public IGameMenuLease? TryAcquireMenuLease(GameMenuOwner owner)
        {
            if (owner == GameMenuOwner.None)
                throw new ArgumentOutOfRangeException(nameof(owner), "后台菜单许可必须是 Mail 或 AutoRedeem");

            lock (_sync)
            {
                if (_disposed || _manualRefCount > 0 || _menuOwner != GameMenuOwner.None) return null;
                if (!IsMailAllowedByPriorityLocked(owner))
                {
                    LogDeferThrottledLocked(owner, "自动兑换码优先执行中");
                    return null;
                }
            }

            if (!IsIdleForBackgroundMenu(out string idleReason))
            {
                LogDeferThrottled(owner, idleReason);
                return null;
            }

            lock (_sync)
            {
                if (_disposed || _manualRefCount > 0 || _menuOwner != GameMenuOwner.None) return null;
                if (!IsMailAllowedByPriorityLocked(owner)) return null;
                // 静默期二次确认：防止缓存有效期内刚好发生了剧情点击
                if (Environment.TickCount64 - Interlocked.Read(ref _lastStoryClickTickMs) < StoryQuietMs) return null;

                var lease = new MenuLease(this, owner);
                _activeLease = lease;
                _menuOwner = owner;
                _lastIdleCheckMs = 0;

                string ownerText = OwnerDisplayName(owner);
                _log.LogInfo($"[任务协调] 主界面空闲窗口分配给{ownerText}，执行期间剧情与战斗输入让路");
                return lease;
            }
        }

        public IDisposable BeginManualOverride(string reason)
        {
            MenuLease? toCancel;
            bool first;
            lock (_sync)
            {
                _manualRefCount++;
                first = _manualRefCount == 1;
                toCancel = first ? DetachActiveLeaseLocked() : null;
                _lastIdleCheckMs = 0;
            }

            if (toCancel != null) toCancel.CancelFromArbiter();
            if (first)
            {
                _log.LogInfo(toCancel != null
                    ? $"[任务协调] 手动一键兑换最高优先级立即执行：已中断后台菜单流程，接管画面控制权（{reason}）"
                    : $"[任务协调] 手动一键兑换最高优先级立即执行：接管画面控制权，剧情与战斗输入暂停（{reason}）");
            }

            return new ManualOverrideScope(this);
        }

        public void ResetAll(string reason)
        {
            MenuLease? toCancel;
            lock (_sync)
            {
                toCancel = DetachActiveLeaseLocked();
                _battleInProgress = false;
                _autoRedeemHoldUntilMs = 0;
                Interlocked.Exchange(ref _lastStoryClickTickMs, 0);
                _lastIdleCheckMs = 0;
            }
            toCancel?.CancelFromArbiter();
            _log.LogInfo($"[任务协调] 已复位全部画面控制权状态（{reason}）");
        }

        private void ReleaseLease(MenuLease lease)
        {
            GameMenuOwner releasedOwner = GameMenuOwner.None;
            bool ownedByCaller = false;
            lock (_sync)
            {
                if (ReferenceEquals(_activeLease, lease))
                {
                    ownedByCaller = true;
                    releasedOwner = _menuOwner;
                    _activeLease = null;
                    _menuOwner = GameMenuOwner.None;
                    _lastIdleCheckMs = 0;
                }
            }
            // 未被抢占的正常结束打 DEBUG 即可，避免高频轮询时 INFO 过多
            if (ownedByCaller)
                _log.LogDebug($"[任务协调]{OwnerDisplayName(releasedOwner)}菜单流程结束，已归还画面控制权");
        }

        internal void ReleaseManualOverride()
        {
            bool becameInactive = false;
            lock (_sync)
            {
                if (_manualRefCount > 0) _manualRefCount--;
                becameInactive = _manualRefCount == 0;
                _lastIdleCheckMs = 0;
            }
            if (becameInactive)
                _log.LogInfo("[任务协调] 手动一键兑换结束，释放画面控制权，自动任务恢复监听");
        }

        private bool IsMailAllowedByPriorityLocked(GameMenuOwner owner)
        {
            if (owner != GameMenuOwner.Mail) return true;
            return Environment.TickCount64 >= _autoRedeemHoldUntilMs;
        }

        private MenuLease? DetachActiveLeaseLocked()
        {
            var lease = _activeLease;
            _activeLease = null;
            _menuOwner = GameMenuOwner.None;
            return lease;
        }

        private bool ProbeIdleFrame(out string reason)
        {
            if (_battleInProgress) { reason = "战斗中"; return false; }
            if (!_automation.IsEngineRunning || _automation.CurrentHwnd == IntPtr.Zero)
            {
                reason = "截图引擎未运行";
                return false;
            }

            if (Environment.TickCount64 - Interlocked.Read(ref _lastStoryClickTickMs) < StoryQuietMs)
            {
                reason = "剧情点击后静默期内";
                return false;
            }

            using Mat? frame = _automation.GetLatestFrame();
            if (frame == null || frame.Empty()) { reason = "暂无画面"; return false; }
            if (!_mainUi.IsMainUi(frame)) { reason = "不在主界面"; return false; }
            if (TryMatchStoryAnchor(frame, out string anchorName))
            {
                reason = $"剧情画面（{anchorName}）";
                return false;
            }

            reason = "空闲主界面";
            return true;
        }

        private bool TryMatchStoryAnchor(Mat frame, out string anchorName)
        {
            anchorName = string.Empty;
            foreach (var anchor in _storyAnchors)
            {
                if (anchor.Template is not { } tpl) continue;
                Rect roi = anchor.Roi.Intersect(new Rect(0, 0, frame.Width, frame.Height));
                if (roi.Width < tpl.Width || roi.Height < tpl.Height) continue;

                using var roiMat = new Mat(frame, roi);
                using var grayRoi = new Mat();
                if (roiMat.Channels() > 1) Cv2.CvtColor(roiMat, grayRoi, ColorConversionCodes.BGR2GRAY);
                else roiMat.CopyTo(grayRoi);

                using var result = new Mat();
                Cv2.MatchTemplate(grayRoi, tpl, result, TemplateMatchModes.CCoeffNormed);
                Cv2.MinMaxLoc(result, out _, out double maxVal, out _, out _);
                if (maxVal >= StoryMatchThreshold)
                {
                    anchorName = anchor.Name;
                    return true;
                }
            }
            return false;
        }

        private async Task WatchLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try { await Task.Delay(WatchIntervalMs, token); }
                catch (OperationCanceledException) { break; }

                GameMenuOwner currentOwner;
                lock (_sync)
                {
                    if (_disposed) return;
                    if (_manualRefCount > 0 || _menuOwner == GameMenuOwner.None) continue;
                    currentOwner = _menuOwner;
                }

                // 后台菜单执行期间只额外盯「纯剧情跳过按钮」：出现即说明外部强制剧情打断了菜单流程
                if (!_automation.IsEngineRunning || _automation.CurrentHwnd == IntPtr.Zero) continue;
                using Mat? frame = _automation.GetLatestFrame();
                if (frame == null || frame.Empty()) continue;
                if (!TryMatchStoryAnchor(frame, out string anchorName)) continue;

                MenuLease? toCancel = null;
                lock (_sync)
                {
                    if (_activeLease != null && _menuOwner == currentOwner)
                        toCancel = DetachActiveLeaseLocked();
                }

                if (toCancel != null)
                {
                    toCancel.CancelFromArbiter();
                    _log.LogInfo($"[任务协调] 后台菜单执行中检测到剧情按钮（{anchorName}），立即中断{OwnerDisplayName(currentOwner)}当前轮并交还画面");
                }
            }
        }

        private void LoadAnchor(string name, string fileName, Rect roi)
        {
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "Auto", "AutoStory", fileName);
            if (!File.Exists(path))
            {
                _log.LogError($"[任务协调] 剧情锚点模板不存在：{path}");
                _storyAnchors.Add(new StoryAnchor(name, roi, null));
                return;
            }
            var mat = Cv2.ImRead(path, ImreadModes.Grayscale);
            if (mat.Empty())
            {
                mat.Dispose();
                _log.LogError($"[任务协调] 剧情锚点模板读取失败：{path}");
                _storyAnchors.Add(new StoryAnchor(name, roi, null));
                return;
            }
            _storyAnchors.Add(new StoryAnchor(name, roi, mat));
        }

        private void LogDeferThrottled(GameMenuOwner owner, string reason)
        {
            lock (_sync) LogDeferThrottledLocked(owner, reason);
        }

        private void LogDeferThrottledLocked(GameMenuOwner owner, string reason)
        {
            long now = Environment.TickCount64;
            if (now - _lastDeferLogMs < DeferLogIntervalMs) return;
            _lastDeferLogMs = now;
            _log.LogDebug($"[任务协调]{OwnerDisplayName(owner)}暂未拿到空闲执行权（{reason}），等待下一空闲窗口");
        }

        private static string OwnerDisplayName(GameMenuOwner owner) => owner switch
        {
            GameMenuOwner.Mail => "自动领取邮件",
            GameMenuOwner.AutoRedeem => "自动兑换码",
            _ => "后台菜单任务",
        };

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
            }

            try { _watchCts.Cancel(); } catch { }
            try { _watchTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
            _watchCts.Dispose();

            MenuLease? remainingLease;
            lock (_sync) remainingLease = DetachActiveLeaseLocked();
            remainingLease?.CancelFromArbiter();

            foreach (var anchor in _storyAnchors) anchor.Template?.Dispose();
            _storyAnchors.Clear();
        }

        private sealed class MenuLease : IGameMenuLease
        {
            private readonly GameTaskArbiter _arbiter;
            private readonly CancellationTokenSource _cts = new();
            private int _disposed;

            public GameMenuOwner Owner { get; }
            public CancellationToken Token => _cts.Token;

            public MenuLease(GameTaskArbiter arbiter, GameMenuOwner owner)
            {
                _arbiter = arbiter;
                Owner = owner;
            }

            public void CancelFromArbiter()
            {
                try { _cts.Cancel(); } catch (ObjectDisposedException) { }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                _arbiter.ReleaseLease(this);
                _cts.Dispose();
            }
        }

        private sealed class ManualOverrideScope : IDisposable
        {
            private readonly GameTaskArbiter _arbiter;
            private int _disposed;

            public ManualOverrideScope(GameTaskArbiter arbiter) => _arbiter = arbiter;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                _arbiter.ReleaseManualOverride();
            }
        }
    }
}
