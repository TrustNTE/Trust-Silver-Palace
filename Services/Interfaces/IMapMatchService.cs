using OpenCvSharp;
using System;
using System.Threading.Tasks;

namespace TrustSP.Services.Interfaces
{
    /// <summary>
    /// 小地图匹配大地图的服务接口。
    /// </summary>
    public interface IMapMatchService
    {
        /// <summary>
        /// 尝试在小地图中提取特征，并匹配到大地图上。
        /// </summary>
        /// <param name="fullScreenFrame">当前游戏全屏截图。</param>
        /// <param name="centerX">小地图中心 X 坐标（全屏基准模版）。</param>
        /// <param name="centerY">小地图中心 Y 坐标（全屏基准模版）。</param>
        /// <param name="radius">小地图半径。</param>
        /// <returns>匹配成功返回大地图上的坐标，失败返回 null。</returns>
        Point? MatchMiniMapToBigMap(Mat fullScreenFrame, int centerX, int centerY, int radius);

        /// <summary>
        /// 从全屏帧中按矩形 ROI 裁取小地图画面（BGR 深拷贝，调用方负责 Dispose）。
        /// </summary>
        /// <param name="fullScreenFrame">当前游戏全屏截图（BGR）。</param>
        /// <param name="x">ROI 左上角 X（1080P 逻辑坐标）。</param>
        /// <param name="y">ROI 左上角 Y（1080P 逻辑坐标）。</param>
        /// <param name="width">ROI 宽度（像素）。</param>
        /// <param name="height">ROI 高度（像素）。</param>
        /// <param name="saveToFile">是否同时保存采样图到 Data\MapDebug\MinimapSamples。</param>
        /// <returns>裁取区域图；参数非法或越界返回 null。</returns>
        Mat? ExtractRegion(Mat fullScreenFrame, int x, int y, int width, int height, bool saveToFile);

        /// <summary>
        /// 从全屏帧中裁取小地图取值区（取值圆外接矩形的原始图像），用于小地图预览与数据采集。
        /// </summary>
        /// <param name="fullScreenFrame">当前游戏全屏截图（BGR）。</param>
        /// <param name="centerX">取值圆心 X（1080P 逻辑坐标）。</param>
        /// <param name="centerY">取值圆心 Y（1080P 逻辑坐标）。</param>
        /// <param name="radius">取值半径（像素）。</param>
        /// <param name="saveToFile">是否同时把采样图保存到 Data\MapDebug\MinimapSamples（带时间戳，自动清理旧文件）。</param>
        /// <returns>裁取区域图（深拷贝 BGR，调用方负责 Dispose）；参数非法或取值区越界返回 null。</returns>
        Mat? ExtractMinimapSample(Mat fullScreenFrame, int centerX, int centerY, int radius, bool saveToFile);

        /// <summary>
        /// 触发大地图等重资产的后台预热（幂等、不阻塞）。
        /// 大地图在后台线程懒加载，调用本方法只是让它尽早开始；加载完成前匹配返回 null。
        /// </summary>
        void Warmup();
    }
}