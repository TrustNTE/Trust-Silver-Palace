using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;

namespace TrustSP.Infrastructure.ScarletGambit
{
    public sealed class ScarletStabilityOptions
    {
        /// <summary>点击后至少等待的结算时间（毫秒）。</summary>
        public int MinSettleMs { get; set; } = 350;

        /// <summary>连续截图轮询间隔（毫秒）。</summary>
        public int PollIntervalMs { get; set; } = 80;

        /// <summary>最长等待稳定时间（毫秒），超时后交给上层按最新画面重试。</summary>
        public int MaxWaitMs { get; set; } = 5000;

        /// <summary>连续两帧平均像素差低于该值视为稳定（0~255 灰度）。</summary>
        public double StableDiffThreshold { get; set; } = 2.0;

        /// <summary>需要连续多少对稳定帧才返回。</summary>
        public int StableFramePairs { get; set; } = 2;
    }

    /// <summary>
    /// 实机稳定等待器：截图降到 320×180 灰度比较连续帧差异，等待计分/发牌/点击动画结束，
    /// 避免固定延时过短读到旧分数或过长拖慢流程。
    /// </summary>
    public sealed class ScarletScreenStabilityWaiter : IScarletStabilityWaiter
    {
        private readonly IScarletScreenGateway _screen;
        private readonly ScarletStabilityOptions _options;

        public ScarletScreenStabilityWaiter(IScarletScreenGateway screen, ScarletStabilityOptions? options = null)
        {
            _screen = screen ?? throw new ArgumentNullException(nameof(screen));
            _options = options ?? new ScarletStabilityOptions();
        }

        public async Task WaitStableAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var sw = Stopwatch.StartNew();
            int minSettle = Math.Max(0, _options.MinSettleMs);
            int maxWait = Math.Max(minSettle, _options.MaxWaitMs);
            int requiredPairs = Math.Max(1, _options.StableFramePairs);
            int stablePairs = 0;

            Mat? previous = null;
            try
            {
                previous = await CaptureSmallGrayAsync(ct).ConfigureAwait(false);
                while (sw.ElapsedMilliseconds < maxWait)
                {
                    ct.ThrowIfCancellationRequested();
                    int delay = _options.PollIntervalMs;
                    int remainingMin = minSettle - (int)sw.ElapsedMilliseconds;
                    if (remainingMin > 0) delay = Math.Max(delay, remainingMin);
                    await Task.Delay(Math.Max(1, delay), ct).ConfigureAwait(false);

                    using Mat? current = await CaptureSmallGrayAsync(ct).ConfigureAwait(false);
                    if (current == null)
                    {
                        stablePairs = 0;
                        previous?.Dispose();
                        previous = null;
                        continue;
                    }

                    if (previous == null || previous.Size() != current.Size())
                    {
                        stablePairs = 0;
                        previous?.Dispose();
                        previous = current.Clone();
                        continue;
                    }

                    double diff = MeanAbsDiff(previous, current);
                    if (diff <= _options.StableDiffThreshold)
                        stablePairs++;
                    else
                        stablePairs = 0;

                    if (sw.ElapsedMilliseconds >= minSettle && stablePairs >= requiredPairs)
                        return;

                    current.CopyTo(previous);
                }
            }
            finally
            {
                previous?.Dispose();
            }
        }

        private async Task<Mat?> CaptureSmallGrayAsync(CancellationToken ct)
        {
            using Mat? frame = await _screen.CaptureAsync(ct).ConfigureAwait(false);
            if (frame == null || frame.Empty()) return null;

            Mat gray = ScarletGambitTemplateBank.EnsureGray(frame, out bool converted);
            try
            {
                var small = new Mat();
                Cv2.Resize(gray, small, new OpenCvSharp.Size(320, 180), 0, 0, InterpolationFlags.Area);
                return small;
            }
            finally
            {
                if (converted) gray.Dispose();
            }
        }

        private static double MeanAbsDiff(Mat a, Mat b)
        {
            using var diff = new Mat();
            Cv2.Absdiff(a, b, diff);
            return Cv2.Mean(diff).Val0;
        }
    }
}