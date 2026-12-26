namespace TrustSP.Models.Ocr
{
    /// <summary>OCR 服务配置（模型路径、线程数、执行提供器、预热与置信度阈值）。</summary>
    public sealed class OcrOptions
    {
        /// <summary>
        /// 模型目录。为空时按以下顺序相对程序目录自动探测：
        /// Assets\Models\Ocr_Models → Assets\Ocr_Models → Assets\NTE-Ocr_Models。
        /// </summary>
        public string? ModelDirectory { get; set; }

        /// <summary>识别模型文件名（默认 rec.onnx）。</summary>
        public string ModelFileName { get; set; } = "rec.onnx";

        /// <summary>ONNX Runtime 计算线程数；0 = 由 ORT 自行决定。</summary>
        public int IntraOpNumThreads { get; set; }

        /// <summary>执行提供器；目前仅支持 CPU（其他值会告警并回退 CPU）。</summary>
        public string ExecutionProvider { get; set; } = "CPU";

        /// <summary>是否在启动时主动预热（默认 false：首次识别时再惰性加载，避免卡界面）。</summary>
        public bool WarmupOnStartup { get; set; }

        /// <summary>
        /// 置信度阈值：0 = 不启用（默认，原文原样返回）。
        /// 大于 0 时，平均置信度低于该值的结果会清空 Text（Score 仍保留，Succeeded 仍为 true）。
        /// </summary>
        public double MinScore { get; set; }
    }
}