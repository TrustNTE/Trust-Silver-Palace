namespace TrustSP.Models.Ocr
{
    /// <summary>
    /// 单次 OCR 识别结果。Succeeded 只表示“引擎是否正常跑完”，是否有文字看 HasText / Text。
    /// rec 模型为单行识别，不提供按行拆分结果。
    /// </summary>
    public sealed class OcrResult
    {
        /// <summary>引擎是否正常完成识别（不区分是否识别到文字）。</summary>
        public bool Succeeded { get; init; }

        /// <summary>是否识别到非空文字。</summary>
        public bool HasText => Succeeded && !string.IsNullOrWhiteSpace(Text);

        /// <summary>识别出的文字（未识别到为空串）。</summary>
        public string Text { get; init; } = string.Empty;

        /// <summary>平均置信度 0~1；空结果为 0。</summary>
        public double Score { get; init; }

        /// <summary>预处理 + 推理耗时（毫秒）。</summary>
        public long ElapsedMs { get; init; }

        /// <summary>实际参与识别的区域（帧像素坐标，部分越界时为此裁剪后的区域）。</summary>
        public OcrRegion ActualRegion { get; init; }

        /// <summary>失败原因码；成功为 None。</summary>
        public OcrErrorCode ErrorCode { get; init; } = OcrErrorCode.None;

        /// <summary>失败原因说明；成功为空串。</summary>
        public string ErrorMessage { get; init; } = string.Empty;

        public static OcrResult Ok(string text, double score, long elapsedMs, OcrRegion actualRegion) => new()
        {
            Succeeded = true,
            Text = text ?? string.Empty,
            Score = score,
            ElapsedMs = elapsedMs,
            ActualRegion = actualRegion,
            ErrorCode = OcrErrorCode.None,
            ErrorMessage = string.Empty,
        };

        public static OcrResult Fail(OcrErrorCode code, string message, OcrRegion actualRegion = default) => new()
        {
            Succeeded = false,
            Text = string.Empty,
            Score = 0,
            ElapsedMs = 0,
            ActualRegion = actualRegion,
            ErrorCode = code,
            ErrorMessage = message ?? string.Empty,
        };

        /// <summary>复制一份结果并替换文字（用于置信度阈值过滤后清空文字）。</summary>
        public OcrResult WithText(string text) => new()
        {
            Succeeded = Succeeded,
            Text = text ?? string.Empty,
            Score = Score,
            ElapsedMs = ElapsedMs,
            ActualRegion = ActualRegion,
            ErrorCode = ErrorCode,
            ErrorMessage = ErrorMessage,
        };

        public override string ToString() => Succeeded
            ? $"'{Text}' score={Score:F2} {ElapsedMs}ms {ActualRegion}"
            : $"失败[{ErrorCode}] {ErrorMessage}";
    }
}