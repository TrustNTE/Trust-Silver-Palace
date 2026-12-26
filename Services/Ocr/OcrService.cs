using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;
using TrustSP.Models.Ocr;
using TrustSP.Services.Interfaces;

namespace TrustSP.Services.Ocr
{
    /// <summary>
    /// OCR 对外服务：负责参数校验、坐标裁剪与置信度阈值过滤，推理交给 OnnxOcrEngine。
    /// 业务规则（别名映射、模糊匹配等）不放在这里，保持 OCR 层通用。
    /// 线程安全：实例可被多处并发调用；每次调用使用独立的裁剪 Mat 与输入缓冲。
    /// </summary>
    public sealed class OcrService : IOcrService, IDisposable
    {
        private readonly OnnxOcrEngine _engine;
        private readonly OcrOptions _options;
        private readonly ILogService _log;

        public OcrService(OcrOptions options, ILogService log)
        {
            _options = options ?? new OcrOptions();
            _log = log;
            _engine = new OnnxOcrEngine(_options, log);
        }

        public bool IsInitialized => _engine.IsReady;

        public OcrResult RecognizeRegion(Mat frame, OcrRegion region)
        {
            if (frame == null || frame.IsDisposed || frame.Empty())
                return OcrResult.Fail(OcrErrorCode.InvalidImage, "frame 为空或已被释放", region);

            if (region.IsEmpty)
            {
                _log.LogWarning($"[OCR] 区域参数无效（宽高 ≤ 0）：{region}");
                return OcrResult.Fail(OcrErrorCode.InvalidRegion, $"区域宽高必须大于 0：{region}", region);
            }

            if (!region.TryIntersect(frame.Width, frame.Height, out OcrRegion actual))
            {
                _log.LogWarning($"[OCR] 区域完全在画面外：{region}，帧 {frame.Width}x{frame.Height}");
                return OcrResult.Fail(
                    OcrErrorCode.RegionOutOfBounds,
                    $"区域完全在画面外：{region}，帧 {frame.Width}x{frame.Height}",
                    region);
            }

            if (actual != region)
                _log.LogDebug($"[OCR] 区域部分越界，已裁剪为 {actual}（原始 {region}，帧 {frame.Width}x{frame.Height}）");

            OcrResult result;
            using (var roi = new Mat(frame, new OpenCvSharp.Rect(actual.X1, actual.Y1, actual.Width, actual.Height)))
            {
                result = _engine.RecognizeCrop(roi, actual, CancellationToken.None);
            }

            return ApplyMinScore(result);
        }

        public Task<OcrResult> RecognizeRegionAsync(Mat frame, OcrRegion region, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            // 同步执行后直接返回已完成任务：ONNX Runtime 自己管理 CPU 线程，
            // 不再用 Task.Run 抢占线程池，避免自动化高频调用造成线程池抖动。
            return Task.FromResult(RecognizeRegion(frame, region));
        }

        public IReadOnlyList<OcrResult> RecognizeRegions(Mat frame, IReadOnlyList<OcrRegion> regions)
        {
            return RecognizeRegionsCore(frame, regions, CancellationToken.None);
        }

        public Task<IReadOnlyList<OcrResult>> RecognizeRegionsAsync(Mat frame, IReadOnlyList<OcrRegion> regions, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(RecognizeRegionsCore(frame, regions, ct));
        }

        public Task<bool> WarmupAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            // 首次加载模型 + 预热推理可能较慢；调用方若在 UI 线程启动阶段触发，应自行放到后台线程（如 Task.Run）
            return Task.FromResult(_engine.EnsureInitialized());
        }

        private IReadOnlyList<OcrResult> RecognizeRegionsCore(Mat frame, IReadOnlyList<OcrRegion> regions, CancellationToken ct)
        {
            if (regions == null || regions.Count == 0)
                return Array.Empty<OcrResult>();

            var results = new List<OcrResult>(regions.Count);
            try
            {
                for (int i = 0; i < regions.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    results.Add(RecognizeRegion(frame, regions[i]));
                }
            }
            catch (OperationCanceledException)
            {
                for (int i = results.Count; i < regions.Count; i++)
                    results.Add(OcrResult.Fail(OcrErrorCode.InferenceFailed, "已取消", regions[i]));
                throw;
            }
            return results;
        }

        /// <summary>置信度阈值过滤：低于阈值的只清空 Text，保留 Score 供调试观察。</summary>
        private OcrResult ApplyMinScore(OcrResult result)
        {
            if (result.Succeeded && result.HasText && _options.MinScore > 0 && result.Score < _options.MinScore)
                return result.WithText(string.Empty);
            return result;
        }

        public void Dispose() => _engine.Dispose();
    }
}