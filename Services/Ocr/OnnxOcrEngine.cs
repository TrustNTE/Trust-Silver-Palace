using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;
using TrustSP.Models.Ocr;
using TrustSP.Services.Interfaces;

namespace TrustSP.Services.Ocr
{
    /// <summary>
    /// PP-OCR rec 单行识别引擎（ONNX Runtime，CPU）。
    /// 流程：裁剪图 → 边缘补边 → 缩放到高 48 → 归一化 [-1,1] → rec.onnx → CTC 解码 → 文本 + 平均置信度。
    /// 设计要点：
    ///   - InferenceSession 只建一次，Run 本身线程安全，可并发调用；
    ///   - 每次识别各自准备 Mat / float 缓冲，不共享中间结果，因此不需要一把大锁串行整个推理；
    ///   - 初始化加锁且幂等，失败原因保存在 InitErrorCode / InitErrorMessage，避免每次调用重复报错。
    /// </summary>
    internal sealed class OnnxOcrEngine : IDisposable
    {
        private const int BorderPx = 8;
        private const int MaxInputWidth = 1280;
        private const int DefaultWarmupWidth = 320;
        private const string LogTag = "[OCR]";

        private readonly OcrOptions _options;
        private readonly ILogService _log;
        private readonly object _initLock = new();

        private InferenceSession? _session;
        private string _inputName = string.Empty;
        private string[] _dict = Array.Empty<string>(); // _dict[i] 对应输出索引 i+1（0 是 CTC blank）
        private bool _hasSpace;                        // 输出末位是否为单独的空格类
        private int _inputH = 48;
        private int _fixedInputW = -1;                 // 模型若按固定宽度导出，此值 > 0
        private bool _initialized;
        private bool _ready;
        private bool _disposed;

        public OnnxOcrEngine(OcrOptions options, ILogService log)
        {
            _options = options ?? new OcrOptions();
            _log = log;
        }

        public bool IsReady => _ready;
        public OcrErrorCode InitErrorCode { get; private set; } = OcrErrorCode.None;
        public string InitErrorMessage { get; private set; } = string.Empty;
        public string? ModelPath { get; private set; }

        // ══════════════════ 初始化 ══════════════════

        /// <summary>幂等初始化：已成功或已失败都不会重复尝试，避免高频调用反复卡在失败路径。</summary>
        public bool EnsureInitialized()
        {
            if (_initialized) return _ready;
            lock (_initLock)
            {
                if (_initialized) return _ready;
                try
                {
                    InitializeCore();
                }
                catch (Exception ex)
                {
                    DisposeSession();
                    FailInit(OcrErrorCode.EngineInitFailed, $"引擎初始化异常：{FirstLine(ex.Message)}");
                }
                finally
                {
                    _initialized = true;
                }
                return _ready;
            }
        }

        private void FailInit(OcrErrorCode code, string message)
        {
            InitErrorCode = code;
            InitErrorMessage = message;
            _ready = false;
            _log.LogError($"{LogTag} {message}");
        }

        private void InitializeCore()
        {
            string? modelPath = OcrModelLocator.ResolveModelPath(_options);
            if (modelPath == null)
            {
                FailInit(OcrErrorCode.ModelNotFound,
                    $"未找到 OCR 模型 {_options.ModelFileName}，已搜索：{OcrModelLocator.DescribeSearchPaths(_options)}");
                return;
            }
            ModelPath = modelPath;
            string modelDir = Path.GetDirectoryName(modelPath) ?? string.Empty;

            if (!string.Equals(_options.ExecutionProvider?.Trim(), "CPU", StringComparison.OrdinalIgnoreCase))
                _log.LogWarning($"{LogTag} 执行提供器 '{_options.ExecutionProvider}' 暂不支持，已回退 CPU");

            using var so = NewSessionOptions();
            so.AppendExecutionProvider_CPU();
            _session = new InferenceSession(modelPath, so);
            _inputName = _session.InputMetadata.Keys.First();

            var inDims = _session.InputMetadata.Values.First().Dimensions;
            if (inDims.Length >= 4)
            {
                if (inDims[2] > 0) _inputH = inDims[2];
                if (inDims[3] > 0) _fixedInputW = inDims[3];
            }

            // 预热一次：既完成计算图初始化，也顺便拿到真实输出类别数用于字典校验
            int classes = WarmupAndGetClasses();
            if (classes <= 0)
            {
                DisposeSession();
                FailInit(OcrErrorCode.EngineInitFailed, "模型预热推理失败，无法确定输出类别数");
                return;
            }

            // 字典优先级：模型内嵌字典 → 目录下 txt 字典 → 同目录 rec.yml（新版导出常把字典放在 yml 里）
            bool dictLoaded = TryLoadEmbeddedDict(classes)
                              || TryLoadDictFromTxt(modelDir, classes)
                              || TryLoadDictFromRecYml(modelDir, classes);
            if (!dictLoaded)
            {
                DisposeSession();
                FailInit(OcrErrorCode.EngineInitFailed,
                    $"找不到与输出 {classes} 类匹配的 OCR 字典（{modelDir}）");
                return;
            }

            _ready = true;
            _log.LogInfo($"{LogTag} 引擎就绪 | 模型 {modelPath} | EP=CPU | 输入 {_inputH}x" +
                         $"{(_fixedInputW > 0 ? _fixedInputW.ToString() : "动态")} | 字典 {_dict.Length} 字" +
                         $"{(_hasSpace ? " + 空格" : "")} | 输出 {classes} 类");
        }

