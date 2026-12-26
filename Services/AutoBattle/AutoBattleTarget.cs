using OpenCvSharp;

namespace TrustSP.Services.AutoBattle
{
    /// <summary>自动战斗的一张模板定义：名称、文件名、1080P 逻辑 ROI（x,y,w,h）。</summary>
    public sealed record AutoBattleTarget(string Name, string FileName, Rect Roi)
    {
        /// <summary>模板灰度图；文件缺失或读取失败时为 null（跳过匹配）。</summary>
        public Mat? Template { get; set; }
    }

    /// <summary>一帧内某张模板的匹配结果；Matched 时 CenterX/CenterY 为命中中心（1080P 逻辑坐标）。</summary>
    public readonly record struct AutoBattleProbe(string Name, bool Matched, double Score, int CenterX, int CenterY);
}