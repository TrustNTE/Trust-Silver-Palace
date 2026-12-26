using OpenCvSharp;
using System;

namespace TrustSP.Models.Heading
{
    /// <summary>
    /// 小地图箭头朝向识别结果（纯数据）。
    /// 角度约定：小地图截图坐标系，0°=正上，顺时针为正，[0,360)。
    /// ArrowBounds / ArrowCenter 为小地图 ROI 裁剪图内坐标，供预览窗口画框用。
    /// </summary>
    public sealed record HeadingResult(
        double HeadingDegrees,
        double Confidence,
        Rect ArrowBounds,
        Point2f ArrowCenter,
        DateTime Timestamp);
}