        private SessionOptions NewSessionOptions()
        {
            var so = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            };
            // 只调整计算线程数；0 表示交给 ORT 按 CPU 核心自行决定，不额外包 Task.Run
            if (_options.IntraOpNumThreads > 0)
                so.IntraOpNumThreads = _options.IntraOpNumThreads;
            return so;
        }

        private int WarmupAndGetClasses()
        {
            try
            {
                int w = _fixedInputW > 0 ? _fixedInputW : DefaultWarmupWidth;
                var dummy = new DenseTensor<float>(new[] { 1, 3, _inputH, w });
                using var results = _session!.Run(new[]
                {
                    NamedOnnxValue.CreateFromTensor(_inputName, dummy),
                });
                var outDims = results.First().AsTensor<float>().Dimensions;
                return outDims[^1] > 0 ? outDims[^1] : -1;
            }
            catch (Exception ex)
            {
                _log.LogError($"{LogTag} 预热推理失败：{FirstLine(ex.Message)}");
                return -1;
            }
        }

        private bool TryLoadEmbeddedDict(int classes)
        {
            try
            {
                var map = _session!.ModelMetadata.CustomMetadataMap;
                string? dictStr = null;
                foreach (string key in new[] { "character", "dictionary", "dict" })
                {
                    if (map.TryGetValue(key, out string? v) && !string.IsNullOrEmpty(v))
                    {
                        dictStr = v;
                        break;
                    }
                }
                if (dictStr == null)
                {
                    _log.LogDebug($"{LogTag} 模型无内嵌字典，尝试读取目录字典");
                    return false;
                }

                var lines = dictStr.Split('\n')
                    .Select(l => l.TrimEnd('\r'))
                    .Where(l => l.Length > 0)
                    .ToArray();

                if (classes == lines.Length + 1 || classes == lines.Length + 2)
                {
                    _dict = lines;
                    _hasSpace = classes == lines.Length + 2;
                    return true;
                }

                _log.LogWarning($"{LogTag} 内嵌字典（{lines.Length} 行）与输出 {classes} 类不符，尝试文件字典");
                return false;
            }
            catch (Exception ex)
            {
                _log.LogDebug($"{LogTag} 读取模型元数据失败：{FirstLine(ex.Message)}，尝试文件字典");
                return false;
            }
        }

        private bool TryLoadDictFromTxt(string modelDir, int classes)
        {
            foreach (string name in new[] { "ppocrv6_dict.txt", "ppocrv6_tiny_dict.txt", "ppocr_keys_v1.txt" })
            {
                string path = Path.Combine(modelDir, name);
                if (!File.Exists(path)) continue;

                var lines = File.ReadAllLines(path)
                    .Select(l => l.TrimEnd('\r', ' '))
                    .Where(l => l.Length > 0)
                    .ToArray();

                // CTC 输出维度 = blank(1) + 字典行数（+1 若导出时额外带空格类）
                if (classes == lines.Length + 1 || classes == lines.Length + 2)
                {
                    _dict = lines;
                    _hasSpace = classes == lines.Length + 2;
                    return true;
                }
                _log.LogWarning($"{LogTag} 字典 {name}（{lines.Length} 行）与输出 {classes} 类不符，跳过");
            }
            return false;
        }

