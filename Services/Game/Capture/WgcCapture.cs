using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using OpenCvSharp;
using SharpDX;
using SharpDX.Direct3D11;
using Windows.Foundation.Metadata;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;

namespace TrustSP.Services.Game.Capture
{
    /// <summary>
    /// Windows Graphics Capture（V1 / SDR）。
    /// 帧池常驻 + FrameArrived 缓存最新帧；Capture() 只做锁内克隆，不等回读。
    /// 回读（GPU→CPU）在回调里完成，同一时刻只处理一帧，不排队、不阻塞消费者线程。
    /// </summary>
    public sealed class WgcCapture : IDisposable
    {
        private nint _hWnd;

        private Direct3D11CaptureFramePool? _captureFramePool;
        private GraphicsCaptureItem? _captureItem;
        private GraphicsCaptureSession? _captureSession;
        private IDirect3DDevice? _d3dDevice;

        public bool IsCapturing { get; private set; }

        /// <summary>WGC 设备是否已丢失（DeviceRemoved / DeviceReset）；丢失后 Capture 返回 null，由上层重建。</summary>
        public bool DeviceLost { get; private set; }

        /// <summary>
        /// 处理帧的最小间隔（毫秒）：控制 GPU→CPU 回读频率，比显示器刷新慢可以大幅减轻回读压力。
        /// 从 33ms 改为 16ms（约 62fps，与 TrustNTE 一致）：回读耗时偏高时，限帧过严会让最新画面
        /// 更晚才被回读出来，直接拉长自动剧情/触发器看到按钮的时间。
        /// </summary>
        public int MinUpdateIntervalMs { get; set; } = 16;

        /// <summary>client 区在捕获纹理内的裁剪区域；null = 截整窗。</summary>
        private ResourceRegion? _region;

        private Mat? _latestFrame;
        private long _latestStampMs;
        private readonly object _swapLock = new();      // 只保护 _latestFrame / _latestStampMs 交换
        private readonly object _readbackGate = new();  // 串行化回调内的回读，避免并发使用同一 staging

        private Texture2D? _stagingTexture;
        private int _regionExStyle;
        private int _surfaceWidth;
        private int _surfaceHeight;

        private long _lastFrameTime;
        private readonly Stopwatch _frameTimer = new();

        private volatile bool _stopping;

        // 回读统计（心跳用）
        private long _readbackSumMs;
        private int _readbackCount;
        private int _readbackBlockedCount;

        // 诊断
        private long _callbackCount;
        private long _errorCount;
        private long _lastResizeErrorLogAt;
        private volatile string? _lastError;

        /// <summary>异常/事件日志回调（例如抓帧异常、设备丢失），可为空。</summary>
        public Action<string>? OnLog { get; set; }

        public (long Callbacks, long Errors, string? LastError) SnapshotDiagnostics()
            => (Interlocked.Read(ref _callbackCount), Interlocked.Read(ref _errorCount), _lastError);

