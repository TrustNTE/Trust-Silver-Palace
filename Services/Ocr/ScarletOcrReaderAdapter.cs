using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;
using TrustSP.Infrastructure.ScarletGambit;
using TrustSP.Models.Ocr;

namespace TrustSP.Services.Ocr
{
    /// <summary>
    /// 红藤秘弈 IScarletOcrReader → IOcrService 的适配器。
    /// 保留业务侧原有契约，识别/主流程仍按已裁剪的 Mat 调用，不感知底层 OCR 实现，
    /// 后续替换模型或服务时只需改 DI 注册，不需要改业务代码。
    /// </summary>
    public sealed class ScarletOcrReaderAdapter : IScarletOcrReader
    {
        private readonly IOcrService _ocr;

        public ScarletOcrReaderAdapter(IOcrService ocr) => _ocr = ocr;

        public async Task<ScarletOcrResult> RecognizeAsync(Mat croppedImage, CancellationToken ct = default)
        {
            if (croppedImage == null || croppedImage.IsDisposed || croppedImage.Empty())
                return new ScarletOcrResult();

            var region = OcrRegion.From(0, 0, croppedImage.Width, croppedImage.Height);
            var result = await _ocr.RecognizeRegionAsync(croppedImage, region, ct).ConfigureAwait(false);
            return new ScarletOcrResult
            {
                Text = result.HasText ? result.Text : string.Empty,
                Confidence = result.Score,
            };
        }
    }
}