        /// <summary>
        /// 从同目录 rec.yml 的 character_dict 解析字典（按行读取，避免引入 YAML 依赖）。
        /// 规则与 PaddleOCR 一致：类别数 = 字典行数 + 1（blank）或 + 2（blank + 空格）。
        /// </summary>
        private bool TryLoadDictFromRecYml(string modelDir, int classes)
        {
            string path = Path.Combine(modelDir, "rec.yml");
            if (!File.Exists(path)) return false;

            try
            {
                var entries = new List<string>();
                bool inDict = false;
                foreach (string line in File.ReadAllLines(path))
                {
                    if (!inDict)
                    {
                        if (line.Trim() == "character_dict:") inDict = true;
                        continue;
                    }
                    string trimmed = line.Trim();
                    if (trimmed.StartsWith("- ", StringComparison.Ordinal))
                    {
                        entries.Add(UnquoteYamlScalar(trimmed.Substring(2)));
                    }
                    else if (trimmed.Length > 0 && !trimmed.StartsWith("#", StringComparison.Ordinal))
                    {
                        break; // character_dict 列表结束
                    }
                }

                if (entries.Count == 0) return false;
                if (classes == entries.Count + 1 || classes == entries.Count + 2)
                {
                    _dict = entries.ToArray();
                    _hasSpace = classes == entries.Count + 2;
                    _log.LogInfo($"{LogTag} 使用 rec.yml 字典（{entries.Count} 字，输出 {classes} 类）");
                    return true;
                }
                _log.LogWarning($"{LogTag} rec.yml 字典（{entries.Count} 行）与输出 {classes} 类不符，跳过");
                return false;
            }
            catch (Exception ex)
            {
                _log.LogWarning($"{LogTag} 解析 rec.yml 失败：{FirstLine(ex.Message)}");
                return false;
            }
        }

        private static string UnquoteYamlScalar(string s)
        {
            s = s.Trim();
            if (s.Length >= 2 &&
                ((s[0] == '\'' && s[^1] == '\'') || (s[0] == '"' && s[^1] == '"')))
                return s.Substring(1, s.Length - 2);
            return s;
        }

        // ══════════════════ 识别 ══════════════════

        /// <summary>对已裁剪好的单行图执行识别；crop 所有权仍归调用方，内部行为与调用方可并发。</summary>
        public OcrResult RecognizeCrop(Mat crop, OcrRegion actualRegion, CancellationToken ct)
        {
            if (!EnsureInitialized())
            {
                return OcrResult.Fail(
                    InitErrorCode == OcrErrorCode.None ? OcrErrorCode.EngineInitFailed : InitErrorCode,
                    string.IsNullOrEmpty(InitErrorMessage) ? "OCR 引擎未就绪" : InitErrorMessage,
                    actualRegion);
            }
            ct.ThrowIfCancellationRequested();

            var sw = Stopwatch.StartNew();
            try
            {
                using var bgr = ToBgr(crop);
                using var bordered = new Mat();
                // 四周复制边缘 8px：ROI 可能紧贴字形，rec-only 没有检测模型兜底，补边可避免笔画被切掉
                Cv2.CopyMakeBorder(bgr, bordered, BorderPx, BorderPx, BorderPx, BorderPx, BorderTypes.Replicate);

                var input = BuildInput(bordered);
                using var results = _session!.Run(new[]
                {
                    NamedOnnxValue.CreateFromTensor(_inputName, input),
                });
                var output = results.First().AsTensor<float>();
                var (raw, score) = CtcDecode(output);
                sw.Stop();

                string text = Clean(raw);
                double finalScore = string.IsNullOrEmpty(text) ? 0 : score;
                return OcrResult.Ok(text, finalScore, sw.ElapsedMilliseconds, actualRegion);
            }
            catch (Exception ex)
            {
                sw.Stop();
                string msg = FirstLine(ex.Message);
                _log.LogError($"{LogTag} 识别异常：{msg}");
                return OcrResult.Fail(OcrErrorCode.InferenceFailed, msg, actualRegion);
            }
        }

        private static Mat ToBgr(Mat image)
        {
            if (image.Channels() == 4)
            {
                var m = new Mat();
                Cv2.CvtColor(image, m, ColorConversionCodes.BGRA2BGR);
                return m;
            }
            if (image.Channels() == 1)
            {
                var m = new Mat();
                Cv2.CvtColor(image, m, ColorConversionCodes.GRAY2BGR);
                return m;
            }
            return image.Clone();
        }

