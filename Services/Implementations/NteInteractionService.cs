using System;
using System.Runtime.InteropServices;
using System.Threading;
using TrustSP.Helpers;
using TrustSP.Services.Interfaces;

namespace TrustSP.Services.Implementations
{
    public class NteInteractionService : INteInteractionService
    {
        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        private static extern bool SetCursorPos(int X, int Y);

        [DllImport("user32.dll")]
        private static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool BlockInput(bool fBlockIt);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X; public int Y; }

        private const uint WM_KEYDOWN = 0x0100;
        private const uint WM_KEYUP = 0x0101;
        private const uint WM_LBUTTONDOWN = 0x0201;
        private const uint WM_LBUTTONUP = 0x0202;
        private const uint WM_RBUTTONDOWN = 0x0204;
        private const uint WM_RBUTTONUP = 0x0205;
        private const uint WM_MBUTTONDOWN = 0x0207;   //        中键按下
        private const uint WM_MBUTTONUP = 0x0208;     //        中键抬起
        private const uint WM_MOUSEMOVE = 0x0200;

        private static readonly IntPtr MK_LBUTTON = (IntPtr)1;
        private static readonly IntPtr MK_RBUTTON = (IntPtr)2;
        private static readonly IntPtr MK_MBUTTON = (IntPtr)16;   //        MK_MBUTTON = 0x0010

        // 时序沿用原有值，不动节奏：本次只加安全校验，避免改时间参数引入新的兼容性变量
        private const int CursorSettleMs = 35;   // SetCursorPos 后 / 还原光标前的稳定等待
        private const int PressHoldMs = 20;      // 按钮按下到抬起的保持时长

        // 用户正在操作鼠标/键盘时最多让路这么久；超时直接放弃本次点击，宁可漏点也不抢用户鼠标
        private const int UserIdleWaitMs = 800;

        // SetCursorPos 首次落点偶尔没生效（被游戏采样/系统取整覆盖）：补挪一次并等待这么久再复核
        private const int CursorRetryWaitMs = 25;

        // 光标落点原地归位等待（见 EnsureCursorAtTarget）：总等待上限，超时才放弃本次点击交给调用方重试
        private const int CursorAlignMaxWaitMs = 800;
        // allowWhenUserBusy=true（自动剧情等高频点击）只做很短重试，不为了等用户停手拖慢剧情响应
        private const int CursorAlignAllowBusyMaxWaitMs = 60;

        // 同动作、同类型拦截在该间隔内只写一条 WARN：失败后快速重试时避免成倍刷日志
        private const int GuardAbortLogMinIntervalMs = 1500;
        private readonly object _guardLogLock = new();
        private string _lastGuardLogKey = string.Empty;
        private long _lastGuardLogTickMs;

        private enum ClickButton { Left, Right, Middle }

        private readonly ILogService _logService;
        private readonly object _inputLock = new object();
        private bool _isOperating = false;

        //   v1.4 长按场景的光标还原：Down 时记录，Up 时还原（对齐 NteClick 的 shouldRestore 语义）
        private POINT _holdRestorePoint;
        private bool _holdCursorMoved;
        // 长按按下时的目标屏幕点 + 窗口快照：Up 时用来判断「光标是否还停在我们按下的目标上」「窗口是否还活着」
        private POINT _holdScreenPoint;
        private ClickGuard.TargetGuard _holdGuard;

        public NteInteractionService(ILogService logService)
        {
            _logService = logService;
        }

        public bool NteClick(IntPtr hwnd, int clientX, int clientY, bool isLeft = true, bool restoreCursor = true, bool allowWhenUserBusy = false)
        {
            if (hwnd == IntPtr.Zero) return false;
            lock (_inputLock)
            {
                return GuardedClick(hwnd, clientX, clientY, isLeft ? ClickButton.Left : ClickButton.Right, restoreCursor, allowWhenUserBusy);
            }
        }

