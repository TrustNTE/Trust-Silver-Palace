using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;

namespace TrustSP.Services.Game.WindowMode
{
    /// <summary>启动截图引擎前记录的游戏窗口原始状态，停止引擎时原样还原。</summary>
    public sealed class WindowOriginalState
    {
        public long Hwnd { get; set; }
        public uint ProcessId { get; set; }
        public int Style { get; set; }
        public int ExStyle { get; set; }
        public int Left { get; set; }
        public int Top { get; set; }
        public int Right { get; set; }
        public int Bottom { get; set; }
        public int ClientWidth { get; set; }
        public int ClientHeight { get; set; }
        /// <summary>原始是否为全屏（无边框弹窗 / 覆盖整个显示器 / 最大化）。</summary>
        public bool WasFullscreen { get; set; }
        public bool WasMaximized { get; set; }
        public string SavedAt { get; set; } = string.Empty;
    }

    /// <summary>
    /// 游戏窗口模式管理：启动截图引擎时记录原始窗口状态并把游戏缩放成指定分辨率的窗口；
    /// 停止截图引擎、退出软件时还原。原始状态同时落盘到 UserData，程序被强杀后下次启动可据此修复。
    /// </summary>
    public static class WindowModeManager
    {
        private static readonly string BackupPath =
            Path.Combine(AppContext.BaseDirectory, "UserData", "WindowModeBackup.json");

        private static readonly object Gate = new();
        private static WindowOriginalState? _recorded;

        private const int GwlStyle = -16;
        private const int GwlExStyle = -20;

        private const long WsPopup = 0x80000000L;
        private const long WsCaption = 0x00C00000L;
        private const long WsMaximize = 0x01000000L;
        private const long WsMinimize = 0x20000000L;
        /// <summary>WS_OVERLAPPEDWINDOW：带标题栏、系统菜单、最小化/最大化按钮、可调边框的标准窗口。</summary>
        private const long WsOverlappedWindow = 0x00CF0000L;

        private const uint SwpNoSize = 0x0001;
        private const uint SwpNoMove = 0x0002;
        private const uint SwpNoZOrder = 0x0004;
        private const uint SwpNoActivate = 0x0010;
        private const uint SwpFrameChanged = 0x0020;
        private const uint MonitorDefaultToNearest = 2;
        private const int SwRestore = 9;
        private const int SwMaximize = 3;

