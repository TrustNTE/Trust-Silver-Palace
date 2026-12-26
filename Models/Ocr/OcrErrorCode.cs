namespace TrustSP.Models.Ocr
{
    /// <summary>OCR 识别失败原因。成功时为 None。</summary>
    public enum OcrErrorCode
    {
        None = 0,
        /// <summary>传入的画面为空或无法读取。</summary>
        InvalidImage = 1,
        /// <summary>区域宽高 ≤ 0 等参数错误。</summary>
        InvalidRegion = 2,
        /// <summary>区域与画面完全没有交集。</summary>
        RegionOutOfBounds = 3,
        /// <summary>模型文件不存在。</summary>
        ModelNotFound = 4,
        /// <summary>模型加载 / 预热 / 字典匹配失败。</summary>
        EngineInitFailed = 5,
        /// <summary>推理过程抛出异常。</summary>
        InferenceFailed = 6,
    }
}