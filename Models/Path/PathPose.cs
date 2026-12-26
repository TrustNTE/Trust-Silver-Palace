using System;

namespace TrustSP.Models.Pathing
{
    /// <summary>走位控制器使用的定位姿态快照（厘米），屏蔽具体定位来源（旧协议 / 白银抓包）。</summary>
    public readonly record struct PathPose(double X, double Y, DateTime Timestamp);
}