        /// <summary>
        ///        物理悬浮中键单击（战斗锁定目标）。结构与 NteClick 一致：假前台 → 移动光标 → 中键按下/抬起 → 还原鼠标。
        /// </summary>
        public void NteMiddleClick(IntPtr hwnd, int clientX, int clientY)
        {
            if (hwnd == IntPtr.Zero) return;
            lock (_inputLock)
            {
                GuardedClick(hwnd, clientX, clientY, ClickButton.Middle, restoreCursor: true);
            }
        }

        /// <summary>
        /// 带安全守卫的「真光标同步 + PostMessage 按钮」点击，左/右/中键共用同一套流程。
        ///
        /// 为什么需要这些校验：这条通道会把系统真实光标挪到目标点再发窗口消息，
        /// UE 的 UMG 按钮正是靠读真实光标位置来判定点中。一旦窗口已关、被最小化、改过分辨率/全屏模式，
        /// 或者目标点被别的窗口盖住，继续按原坐标挪光标+发消息就会把点击落到错误的位置；
        /// 用户此时正在拖窗口/按着鼠标时去挪光标，还会把用户的光标抢走。
        ///
        /// 校验点分三段，任何一段失败都直接放弃本次点击（由 finally 负责把已挪走的光标还回去）：
        ///   A. 点击前：窗口快照（存活/非最小化/客户区尺寸）+ 坐标在客户区内 + 用户停手；
        ///   B. 挪光标后：窗口仍存活且尺寸未变 + 光标确实停在目标点（没被用户或游戏拽走）；
        ///   C. 发 MOVE 后 / 发按下前：再复核一次窗口与光标，缩小「校验通过到真正按下」之间的竞态窗口；
        ///      抬起消息只在目标窗口仍存活时发送，避免向已销毁的句柄发消息或留下未抬起的按键。
        ///
        /// 刻意不检查「目标点是否被其他窗口遮挡」：PostMessage 直接投递给游戏窗口，
        /// 游戏在后台被浏览器等窗口盖住时仍然应该能点中；在桌面层面查遮挡会让挂机切后台后全部漏点。
        /// </summary>
        private bool GuardedClick(IntPtr hwnd, int clientX, int clientY, ClickButton button, bool restoreCursor, bool allowWhenUserBusy = false)
        {
            // ── A1. 窗口快照 + 坐标范围 ──
            if (!ClickGuard.TryCreate(hwnd, out var guard, out string reason)
                || !ClickGuard.IsInsideClient(in guard, clientX, clientY, out reason))
            {
                LogGuardAbort("通用点击", reason);
                return false;
            }

            // ── A2. 用户在操作鼠标/键盘时让路（最多等 UserIdleWaitMs）；自动剧情等已接管鼠标的场景由调用方跳过等待 ──
            if (!allowWhenUserBusy && !ClickGuard.WaitUserIdle(UserIdleWaitMs, out reason))
            {
                LogGuardAbort("通用点击", reason);
                return false;
            }

            // ── A3. 目标点换算到屏幕坐标成功即可；不做遮挡检测，游戏被其他窗口盖住时后台点击仍要生效 ──
            POINT target = new POINT { X = clientX, Y = clientY };
            if (!ClientToScreen(hwnd, ref target))
            {
                LogGuardAbort("通用点击", "ClientToScreen 失败（窗口句柄可能已失效）");
                return false;
            }

            POINT oldPoint = default;
            bool shouldRestore = restoreCursor && !_isOperating;
            if (shouldRestore)
            {
                GetCursorPos(out oldPoint);
            }

            IntPtr lParam = (IntPtr)((clientY << 16) | (clientX & 0xFFFF));
            (uint downMsg, uint upMsg, IntPtr downWParam) = button switch
            {
                ClickButton.Left => (WM_LBUTTONDOWN, WM_LBUTTONUP, MK_LBUTTON),
                ClickButton.Right => (WM_RBUTTONDOWN, WM_RBUTTONUP, MK_RBUTTON),
                _ => (WM_MBUTTONDOWN, WM_MBUTTONUP, MK_MBUTTON),
            };

            bool downSent = false;
            try
            {
                Win32Input.FakeForeground(hwnd);
                SetCursorPos(target.X, target.Y);
                Thread.Sleep(CursorSettleMs);

                // ── B. 挪完光标复核：没落到位时原地等用户停手并重新挪回目标点（不立即放弃整次点击） ──
                if (!EnsureCursorAtTarget(in guard, target.X, target.Y, allowWhenUserBusy, out reason))
                {
                    LogGuardAbort("通用点击", reason);
                    return false;
                }

                PostMessage(hwnd, WM_MOUSEMOVE, IntPtr.Zero, lParam);

                // ── C. 发按下前再复核一次窗口与光标，缩小竞态窗口 ──
                if (!ClickGuard.IsAlive(in guard, out reason)
                    || !ClickGuard.IsCursorAt(target.X, target.Y, out reason))
                {
                    LogGuardAbort("通用点击", reason);
                    return false;
                }

                PostMessage(hwnd, downMsg, downWParam, lParam);
                downSent = true;
                Thread.Sleep(PressHoldMs);
            }
            finally
            {
                // 抬起只在目标窗口还活着时发：句柄失效后发消息没有意义；窗口还在就必须发，避免按键卡在按下状态
                if (downSent && ClickGuard.TargetExists(in guard))
                {
                    PostMessage(hwnd, upMsg, IntPtr.Zero, lParam);
                }

                // 只有光标还停在目标点时才还原：若用户在点击途中自己把鼠标挪走，不能把用户的光标拽回去
                if (shouldRestore && ClickGuard.IsCursorAt(target.X, target.Y, out _))
                {
                    Thread.Sleep(CursorSettleMs);
                    SetCursorPos(oldPoint.X, oldPoint.Y);
                }
            }
            return true;
        }

