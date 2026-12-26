using System;

namespace TrustSP.Models.Ocr
{
    /// <summary>
    /// 帧像素坐标系下的矩形区域（左上包含、右下不包含）。
    /// 只表达原始帧的像素坐标，不做 1920x1080 逻辑坐标换算 —— 需要换算时由调用方布局层先算好。
    /// </summary>
    public readonly record struct OcrRegion(int X1, int Y1, int X2, int Y2)
    {
        public int Width => X2 - X1;
        public int Height => Y2 - Y1;
        public bool IsEmpty => Width <= 0 || Height <= 0;

        /// <summary>按 x1,y1,x2,y2 创建区域。</summary>
        public static OcrRegion From(int x1, int y1, int x2, int y2) => new(x1, y1, x2, y2);

        /// <summary>按左上角坐标 + 宽高创建区域。</summary>
        public static OcrRegion FromXYWH(int x, int y, int width, int height) => new(x, y, x + width, y + height);

        /// <summary>
        /// 与帧范围求交集（部分越界裁到画面边界）。
        /// 宽高 ≤ 0 或完全落在画面外返回 false，此时 actual 为 default。
        /// </summary>
        public bool TryIntersect(int frameWidth, int frameHeight, out OcrRegion actual)
        {
            actual = default;
            if (frameWidth <= 0 || frameHeight <= 0 || IsEmpty) return false;

            int x1 = Math.Clamp(X1, 0, frameWidth);
            int y1 = Math.Clamp(Y1, 0, frameHeight);
            int x2 = Math.Clamp(X2, 0, frameWidth);
            int y2 = Math.Clamp(Y2, 0, frameHeight);
            if (x2 <= x1 || y2 <= y1) return false;

            actual = new OcrRegion(x1, y1, x2, y2);
            return true;
        }

        /// <summary>区域是否完全位于帧内（不裁剪）。</summary>
        public bool IsFullyInside(int frameWidth, int frameHeight) =>
            X1 >= 0 && Y1 >= 0 && X2 <= frameWidth && Y2 <= frameHeight;

        public override string ToString() => $"({X1},{Y1})-({X2},{Y2}) {Width}x{Height}";
    }
}