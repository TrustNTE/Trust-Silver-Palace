using System;
using OpenCvSharp;
using TrustSP.Models.Heading;

namespace TrustSP.Services.Interfaces
{
    /// <summary>
    /// 小地图朝向服务契约（DI 单例）。其他模块需要朝向时构造注入本接口即可。
    /// 识别方式：白银之城解包资产 Assets\SilverMaps\img_map_arrow.png 旋转模板匹配（粗匹配 + 细匹配），固定箭头 ROI 内搜索。
    /// 注意：
    /// 1. 本接口故意不含 IDisposable —— 生命周期归 DI 容器，业务方只允许 Start/Stop；
    /// 2. Start/Stop 需在同一线程（UI 线程）调用，非并发安全；
    /// 3. HeadingChanged / StatusChanged 由后台检测线程触发，UI 订阅方必须自行切 UI 线程。
    /// </summary>
    public interface IHeadingService
    {
        /// <summary>朝向更新（仅识别成功时触发）。后台线程 —— UI 订阅方必须切 UI 线程。</summary>
        event Action<HeadingResult>? HeadingChanged;

        /// <summary>状态文本变化（启动/识别/失败/停止）。可能来自后台线程。</summary>
        event Action<string>? StatusChanged;

        /// <summary>检测循环是否运行中。</summary>
        bool IsRunning { get; }

        /// <summary>最近一次识别成功的结果；尚未成功时为 null（带时间戳可供判旧）。</summary>
        HeadingResult? Latest { get; }

        /// <summary>单帧识别：传完整游戏帧，内部按 MapMatch 配置裁小地图后识别。失败返回 null（原因写日志）。</summary>
        HeadingResult? Detect(Mat fullFrame);

        /// <summary>单帧识别：传已裁好的小地图图。失败返回 null（原因写日志）。</summary>
        HeadingResult? DetectMinimap(Mat minimap);

        /// <summary>启动实时检测循环（幂等）。</summary>
        void Start();

        /// <summary>停止检测循环（幂等）。</summary>
        void Stop();
    }
}