        // ---- Win32 ----
        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll", SetLastError = true)] private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);
        [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

        /// <summary>解析配置里的分辨率文本（如 "1920×1080"）；不合法时返回 false。</summary>
        public static bool TryParseResolution(string? text, out int width, out int height)
        {
            width = 0; height = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;
            var parts = text.Split('×', 'x', 'X', '*', ' ');
            var nums = new System.Collections.Generic.List<int>(2);
            foreach (var p in parts)
                if (int.TryParse(p, out int n) && n > 0) nums.Add(n);
            if (nums.Count != 2) return false;
            width = nums[0]; height = nums[1];
            return true;
        }

        /// <summary>
        /// 启动截图引擎时调用：记录游戏窗口原始状态（同一窗口只记录一次），再切换成窗口模式并缩放到目标分辨率。
        /// restoreOnStop：停止截图引擎时是否还原（只影响日志文案，还原行为由 Restore/Forget 决定）。
        /// </summary>
        public static bool Apply(IntPtr hwnd, int targetW, int targetH, Action<string>? log, bool restoreOnStop = true)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd) || targetW <= 0 || targetH <= 0) return false;
            lock (Gate)
            {
                try
                {
                    if (IsIconic(hwnd)) ShowWindow(hwnd, SwRestore);

                    // 调整前的画面大小（日志里显示「调整前 → 调整后」）
                    GetClientRect(hwnd, out RECT before);
                    int beforeW = before.Right - before.Left;
                    int beforeH = before.Bottom - before.Top;

                    // 同一窗口已记录过（引擎中途重绑 / 运行中改分辨率）：保留最初的原始状态，不覆盖
                    bool firstRecord = _recorded == null || _recorded.Hwnd != hwnd.ToInt64();
                    if (firstRecord)
                    {
                        _recorded = CaptureState(hwnd);
                        SaveBackup(_recorded);
                    }

                    int style = GetWindowLong(hwnd, GwlStyle);
                    int newStyle = (int)((style & ~(WsPopup | WsMaximize | WsMinimize)) | WsOverlappedWindow);
                    bool styleChanged = style != newStyle;

                    // 尺寸和样式都已经符合：不重复调整，只说明当前状态
                    if (!styleChanged && beforeW == targetW && beforeH == targetH)
                    {
                        log?.Invoke(firstRecord
                            ? $"[窗口模式] 已记录游戏原始窗口状态：{Describe(_recorded!)}；游戏窗口已是 {targetW}×{targetH}，无需调整 | {StopNote(restoreOnStop)}"
                            : $"[窗口模式] 游戏窗口已是 {targetW}×{targetH}，无需调整 | {StopNote(restoreOnStop)}");
                        return true;
                    }

                    // 第一步：先换样式并保持位置不变，让系统按新样式重算边框
                    if (styleChanged) SetWindowLong(hwnd, GwlStyle, newStyle);
                    SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);

                    // 第二步：按换完样式后的实际边框，把「客户区」凑到目标分辨率
                    if (!GetWindowRect(hwnd, out RECT wr) || !GetClientRect(hwnd, out RECT cr)) return false;
                    int extraW = (wr.Right - wr.Left) - (cr.Right - cr.Left);
                    int extraH = (wr.Bottom - wr.Top) - (cr.Bottom - cr.Top);
                    int outerW = targetW + extraW;
                    int outerH = targetH + extraH;

                    // 居中到窗口当前所在的显示器（支持副屏），并尽量落在工作区内
                    int x = wr.Left, y = wr.Top;
                    IntPtr monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
                    if (monitor != IntPtr.Zero)
                    {
                        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                        if (GetMonitorInfo(monitor, ref mi))
                        {
                            x = mi.rcWork.Left + Math.Max(0, (mi.rcWork.Right - mi.rcWork.Left - outerW) / 2);
                            y = mi.rcWork.Top + Math.Max(0, (mi.rcWork.Bottom - mi.rcWork.Top - outerH) / 2);
                            if (outerW > mi.rcWork.Right - mi.rcWork.Left || outerH > mi.rcWork.Bottom - mi.rcWork.Top)
                                log?.Invoke($"[窗口模式] 所选分辨率 {targetW}×{targetH} 大于显示器工作区，游戏窗口会超出屏幕");
                        }
                    }

                    bool ok = SetWindowPos(hwnd, IntPtr.Zero, x, y, outerW, outerH, SwpNoZOrder | SwpNoActivate);
                    if (ok)
                        log?.Invoke($"[窗口模式] 游戏窗口已调整：{beforeW}×{beforeH} → {targetW}×{targetH} | " +
                                    $"原始状态 {Describe(_recorded!)}，{StopNote(restoreOnStop)}");
                    else log?.Invoke($"[窗口模式] 调整游戏窗口失败（Win32 错误 {Marshal.GetLastWin32Error()}），游戏可能以管理员权限运行");
                    return ok;
                }
                catch (Exception ex)
                {
                    log?.Invoke($"[窗口模式] 切换窗口模式异常：{ex.GetType().Name}: {ex.Message}");
                    return false;
                }
            }
        }

        /// <summary>
        /// 还原游戏窗口到启动截图引擎前的状态（位置、大小、样式；原本全屏的还原为全屏）。
        /// 可重复调用；没有记录时什么也不做。
        /// </summary>
        public static void Restore(Action<string>? log)
        {
            lock (Gate)
            {
                try
                {
                    WindowOriginalState? state = _recorded ?? LoadBackup();
                    if (state == null) return;

                    IntPtr hwnd = new(state.Hwnd);
                    if (!IsWindow(hwnd) || hwnd == IntPtr.Zero)
                    {
                        // 游戏已关闭/重启：旧窗口不存在，无需还原，丢弃记录
                        log?.Invoke("[窗口模式] 游戏窗口已关闭，原始窗口状态记录作废");
                        ClearRecord();
                        return;
                    }

                    SetWindowLong(hwnd, GwlExStyle, state.ExStyle);
                    SetWindowLong(hwnd, GwlStyle, state.Style);
                    SetWindowPos(hwnd, IntPtr.Zero, state.Left, state.Top, state.Right - state.Left, state.Bottom - state.Top,
                        SwpNoZOrder | SwpNoActivate | SwpFrameChanged);

                    // 原始是最大化/全屏：按记录的状态把显示状态也还原回去
                    if (state.WasMaximized && !state.WasFullscreen) ShowWindow(hwnd, SwMaximize);

                    ClearRecord();
                    log?.Invoke($"[窗口模式] 游戏窗口已还原为原始状态：{Describe(state)}");
                }
                catch (Exception ex)
                {
                    log?.Invoke($"[窗口模式] 还原游戏窗口异常：{ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        /// <summary>日志用的窗口状态描述，如 "2560×1440（全屏）"。</summary>
        private static string Describe(WindowOriginalState s)
            => $"{s.ClientWidth}×{s.ClientHeight}" + (s.WasFullscreen ? "（全屏）" : s.WasMaximized ? "（最大化窗口）" : "（窗口）");

        /// <summary>日志用：停止截图引擎时会怎么处理窗口（跟随「游戏窗口分辨率设置」）。</summary>
        private static string StopNote(bool restoreOnStop)
            => restoreOnStop ? "停止截图引擎时还原" : "按当前设置停止截图引擎时保持窗口大小、不还原";

        /// <summary>
        /// 「保持窗口大小」模式：不还原窗口，只丢弃原始状态记录（备份文件一并删除），
        /// 这样下次启动软件时也不会再把它"修复"回去。
        /// </summary>
        public static void Forget(Action<string>? log = null)
        {
            lock (Gate)
            {
                WindowOriginalState? state = _recorded ?? LoadBackup();
                if (state != null)
                    log?.Invoke($"[窗口模式] 按当前设置保持游戏窗口大小，未还原 | 原始状态 {Describe(state)}，需要时可在游戏内恢复");
                ClearRecord();
            }
        }

        /// <summary>
        /// 软件启动时调用：上次程序被强杀没能还原，若游戏窗口还是同一个，就补还原。
        /// </summary>
        public static void TryRepairOnStartup(Action<string>? log)
        {
            WindowOriginalState? state = LoadBackup();
            if (state == null) return;
            if (_recorded != null) return;
            _recorded = state;
            log?.Invoke("[窗口模式] 检测到上次未还原的游戏窗口记录，尝试自动修复");
            Restore(log);
        }

        private static WindowOriginalState CaptureState(IntPtr hwnd)
        {
            GetWindowRect(hwnd, out RECT wr);
            GetClientRect(hwnd, out RECT cr);
            int style = GetWindowLong(hwnd, GwlStyle);
            GetWindowThreadProcessId(hwnd, out uint pid);

            bool popupNoCaption = (style & WsPopup) != 0 && (style & WsCaption) == 0;
            bool coversMonitor = false;
            IntPtr monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            if (monitor != IntPtr.Zero)
            {
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(monitor, ref mi))
                {
                    coversMonitor = wr.Left <= mi.rcMonitor.Left && wr.Top <= mi.rcMonitor.Top
                                 && wr.Right >= mi.rcMonitor.Right && wr.Bottom >= mi.rcMonitor.Bottom;
                }
            }

            return new WindowOriginalState
            {
                Hwnd = hwnd.ToInt64(),
                ProcessId = pid,
                Style = style,
                ExStyle = GetWindowLong(hwnd, GwlExStyle),
                Left = wr.Left, Top = wr.Top, Right = wr.Right, Bottom = wr.Bottom,
                ClientWidth = cr.Right - cr.Left,
                ClientHeight = cr.Bottom - cr.Top,
                WasFullscreen = popupNoCaption || coversMonitor,
                WasMaximized = (style & WsMaximize) != 0,
                SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            };
        }

        private static void SaveBackup(WindowOriginalState state)
        {
            try
            {
                string? dir = Path.GetDirectoryName(BackupPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(BackupPath, JsonSerializer.Serialize(state));
            }
            catch { /* 落盘失败不影响功能，仅失去强杀后的修复能力 */ }
        }

        private static WindowOriginalState? LoadBackup()
        {
            try
            {
                if (!File.Exists(BackupPath)) return null;
                return JsonSerializer.Deserialize<WindowOriginalState>(File.ReadAllText(BackupPath));
            }
            catch { return null; }
        }

        private static void ClearRecord()
        {
            _recorded = null;
            try { if (File.Exists(BackupPath)) File.Delete(BackupPath); } catch { }
        }

        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    }
}
