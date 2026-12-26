using System.Text.Json.Serialization;

namespace TrustSP.Models.AutoBattle
{
    /// <summary>自动战斗模式（持久化到 AppConfig.AutoBattleMode，枚举序列化为字符串，调整顺序不破坏旧配置）。</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum AutoBattleMode
    {
        /// <summary>一键战斗（默认）：进战信号 → 中键锁定 + 长按左键普攻 + 识别 0 / Shift 提示按键。</summary>
        OneKey,

        /// <summary>排轴战斗：按技能轴逐拍释放（后续开发，当前界面不可选、服务不执行）。</summary>
        Rotation
    }
}