        /// <summary>
        /// 光标落到目标点复核：没到位时不立即放弃整次点击，而是原地等待用户停手（用户在移动鼠标/按键时先让路）
        /// 并重新 SetCursorPos 反复复核，落点达标后再继续发点击；整个过程有等待上限，超时才返回 false 交给调用方重试。
        /// allowWhenUserBusy=true（自动剧情高频点击）不等用户，只用很短预算重试，避免拖慢剧情响应。
        /// </summary>
        private bool EnsureCursorAtTarget(in ClickGuard.TargetGuard guard, int screenX, int screenY, bool allowWhenUserBusy, out string reason)
        {
            reason = string.Empty;
            if (!ClickGuard.IsAlive(in guard, out reason)) return false;
            if (ClickGuard.IsCursorAt(screenX, screenY, out _)) return true;

            int budgetMs = allowWhenUserBusy ? CursorAlignAllowBusyMaxWaitMs : CursorAlignMaxWaitMs;
            long startMs = Environment.TickCount64;
            int retryCount = 0;

            while (true)
            {
                if (!ClickGuard.IsAlive(in guard, out reason)) return false;
                if (ClickGuard.IsCursorAt(screenX, screenY, out _)) return true;

                int elapsed = (int)(Environment.TickCount64 - startMs);
                if (elapsed >= budgetMs)
                {
                    ClickGuard.IsCursorAt(screenX, screenY, out reason);
                    reason += $"（原地归位等待 {elapsed}ms、补挪 {retryCount} 次后仍不到位）";
                    return false;
                }

                // 用户正在按键/移动鼠标时先让路等停手，别和用户抢光标；allowWhenUserBusy 的调用不等用户
                if (!allowWhenUserBusy)
                {
                    int waitMs = Math.Max(0, Math.Min(UserIdleWaitMs, budgetMs - elapsed));
                    if (waitMs > 0 && !ClickGuard.WaitUserIdle(waitMs, out _)) continue;
                }

                SetCursorPos(screenX, screenY);
                retryCount++;
                Thread.Sleep(CursorRetryWaitMs);
            }
        }

