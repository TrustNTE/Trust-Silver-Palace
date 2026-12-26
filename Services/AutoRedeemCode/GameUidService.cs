using OpenCvSharp;
using System;
using System.Text.RegularExpressions;
using TrustSP.Models.Ocr;
using TrustSP.Services.Interfaces;
using TrustSP.Services.Ocr;

namespace TrustSP.Services.AutoRedeemCode
{
    /// <summary>角色 UID 读取入口：固定 OCR 区域 + 纯数字校验。</summary>
    public interface IGameUidService
    {
        /// <summary>对指定帧做 OCR 读角色 UID；识别失败或不是纯阿拉伯数字返回 null。</summary>
        string? TryReadUid(Mat frame);

        /// <summary>对当前最新帧做 OCR 读角色 UID；引擎未运行/无帧返回 null。</summary>
        string? TryReadCurrentUid();
    }

    /// <summary>
    /// 角色 UID 的 OCR 实现（ROI 默认 83,1044,212,1076，主界面/设置页左下角都在）。
    /// 只接受纯阿拉伯数字：OCR 原文里带中文、字母或任何非数字字符一律判识别失败，避免误读写进领取记录。
    /// </summary>
    public sealed class GameUidService : IGameUidService
    {
        private readonly AutomationService _automation;
        private readonly IOcrService _ocr;
        private readonly IConfigService _config;
        private readonly ILogService _log;

        public GameUidService(
            AutomationService automation,
            IOcrService ocr,
            IConfigService config,
            ILogService log)
        {
            _automation = automation;
            _ocr = ocr;
            _config = config;
            _log = log;
        }

        public string? TryReadCurrentUid()
        {
            using Mat? frame = _automation.GetLatestFrame();
            if (frame == null || frame.Empty()) return null;
            return TryReadUid(frame);
        }

        public string? TryReadUid(Mat frame)
        {
            var cfg = _config.Load().AutoRedeem;
            if (!TryParseRoi(cfg.RoiUid, out OcrRegion region))
            {
                _log.LogWarning($"[角色UID] RoiUid 配置无效：{cfg.RoiUid}");
                return null;
            }

            OcrResult result = _ocr.RecognizeRegion(frame, region);
            if (!result.Succeeded || string.IsNullOrWhiteSpace(result.Text))
                return null;

            string? uid = NormalizeUid(result.Text, cfg.UidRegex);
            if (uid == null)
            {
                // 只记录 DEBUG：OCR 偶尔把半个字符/噪点识别成中文是常态，不是流程错误
                _log.LogDebug($"[角色UID] OCR 原文“{result.Text}”（{result.Score:F2}）不是纯阿拉伯数字，已丢弃。");
                return null;
            }
            return uid;
        }

        /// <summary>
        /// 只接受纯阿拉伯数字：去掉空白与首尾的分隔符后，逐字符检查 0-9，再按 UidRegex 校验长度；
        /// 任何中文/字母/符号混入都返回 null（防止 OCR 误读被当成 UID 写进领取记录）。
        /// </summary>
        internal static string? NormalizeUid(string? raw, string? pattern)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string text = raw.Trim().Replace(" ", string.Empty).Replace("\u3000", string.Empty);
            text = text.Trim(':', '：', '.', '。', ',', '，', ';', '；', '_', '-', '|');
            if (text.Length == 0) return null;
            foreach (char ch in text)
            {
                if (ch < '0' || ch > '9') return null;
            }
            string regex = string.IsNullOrWhiteSpace(pattern) ? "^[0-9]{5,15}$" : pattern;
            return Regex.IsMatch(text, regex, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)) ? text : null;
        }

        private static bool TryParseRoi(string? value, out OcrRegion region)
        {
            region = default;
            if (string.IsNullOrWhiteSpace(value)) return false;
            string[] parts = value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 4) return false;
            if (!int.TryParse(parts[0], out int x1) || !int.TryParse(parts[1], out int y1) ||
                !int.TryParse(parts[2], out int x2) || !int.TryParse(parts[3], out int y2)) return false;
            if (x2 <= x1 || y2 <= y1) return false;
            region = OcrRegion.From(x1, y1, x2, y2);
            return true;
        }
    }
}