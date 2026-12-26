namespace TrustSP.Models.Heading
{
    /// <summary>
    /// 小地图朝向识别参数（挂 AppConfig.Heading，照 PositionCapture 先例；改后下次 Start 生效）。
    /// </summary>
    public sealed class MinimapHeadingConfig
    {
        /// <summary>粗匹配旋转步长（度）：0~360 每步生成一个旋转模板。</summary>
        public int RotationStepDeg { get; set; } = 10;

        /// <summary>细匹配步长（度），在粗匹配最优角 ±粗步长 内进行。</summary>
        public int FineStepDeg { get; set; } = 2;

        /// <summary>置信度阈值（0~1），低于判识别失败。</summary>
        public double MinConfidence { get; set; } = 0.60;

        /// <summary>
        /// 箭头模板缩放目标尺寸（像素，有效字形长边，资产透明留白会先裁掉）。
        /// 默认 36：实测截图箭头字形约 40px；箭头 ROI 默认 58×54，旋转后外接框仍能完整容纳。
        /// </summary>
        public int ArrowTemplateSizePx { get; set; } = 36;

        /// <summary>
        /// 资产基准朝向（度）：Assets\SilverMaps\img_map_arrow.png 原图箭头朝上（0=上,90=右,180=下,270=左）。
        /// 实际朝向 = 模板旋转角 + 本值。
        /// </summary>
        public int AssetBaseHeadingDeg { get; set; } = 0;

        /// <summary>匹配中心允许偏离箭头 ROI 中心的最大距离（像素），超出一律判失败。</summary>
        public int MaxArrowCenterOffsetPx { get; set; } = 20;

        /// <summary>实时检测循环周期（毫秒）。</summary>
        public int LoopIntervalMs { get; set; } = 100;
    }
}
