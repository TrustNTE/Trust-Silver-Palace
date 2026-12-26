using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;
using TrustSP.Models.Ocr;

namespace TrustSP.Services.Ocr
{
    /// <summary>
    /// OCR 统一入口。当前底层为 PP-OCR rec 单行识别模型：
    /// 只支持对帧内区域（OcrRegion，帧像素坐标）或已裁剪好的单行图进行识别，不支持整帧多行检测。
    /// </summary>
    public interface IOcrService
    {
        /// <summary>引擎是否已完成初始化（模型、字典已加载）。</summary>
        bool IsInitialized { get; }

        /// <summary>识别帧内指定区域。</summary>
        OcrResult RecognizeRegion(Mat frame, OcrRegion region);

        /// <summary>识别帧内指定区域（不额外占用线程池：同步逻辑在调用线程执行后直接返回已完成任务）。</summary>
        Task<OcrResult> RecognizeRegionAsync(Mat frame, OcrRegion region, CancellationToken ct = default);

        /// <summary>批量识别帧内多个区域，返回顺序与 regions 一致。</summary>
        IReadOnlyList<OcrResult> RecognizeRegions(Mat frame, IReadOnlyList<OcrRegion> regions);

        /// <summary>批量识别帧内多个区域（异步包装，不额外占用线程池）。</summary>
        Task<IReadOnlyList<OcrResult>> RecognizeRegionsAsync(Mat frame, IReadOnlyList<OcrRegion> regions, CancellationToken ct = default);

        /// <summary>预热：加载模型并跑一次空推理；默认配置下首次识别才会加载，可在后台提前调用。</summary>
        Task<bool> WarmupAsync(CancellationToken ct = default);
    }
}