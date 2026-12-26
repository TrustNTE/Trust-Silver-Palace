using CommunityToolkit.Mvvm.ComponentModel;

namespace TrustSP.Models.TaskConfigs
{
    /// <summary>
    /// 地图追踪（小地图朝向）配置。
    /// ROI 坐标均为 1080P 逻辑坐标（AutomationService.GetLatestFrame() 已归一化到 1920×1080）。
    /// </summary>
    public partial class MapMatchConfig : ObservableObject
    {
        // 白银之城 1080P 实测：小地图整块 ROI 98,50→274,227；中心箭头 ROI 162,113→220,167。
        [ObservableProperty] private int _minimapRoiX = 98;
        [ObservableProperty] private int _minimapRoiY = 50;
        [ObservableProperty] private int _minimapRoiWidth = 176;
        [ObservableProperty] private int _minimapRoiHeight = 177;

        [ObservableProperty] private int _arrowRoiX = 162;
        [ObservableProperty] private int _arrowRoiY = 113;
        [ObservableProperty] private int _arrowRoiWidth = 58;
        [ObservableProperty] private int _arrowRoiHeight = 54;

        /// <summary>小地图预览时是否保存采样图到 Data\MapDebug\MinimapSamples（采集数据用）</summary>
        [ObservableProperty] private bool _saveMinimapSamples = true;

        /// <summary>小地图预览窗口的显示缩放倍数（1=原尺寸，4=放大 4 倍）</summary>
        [ObservableProperty] private double _previewZoom = 2.0;
    }
}
