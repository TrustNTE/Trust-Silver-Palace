using CommunityToolkit.Mvvm.ComponentModel;

namespace TrustSP.Models.TaskConfigs
{
    /// <summary>
    /// 自动兑奖码识别参数。所有 ROI 均为 1920×1080 归一化帧上的绝对坐标。
    /// 业务层只消费识别中心点，由 IInputRouter 统一换算到游戏窗口。
    /// </summary>
    public sealed partial class AutoRedeemConfig : ObservableObject
    {
        [ObservableProperty] private double _matchThreshold = 0.8;
        [ObservableProperty] private int _goToTimeoutMs = 12000;  // 等待「前往」的超时：账户页加载慢时给足时间，超时后还会重点一次账户页签再等
        [ObservableProperty] private int _navTimeoutMs = 8000;
        [ObservableProperty] private int _outcomeTimeoutMs = 8000;
        [ObservableProperty] private int _maxCodeAttempts = 3;
        [ObservableProperty] private int _escDelayMs = 1200;
        [ObservableProperty] private int _afterClickDelayMs = 1500;
        [ObservableProperty] private int _textInjectDelayMs = 15;
        [ObservableProperty] private int _pasteDelayMs = 300;   // 对齐 TrustNTE：注入完兑奖码后、点确认前的稳定等待
        [ObservableProperty] private bool _enableDebugLog = true;

        // 角色 UID 的 OCR 区域（主界面左下角数字段）：用于按 UID 记录领取进度、识别换号
        public string RoiUid { get; set; } = "83,1046,203,1069";
        // 角色 UID 只接受纯阿拉伯数字（中文/字母/符号一律判识别失败，防止 OCR 误读污染记录）
        public string UidRegex { get; set; } = "^[0-9]{5,15}$";
        public string RoiSettings { get; set; } = "1522,299,1597,361";
        public string RoiAccount { get; set; } = "1103,26,1172,99";
        public string RoiGoTo { get; set; } = "1582,868,1668,925";
        public string RoiRedeemPage { get; set; } = "560,377,678,444";
        public string RoiEnterCode { get; set; } = "901,503,1028,551";
        public string RoiConfirm { get; set; } = "1084,599,1175,670";
        public string RoiSuccess { get; set; } = "768,504,899,559";
        public string RoiSuccessConfirm { get; set; } = "906,598,1014,684";   // “兑换成功”提示弹窗里的确认按钮（屏幕中间，和输入弹窗的确认按钮位置不同）
        public string RoiInvalid { get; set; } = "813,126,951,205";
        public string RoiDuplicate { get; set; } = "1013,120,1148,197";
        public string RoiNotEligible { get; set; } = "954,103,1142,208";   // “暂不可兑换，请确认兑换资格”提示（无资格），与无效/重复同档
        public string RoiCancel { get; set; } = "717,587,880,693";
        // 兑奖码合法字符：字母（大小写）、汉字、数字都允许，只排除特殊符号（空格/标点等）；不限长度
        public string CodeRegex { get; set; } = "^[A-Za-z0-9\\u4e00-\\u9fff]+$";
    }
}