        // [保留] 原有方法，行为完全不变，其他模块继续使用
        public void NteKeyPress(IntPtr hwnd, int virtualKey, int holdMs = 50)
        {
            if (hwnd == IntPtr.Zero) return;
            Win32Input.FakeForeground(hwnd);

            lock (_inputLock)
            {
                IntPtr lParamDown = QwertyKeyMapper.BuildKeyLParam(virtualKey, false);
                IntPtr lParamUp = QwertyKeyMapper.BuildKeyLParam(virtualKey, true);

                PostMessage(hwnd, WM_KEYDOWN, (IntPtr)virtualKey, lParamDown);
                Thread.Sleep(holdMs);
                PostMessage(hwnd, WM_KEYUP, (IntPtr)virtualKey, lParamUp);
            }
        }

        // 只发按下消息，不阻塞。供钓鱼控条等需要持续按住的场景使用。
        public void NteKeyDown(IntPtr hwnd, int virtualKey)
        {
            if (hwnd == IntPtr.Zero) return;
            Win32Input.FakeForeground(hwnd);

            lock (_inputLock)
            {
                IntPtr lParamDown = QwertyKeyMapper.BuildKeyLParam(virtualKey, false);
                PostMessage(hwnd, WM_KEYDOWN, (IntPtr)virtualKey, lParamDown);
            }
        }

        // 只发抬起消息，不阻塞。与 NteKeyDown 配对使用。
        public void NteKeyUp(IntPtr hwnd, int virtualKey)
        {
            if (hwnd == IntPtr.Zero) return;

            lock (_inputLock)
            {
                IntPtr lParamUp = QwertyKeyMapper.BuildKeyLParam(virtualKey, true);
                PostMessage(hwnd, WM_KEYUP, (IntPtr)virtualKey, lParamUp);
            }
        }

        // 只发鼠标按下消息，不阻塞。配合 NteMouseUp 用于长按场景（如持续拖拽/蓄力）。
        //        首次按下时记录光标位置，抬起时还原（对齐 NteClick 的 shouldRestore 语义）。
        //        安全校验与 GuardedClick 的按下阶段一致：快照 → 坐标范围 → 用户停手 → 挪光标后复核 → MOVE 后复核。
        public void NteMouseDown(IntPtr hwnd, int clientX, int clientY, bool isLeft = true)
        {
            if (hwnd == IntPtr.Zero) return;

            lock (_inputLock)
            {
                if (!ClickGuard.TryCreate(hwnd, out var guard, out string reason)
                    || !ClickGuard.IsInsideClient(in guard, clientX, clientY, out reason))
                {
                    LogGuardAbort("鼠标按下", reason);
                    return;
                }

                if (!ClickGuard.WaitUserIdle(UserIdleWaitMs, out reason))
                {
                    LogGuardAbort("鼠标按下", reason);
                    return;
                }

                POINT target = new POINT { X = clientX, Y = clientY };
                if (!ClientToScreen(hwnd, ref target))
                {
                    LogGuardAbort("鼠标按下", "ClientToScreen 失败（窗口句柄可能已失效）");
                    return;
                }

                POINT oldPoint = default;
                if (!_holdCursorMoved)
                {
                    GetCursorPos(out oldPoint);
                }

                Win32Input.FakeForeground(hwnd);
                SetCursorPos(target.X, target.Y);
                Thread.Sleep(CursorSettleMs);

                // 中途放弃时，只有本次是「新按下」才把刚挪走的光标还回去；已有长按进行中则保持原状
                void Abort(string why)
                {
                    LogGuardAbort("鼠标按下", why);
                    if (!_holdCursorMoved && ClickGuard.IsCursorAt(target.X, target.Y, out _))
                    {
                        SetCursorPos(oldPoint.X, oldPoint.Y);
                    }
                }

                if (!ClickGuard.IsAlive(in guard, out reason)
                    || !ClickGuard.IsCursorAt(target.X, target.Y, out reason))
                {
                    Abort(reason);
                    return;
                }

                IntPtr lParam = (IntPtr)((clientY << 16) | (clientX & 0xFFFF));
                PostMessage(hwnd, WM_MOUSEMOVE, IntPtr.Zero, lParam);

                if (!ClickGuard.IsAlive(in guard, out reason)
                    || !ClickGuard.IsCursorAt(target.X, target.Y, out reason))
                {
                    Abort(reason);
                    return;
                }

                if (!_holdCursorMoved)
                {
                    _holdRestorePoint = oldPoint;
                    _holdScreenPoint = target;
                    _holdGuard = guard;
                    _holdCursorMoved = true;
                }

                if (isLeft)
                    PostMessage(hwnd, WM_LBUTTONDOWN, MK_LBUTTON, lParam);
                else
                    PostMessage(hwnd, WM_RBUTTONDOWN, MK_RBUTTON, lParam);
            }
        }

