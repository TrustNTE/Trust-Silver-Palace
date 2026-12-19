using System;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;

namespace TrustSP.Services.Interfaces
{
    public interface IGameService
    {
        bool IsBackgroundMode { get; set; }
        Task<bool> AutoLaunchGameAsync(string? configuredLauncherPath, CancellationToken token);
        IntPtr FindWindowForProcess(int pid, string? className = null, string? titlePrefix = null);
        Task<IntPtr> WaitForGameWindowAsync(CancellationToken token);

        //        强制传参（去掉默认值 = 50），防止调用方漏传导致用错频率
        /// <summary>
        /// 绑定截图目标窗口与截图引擎。只做绑定，不启动后台抓帧线程：
        /// 之后每次 CaptureFrame() 都是对该窗口现截一张新图。
        /// minIntervalMs 是主循环节拍（TriggerInterval），由主循环按本轮剩余时间自行等待。
        /// </summary>
        void StartCapture(IntPtr hWnd, string? captureMode, int minIntervalMs);

        /// <summary>运行中切换截图引擎：下一次截图即按新引擎执行，无需重启任何线程。</summary>
        void UpdateCaptureMode(string? captureMode);

        /// <summary>解绑截图目标：之后截图返回空，直到再次 StartCapture。</summary>
        void StopCapture();

        /// <summary>主动截一张当前绑定窗口的原始帧（调用方负责 Dispose）；窗口未绑定/最小化时返回 null。</summary>
        Mat? CaptureWindow();

        void Click(IntPtr hWnd, int x, int y);
        string? GetRunningGamePath();

        void ForceResizeTo1080p(IntPtr hwnd);

        /// <summary>还原游戏窗口到启动截图引擎之前的状态（位置/大小/全屏）；没有记录时不做任何事，可重复调用。</summary>
        void RestoreGameWindow();

        /// <summary>运行中修改窗口模式开关 / 分辨率后立即生效；引擎未运行（未绑定窗口）时不做任何事。</summary>
        void UpdateWindowMode();

        /// <summary>按自定义客户区宽高调整游戏窗口；截图引擎未运行时也会自动查找游戏窗口并生效。</summary>
        bool ApplyCustomWindowSize(int width, int height);

        /// <summary>对指定窗口主动截一张原始帧（不改变当前绑定；调用方负责 Dispose）。</summary>
        Mat? CaptureWindowOf(IntPtr hWnd);

        /// <summary>
        /// 主动截一张并带拍摄时刻（本地时间）。帧为新截图而非缓存，调用方负责 Dispose。
        /// 方法名沿用旧接口以减少改动，语义已从"取缓存最新帧"变为"现截一张"。
        /// </summary>
        (Mat? Frame, DateTime ShotAt) GetLatestFrameWithTimestamp();

        /// <summary>
        /// 主动截一张并带拍摄时刻（TickCount64 毫秒），用于统计「截图 → 预览显示」延迟。
        /// 帧为新截图而非缓存，调用方负责 Dispose。
        /// </summary>
        (Mat? Frame, long ShotAtMs) GetLatestFrameWithTickMs();

        /// <summary>主动截一张新帧（未归一化的原始客户区帧）及其拍摄时刻（TickCount64 毫秒）。失败返回 Frame=null。</summary>
        (Mat? Frame, long ShotAtMs) CaptureFrame();

        /// <summary>累计成功截图次数（心跳用区间增量 ÷ 区间秒数 = 截图帧率）。</summary>
        long GetCapturedFrameCount();

        /// <summary>取走自上次调用以来的平均单帧截图耗时（毫秒）并清零。</summary>
        double ConsumeAvgCaptureCostMs();

        /// <summary>带序号的当前截图引擎显示名（如 "① WGC"）。</summary>
        string CurrentModeDisplay { get; }

        /// <summary>当前主循环节拍（毫秒）。主动截图模式下主循环按"节拍 − 本轮已耗时"决定是否等待。</summary>
        int CaptureIntervalMs { get; }

        // =========        修  新的“接管/归还”名称 =========

        /// <summary>
        /// 主循环每轮同步全局节拍配置（TriggerInterval 毫秒）。
        /// </summary>
        void UpdateCaptureInterval(int minIntervalMs);

        /// <summary>
        /// 距最近一次成功截图过去的毫秒数（用于超时告警）。
        /// 引擎运行时应约等于一个节拍；持续增大说明截图一直失败（窗口最小化/句柄失效）。
        /// </summary>
        long GetCaptureFrameAgeMs();

        /// <summary>截图引擎内部诊断文本（WGC 回读耗时/阻塞次数），非 WGC 引擎返回空串。</summary>
        string GetCaptureEngineDiagnostics();
    }
}