        // ---- Win32 ----
        [DllImport("user32.dll")] private static extern int GetWindowLong(nint hWnd, int nIndex);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);
        [DllImport("user32.dll")] private static extern bool GetClientRect(nint hWnd, out RECT lpRect);
        [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hWnd, ref POINT lpPoint);
        [DllImport("user32.dll")] private static extern bool IsIconic(nint hWnd);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int attr, out RECT pvAttribute, int cbAttribute);

        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TOPMOST = 0x00000008;
        private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left, Top, Right, Bottom;
            public int Width => Right - Left;
            public int Height => Bottom - Top;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X, Y; }

        public void Dispose()
        {
            Stop();
            GC.SuppressFinalize(this);
        }

        public void Start(nint hWnd)
        {
            Stop();
            try
            {
                _stopping = false;
                DeviceLost = false;
                _hWnd = hWnd;

                _captureItem = CaptureHelper.CreateItemForWindow(_hWnd);
                if (_captureItem == null)
                    throw new InvalidOperationException("WGC: 创建 GraphicsCaptureItem 失败");

                _surfaceWidth = _captureItem.Size.Width;
                _surfaceHeight = _captureItem.Size.Height;
                _region = GetGameScreenInfo(hWnd, _surfaceWidth, _surfaceHeight);

                _d3dDevice = Direct3D11Helper.CreateDevice();

                _captureFramePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                    _d3dDevice,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized,
                    2,
                    _captureItem.Size);

                _captureItem.Closed += CaptureItemOnClosed;
                _captureFramePool.FrameArrived += OnFrameArrived;

                _captureSession = _captureFramePool.CreateCaptureSession(_captureItem);
                if (ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession",
                        nameof(GraphicsCaptureSession.IsCursorCaptureEnabled)))
                {
                    _captureSession.IsCursorCaptureEnabled = false;
                }
                if (ApiInformation.IsWriteablePropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession",
                        nameof(GraphicsCaptureSession.IsBorderRequired)))
                {
                    _captureSession.IsBorderRequired = false; // Win11：去掉录制黄边
                }
                _lastFrameTime = 0;
                _frameTimer.Restart();
                _captureSession.StartCapture();
                IsCapturing = true;
            }
            catch
            {
                Stop();
                throw;
            }
        }

        /// <summary>
        /// 客户区裁剪区域：把整窗画面（含标题栏、1px 边框）裁成 GetClientRect 的客户区。
        /// 临时置顶抓帧时整窗画面会变成「客户区+标题栏」，坐标会整体下漂，模板就对不上。
        /// </summary>
        private static ResourceRegion? GetGameScreenInfo(nint hWnd, int surfaceWidth, int surfaceHeight)
        {
            if (surfaceWidth <= 0 || surfaceHeight <= 0)
                return null;

            GetClientRect(hWnd, out var clientRect);
            if (clientRect.Width <= 0 || clientRect.Height <= 0)
                return null;

            if (Math.Abs(surfaceWidth - clientRect.Width) <= 2 && Math.Abs(surfaceHeight - clientRect.Height) <= 2)
                return null;

            DwmGetWindowAttribute(hWnd, DWMWA_EXTENDED_FRAME_BOUNDS, out var windowRect, Marshal.SizeOf<RECT>());
            var point = new POINT();
            ClientToScreen(hWnd, ref point);

            int left = point.X > windowRect.Left ? point.X - windowRect.Left : 0;
            int top = point.Y > windowRect.Top ? point.Y - windowRect.Top : 0;
            left = Math.Clamp(left, 0, Math.Max(0, surfaceWidth - 1));
            top = Math.Clamp(top, 0, Math.Max(0, surfaceHeight - 1));

            int w = Math.Min(clientRect.Width, surfaceWidth - left);
            int h = Math.Min(clientRect.Height, surfaceHeight - top);
            if (w <= 0 || h <= 0)
                return null;

            return new ResourceRegion
            {
                Left = left,
                Top = top,
                Right = left + w,
                Bottom = top + h,
                Front = 0,
                Back = 1,
            };
        }

        /// <summary>
        /// 把帧池里当前所有待处理帧全部取出，只返回最新一张；更早的帧立即 Dispose 归还帧池。
        /// 理由：帧池容量只有 2 帧，回读慢时事件可能积压；若像旧实现那样只取一张，读到的是队列里最旧的画面，
        /// 发布到 _latestFrame 后会让所有识别比真实画面晚 1~2 个帧周期。
        /// </summary>
        private static Direct3D11CaptureFrame? TakeLatestFrame(Direct3D11CaptureFramePool sender)
        {
            Direct3D11CaptureFrame? latest = null;
            while (true)
            {
                var queued = sender.TryGetNextFrame();
                if (queued == null) break;
                latest?.Dispose();
                latest = queued;
            }
            return latest;
        }

        private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
        {
            // 同一时刻只允许一个回调做回读：上一帧还没处理完就丢掉这一帧，不排队
            if (!Monitor.TryEnter(_readbackGate))
                return;

            try
            {
                if (_stopping || _hWnd == 0)
                    return;

                Interlocked.Increment(ref _callbackCount);
                // 帧池里可能积压了多帧（上一次回读慢/回调重入被跳过时）：必须全部取出、只保留最新一帧回读，
                // 旧帧立即 Dispose 归还帧池。只取队首会把积压的旧画面当成“最新帧”发布，让识别比实际画面滞后 1~2 帧。
                using var frame = TakeLatestFrame(sender);
                if (frame == null)
                    return;

                long arrivalMs = Environment.TickCount64;
                // 限帧：间隔不够的帧直接丢弃，不做回读（减轻 GPU→CPU 回读压力）
                if (arrivalMs - _lastFrameTime < Math.Max(16, MinUpdateIntervalMs))
                    return;
                _lastFrameTime = arrivalMs;

                var captureItem = _captureItem;
                var framePool = _captureFramePool;
                if (captureItem == null || framePool == null)
                    return;
                var captureSize = captureItem.Size;

                // 帧尺寸变化（窗口 resize）→ 重建帧池 + staging
                if (captureSize.Width != _surfaceWidth || captureSize.Height != _surfaceHeight)
                {
                    // 最小化/尺寸过渡期可能拿到 0 或无效尺寸，直接跳过等窗口稳定
                    if (IsIconic(_hWnd) || captureSize.Width <= 0 || captureSize.Height <= 0)
                        return;

                    try
                    {
                        framePool.Recreate(
                            _d3dDevice!,
                            DirectXPixelFormat.B8G8R8A8UIntNormalized,
                            2,
                            captureSize);
                    }
                    catch (Exception ex)
                    {
                        // 窗口最小化/还原/缩放过渡的瞬间 Recreate 会抛 ArgumentException(0x80070057)；
                        // 这里在 WinRT 帧回调线程上，绝不能把异常抛出去（会直接崩溃进程）。
                        // 保持旧尺寸不变，下一帧再试，并按 3 秒节流写日志。
                        long now = Environment.TickCount64;
                        if (now - _lastResizeErrorLogAt >= 3000)
                        {
                            _lastResizeErrorLogAt = now;
                            Interlocked.Increment(ref _errorCount);
                            _lastError = $"{ex.GetType().Name}: {ex.Message}（Recreate {captureSize.Width}x{captureSize.Height}）";
                            OnLog?.Invoke($"[截图] WGC 帧池重建失败（窗口尺寸过渡中，忽略本帧稍后重试）: {_lastError}");
                        }
                        return;
                    }
                    _stagingTexture?.Dispose();
                    _stagingTexture = null;
                    _surfaceWidth = captureSize.Width;
                    _surfaceHeight = captureSize.Height;
                    _region = GetGameScreenInfo(_hWnd, captureSize.Width, captureSize.Height);
                    return;
                }

                var sw = Stopwatch.StartNew();
                try
                {
                    using var surfaceTexture = Direct3D11Helper.CreateSharpDXTexture2D(frame.Surface);
                    var d3dDevice = surfaceTexture.Device;

                    // 窗口样式变了（比如临时置顶/取消置顶）→ 抓到的画面可能从"客户区"变成"客户区+标题栏"，
                    // 这时必须重算裁剪区并重建 staging，否则坐标会整体漂移，模板匹配全废
                    int exNow = GetWindowLong(_hWnd, GWL_EXSTYLE);
                    if (exNow != _regionExStyle)
                    {
                        _regionExStyle = exNow;
                        _region = GetGameScreenInfo(_hWnd, captureSize.Width, captureSize.Height);
                        _stagingTexture?.Dispose();
                        _stagingTexture = null;
                    }
                    _stagingTexture ??= Direct3D11Helper.CreateStagingTexture(
                        d3dDevice, frame.ContentSize.Width, frame.ContentSize.Height, _region);
                    var newFrame = _stagingTexture.CreateMat(d3dDevice, surfaceTexture, _region, out bool blocked);
                    if (newFrame == null || _stopping)
                    {
                        newFrame?.Dispose();
                        return;
                    }

                    // 回读/颜色转换都在 _swapLock 外完成，消费者只在锁内做指针交换 + 克隆
                    lock (_swapLock)
                    {
                        if (_stopping)
                        {
                            newFrame.Dispose();
                            return;
                        }
                        var oldFrame = _latestFrame;
                        _latestFrame = newFrame;
                        _latestStampMs = arrivalMs;
                        oldFrame?.Dispose();
                    }

                    Interlocked.Add(ref _readbackSumMs, sw.ElapsedMilliseconds);
                    Interlocked.Increment(ref _readbackCount);
                    if (blocked) Interlocked.Increment(ref _readbackBlockedCount);
                }
                catch (Exception ex)
                {
                    long n = Interlocked.Increment(ref _errorCount);
                    _lastError = ex is SharpDXException sdx
                        ? $"SharpDX 0x{sdx.ResultCode.Code:X8}: {sdx.Message}"
                        : $"{ex.GetType().Name}: {ex.Message}";
                    if (n <= 3)
                        OnLog?.Invoke($"[截图] WGC 抓帧异常（第 {n} 次）: {_lastError}");
                    if (ex is SharpDXException s2)
                    {
                        // 0x887A0005 DXGI_ERROR_DEVICE_REMOVED / 0x887A0007 DXGI_ERROR_DEVICE_RESET
                        int code = s2.ResultCode.Code;
                        if (code == unchecked((int)0x887A0005) || code == unchecked((int)0x887A0007))
                        {
                            DeviceLost = true;
                            OnLog?.Invoke("[截图] WGC 设备丢失（DeviceRemoved/DeviceReset）");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // 兜底：帧回调线程上的任何异常都不能逃逸，否则 WinRT 会直接终止进程
                long n = Interlocked.Increment(ref _errorCount);
                _lastError = $"{ex.GetType().Name}: {ex.Message}";
                if (n <= 3)
                    OnLog?.Invoke($"[截图] WGC 帧回调异常（第 {n} 次，已忽略）: {_lastError}");
            }
            finally
            {
                if (_stopping)
                {
                    try { CleanupLocked(); } catch { }
                }
                Monitor.Exit(_readbackGate);
            }
        }

        /// <summary>
        /// 取最新帧的克隆（Mat 非线程安全，必须克隆）。
        /// stampMs 为该帧在 WGC 侧收到的时刻（Environment.TickCount64 毫秒），没帧时为 0。
        /// </summary>
        public Mat? Capture(out long stampMs)
        {
            if (DeviceLost)
            {
                stampMs = 0;
                return null;
            }
            lock (_swapLock)
            {
                stampMs = _latestStampMs;
                return _latestFrame?.Clone();
            }
        }

        /// <summary>取走回读统计并清零：平均回读耗时 / 样本数 / 其中被迫阻塞等 GPU 的次数。</summary>
        public (double AvgMs, int Samples, int BlockedCount) ConsumeReadbackStats()
        {
            long sum = Interlocked.Exchange(ref _readbackSumMs, 0);
            int n = Interlocked.Exchange(ref _readbackCount, 0);
            int b = Interlocked.Exchange(ref _readbackBlockedCount, 0);
            return (n == 0 ? 0 : (double)sum / n, n, b);
        }

        public void Stop()
        {
            _stopping = true;
            // 等正在回读的回调退出（最多 300ms）；超时不硬等，回调结束后在 finally 里自行收尾
            if (Monitor.TryEnter(_readbackGate, 300))
            {
                try { CleanupLocked(); }
                finally { Monitor.Exit(_readbackGate); }
            }
        }

        /// <summary>必须在持有 _readbackGate 时调用；可重复调用。</summary>
        private void CleanupLocked()
        {
            IsCapturing = false;
            _hWnd = 0;
            _frameTimer.Reset();

            if (_captureItem != null)
                _captureItem.Closed -= CaptureItemOnClosed;
            if (_captureFramePool != null)
                _captureFramePool.FrameArrived -= OnFrameArrived;

            _captureSession?.Dispose();
            _captureSession = null;
            _captureFramePool?.Dispose();
            _captureFramePool = null;
            _captureItem = null;

            lock (_swapLock)
            {
                _latestFrame?.Dispose();
                _latestFrame = null;
                _latestStampMs = 0;
            }

            _stagingTexture?.Dispose();
            _stagingTexture = null;
            // 只释放 IDirect3DDevice 包装（COM 引用），原生设备在 Direct3D11Helper 内共享
            _d3dDevice?.Dispose();
            _d3dDevice = null;
        }

        private void CaptureItemOnClosed(GraphicsCaptureItem sender, object args)
        {
            Stop();
        }
    }
}