        // 只发鼠标抬起消息，不阻塞。与 NteMouseDown 配对使用；抬起后还原长按期间的光标。
        public void NteMouseUp(IntPtr hwnd, int clientX, int clientY, bool isLeft = true)
        {
            if (hwnd == IntPtr.Zero) return;

            lock (_inputLock)
            {
                IntPtr lParam = (IntPtr)((clientY << 16) | (clientX & 0xFFFF));

                // 抬起只在目标窗口还活着时发：窗口已销毁就没必要发；窗口还在则必须发，避免游戏内卡在按下状态。
                // 有长按快照时按快照校验「同进程存活」，没有快照（按下被安全校验拦掉）时退而求其次只查窗口句柄存活。
                bool canPost = _holdGuard.Hwnd == hwnd
                    ? ClickGuard.TargetExists(in _holdGuard)
                    : ClickGuard.IsWindowAlive(hwnd);
                if (canPost)
                {
                    if (isLeft)
                        PostMessage(hwnd, WM_LBUTTONUP, IntPtr.Zero, lParam);
                    else
                        PostMessage(hwnd, WM_RBUTTONUP, IntPtr.Zero, lParam);
                }

                if (_holdCursorMoved)
                {
                    // 只有光标还停在按下时的目标点上才还原：用户中途自己挪走鼠标时不把光标拽回来
                    if (ClickGuard.IsCursorAt(_holdScreenPoint.X, _holdScreenPoint.Y, out _))
                    {
                        Thread.Sleep(CursorSettleMs);
                        SetCursorPos(_holdRestorePoint.X, _holdRestorePoint.Y);
                    }
                    _holdCursorMoved = false;
                    _holdGuard = default;
                }
            }
        }

        public void NteOperate(Action action)
        {
            lock (_inputLock)
            {
                bool isOuter = false;
                POINT oldPoint = default;

                if (!_isOperating)
                {
                    GetCursorPos(out oldPoint);
                    _isOperating = true;
                    isOuter = true;
                }

                try
                {
                    BlockInput(true);
                    action();
                }
                catch (Exception ex)
                {
                    _logService.LogError($"[NteOperate] 执行异常: {ex.Message}");
                }
                finally
                {
                    if (isOuter)
                    {
                        _isOperating = false;
                        if (oldPoint.X != 0 || oldPoint.Y != 0)
                        {
                            SetCursorPos(oldPoint.X, oldPoint.Y);
                        }
                    }
                    BlockInput(false);
                }
            }
        }

        private void LogGuardAbort(string action, string reason)
        {
            // 失败后调用方会更快重试，同一种拦截可能几百毫秒就重复一次：把原因中的坐标数字归一化后，
            // 同动作 + 同类型原因在 GuardAbortLogMinIntervalMs 内只写一条 WARN，避免日志刷屏。
            string key = action + "|" + System.Text.RegularExpressions.Regex.Replace(reason, @"-?\d+", "#");
            long now = Environment.TickCount64;
            lock (_guardLogLock)
            {
                if (key == _lastGuardLogKey && now - _lastGuardLogTickMs < GuardAbortLogMinIntervalMs) return;
                _lastGuardLogKey = key;
                _lastGuardLogTickMs = now;
            }
            _logService.LogWarning($"[{action}] 安全校验未通过，已跳过本次点击：{reason}");
        }
    }
}