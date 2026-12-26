using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;

namespace TrustSP.Infrastructure.ScarletGambit
{
    /// <summary>单张裁剪图的 OCR 结果（PP-OCRv5 rec 只需给出文本与置信度）。</summary>
    public sealed class ScarletOcrResult
    {
        public string Text { get; init; } = string.Empty;
        public double Confidence { get; init; }
        public bool IsEmpty => string.IsNullOrWhiteSpace(Text);
    }

    /// <summary>
    /// OCR 识别抽象：输入已经按 ROI 裁好的单行图片，返回文本和置信度。
    /// 项目里的 PP-OCRv5 rec 实现完成后，写一个适配器挂到这个接口即可，识别/主流程无需改动。
    /// </summary>
    public interface IScarletOcrReader
    {
        Task<ScarletOcrResult> RecognizeAsync(Mat croppedImage, CancellationToken ct = default);
    }

    /// <summary>
    /// OCR 尚未接入时的占位实现：永远返回空文本，调用方按“未识别到文字”走保守分支。
    /// </summary>
    public sealed class UnavailableScarletOcrReader : IScarletOcrReader
    {
        public Task<ScarletOcrResult> RecognizeAsync(Mat croppedImage, CancellationToken ct = default)
            => Task.FromResult(new ScarletOcrResult());
    }
}