        /// <summary>缩放到高 48、宽按比例（8 对齐，上限 1280），归一化 x/127.5-1，BGR 通道序，CHW 布局。</summary>
        private DenseTensor<float> BuildInput(Mat bgr)
        {
            int h = bgr.Height, w = bgr.Width;
            int targetW = _fixedInputW > 0
                ? _fixedInputW
                : Math.Min(MaxInputWidth, ((int)Math.Ceiling(_inputH * (float)w / h) + 7) / 8 * 8);

            using var resized = new Mat();
            Cv2.Resize(bgr, resized, new OpenCvSharp.Size(targetW, _inputH), 0, 0, InterpolationFlags.Linear);

            var buffer = new float[3 * _inputH * targetW];
            Mat[] chans = resized.Split(); // B, G, R —— 与 PaddleOCR 的 BGR 输入一致
            try
            {
                for (int c = 0; c < 3; c++)
                {
                    chans[c].GetArray(out byte[] plane);
                    int off = c * _inputH * targetW;
                    for (int i = 0; i < plane.Length; i++)
                        buffer[off + i] = plane[i] / 127.5f - 1f;
                }
            }
            finally
            {
                foreach (var m in chans) m.Dispose();
            }

            return new DenseTensor<float>(new Memory<float>(buffer), new[] { 1, 3, _inputH, targetW });
        }

        /// <summary>
        /// CTC 解码：逐帧 argmax，折叠连续重复，跳过 blank(0)，按字典映射。
        /// 置信度取每个实际输出字符在对应时间步上的 softmax 概率平均值；空文本为 0。
        /// 兼容 [1,T,C] / [T,1,C] / [T,C] 三种导出布局（batch 维恒为 1）。
        /// </summary>
        private (string Text, double AverageScore) CtcDecode(Tensor<float> output)
        {
            var dims = output.Dimensions;
            long total = 1;
            foreach (int d in dims) total *= d;
            int classes = dims[^1];
            if (classes <= 0) return (string.Empty, 0);
            int tLen = (int)(total / classes);
            if (tLen <= 0) return (string.Empty, 0);

            var sb = new StringBuilder(tLen);
            double probSum = 0;
            int counted = 0;
            int prev = -1;

            for (int t = 0; t < tLen; t++)
            {
                int best = 0;
                float bestVal = float.NegativeInfinity;
                double sumAll = 0;
                for (int c = 0; c < classes; c++)
                {
                    float v = ReadLogit(output, dims, t, c);
                    sumAll += v;
                    if (v > bestVal)
                    {
                        bestVal = v;
                        best = c;
                    }
                }
                // 部分导出模型最后一层已内置 softmax（各时间步概率和≈1），此时不能再 softmax 一次，
                // 否则置信度会被压到接近 0；以概率和是否接近 1 来区分“概率输出”和“原始 logits”。
                bool looksLikeProbabilities = bestVal >= 0 && bestVal <= 1.0001f
                                              && sumAll >= 0.5 && sumAll <= 1.5;

                if (best != prev && best != 0)
                {
                    string ch = CharAt(best);
                    if (ch.Length > 0)
                    {
                        sb.Append(ch);
                        double prob = bestVal;
                        if (!looksLikeProbabilities)
                        {
                            // 原始 logits：相对 bestVal 求 softmax 分母，避免 exp 溢出
                            double sumExp = 0;
                            for (int c = 0; c < classes; c++)
                                sumExp += Math.Exp(ReadLogit(output, dims, t, c) - bestVal);
                            prob = sumExp > 0 ? 1.0 / sumExp : 0;
                        }
                        probSum += prob;
                        counted++;
                    }
                }
                prev = best;
            }

            return (sb.ToString(), counted > 0 ? probSum / counted : 0);
        }

        private static float ReadLogit(Tensor<float> output, ReadOnlySpan<int> dims, int t, int c) => dims.Length switch
        {
            3 => dims[0] == 1 ? output[0, t, c] : output[t, 0, c],
            _ => output[t, c],
        };

        private string CharAt(int idx)
        {
            if (idx <= 0) return string.Empty;               // CTC blank
            if (idx <= _dict.Length) return _dict[idx - 1];
            if (_hasSpace && idx == _dict.Length + 1) return " ";
            return string.Empty;
        }

        // 保留中英文、数字、下划线及常见符号，去掉 rec 模型偶发吐出的占位/控制字符
        private static string Clean(string raw) =>
            string.IsNullOrEmpty(raw) ? string.Empty : Regex.Replace(raw, @"[^\w:\u4e00-\u9fa5]", "");

        private static string FirstLine(string? message)
        {
            if (string.IsNullOrEmpty(message)) return string.Empty;
            int idx = message.IndexOfAny(new[] { '\r', '\n' });
            return idx >= 0 ? message.Substring(0, idx) : message;
        }

        private void DisposeSession()
        {
            try
            {
                _session?.Dispose();
            }
            catch
            {
                // 释放失败不影响失败状态上报
            }
            _session = null;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            lock (_initLock)
            {
                DisposeSession();
                _ready = false;
                _initialized = true;
            }
        }
    }
}