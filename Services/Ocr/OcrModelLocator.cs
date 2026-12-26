using System;
using System.Collections.Generic;
using System.IO;
using TrustSP.Models.Ocr;

namespace TrustSP.Services.Ocr
{
    /// <summary>按配置或默认候选目录定位 OCR 模型文件。</summary>
    internal static class OcrModelLocator
    {
        private static readonly string[] DefaultRelativeDirs =
        {
            Path.Combine("Assets", "Models", "Ocr_Models"),
            Path.Combine("Assets", "Ocr_Models"),
            Path.Combine("Assets", "NTE-Ocr_Models"),
        };

        public static string? ResolveModelPath(OcrOptions options)
        {
            string fileName = string.IsNullOrWhiteSpace(options.ModelFileName) ? "rec.onnx" : options.ModelFileName;
            foreach (string dir in CandidateDirectories(options))
            {
                string path = Path.Combine(dir, fileName);
                if (File.Exists(path)) return path;
            }
            return null;
        }

        public static string DescribeSearchPaths(OcrOptions options)
        {
            string fileName = string.IsNullOrWhiteSpace(options.ModelFileName) ? "rec.onnx" : options.ModelFileName;
            var parts = new List<string>();
            foreach (string dir in CandidateDirectories(options))
                parts.Add(Path.Combine(dir, fileName));
            return string.Join(" ; ", parts);
        }

        private static IEnumerable<string> CandidateDirectories(OcrOptions options)
        {
            if (!string.IsNullOrWhiteSpace(options.ModelDirectory))
            {
                string dir = Path.IsPathRooted(options.ModelDirectory)
                    ? options.ModelDirectory
                    : Path.Combine(AppContext.BaseDirectory, options.ModelDirectory);
                yield return dir;
                yield break;
            }
            foreach (string rel in DefaultRelativeDirs)
                yield return Path.Combine(AppContext.BaseDirectory, rel);
        }
    }
}