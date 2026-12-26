using TrustSP.Helpers;
using TrustSP.Models;
using TrustSP.Models.AutoBattle;
using TrustSP.Services.AutoBattle;
using Xunit;

namespace TrustSP.Tests.AutoBattle
{
    /// <summary>自动战斗：提示去重闸门 / 默认配置 / 按键日志名。</summary>
    public class AutoBattlePromptGateTests
    {
        [Fact]
        public void Should_Not_Fire_When_Prompt_Not_Matched()
        {
            var gate = new AutoBattlePromptGate();
            Assert.False(gate.ShouldFire("btu_Resolve", matched: false, nowMs: 1000));
        }

        [Fact]
        public void Should_Fire_Only_Once_While_Prompt_Stays_Visible()
        {
            var gate = new AutoBattlePromptGate();
            Assert.True(gate.ShouldFire("btu_Resolve", true, 1000));
            Assert.False(gate.ShouldFire("btu_Resolve", true, 1050));
            Assert.False(gate.ShouldFire("btu_Resolve", true, 1100));
            // 连续命中时 LastSeen 会被刷新：直至 1100 仍在画面上
            Assert.False(gate.ShouldFire("btu_Resolve", true, 1300));
        }

        [Fact]
        public void Should_Refire_After_Prompt_Gone_Longer_Than_RearmMs()
        {
            var gate = new AutoBattlePromptGate();
            Assert.True(gate.ShouldFire("btu_Shift", true, 1000));
            // 消失 200ms（<=300）后重现：不重按
            Assert.False(gate.ShouldFire("btu_Shift", true, 1200));
            Assert.False(gate.ShouldFire("btu_Shift", true, 1400));
            // 距最后一次看到超过 300ms：重按
            Assert.True(gate.ShouldFire("btu_Shift", true, 1701));
        }

        [Fact]
        public void Should_Keep_Prompt_States_Independent()
        {
            var gate = new AutoBattlePromptGate();
            Assert.True(gate.ShouldFire("btu_Resolve", true, 1000));
            Assert.True(gate.ShouldFire("btu_Shift", true, 1000));
            Assert.False(gate.ShouldFire("btu_Resolve", true, 1050));
            Assert.False(gate.ShouldFire("btu_Shift", true, 1050));
        }

        [Fact]
        public void Reset_Should_Allow_Immediate_Fire()
        {
            var gate = new AutoBattlePromptGate();
            Assert.True(gate.ShouldFire("btu_Resolve", true, 1000));
            gate.Reset();
            Assert.True(gate.ShouldFire("btu_Resolve", true, 1050));
        }

        [Fact]
        public void Resolve_Prompt_Should_Fire_Once_When_Template_Switches()
        {
            // Image_Resolve 与 btu_Resolve 两张模板共用 ResolvePromptKey：同一化解提示换模板不能重复按右键
            var gate = new AutoBattlePromptGate();
            Assert.True(gate.ShouldFire(AutoBattleVision.ResolvePromptKey, true, 1000));
            Assert.False(gate.ShouldFire(AutoBattleVision.ResolvePromptKey, true, 1050));
            Assert.False(gate.ShouldFire(AutoBattleVision.ResolvePromptKey, true, 1100));
            // 消失 300ms 之后重现 → 才允许重新触发
            Assert.True(gate.ShouldFire(AutoBattleVision.ResolvePromptKey, true, 1450));
        }

        [Fact]
        public void Rearm_Should_Allow_Immediate_Retry_After_Click_Blocked()
        {
            var gate = new AutoBattlePromptGate();
            Assert.True(gate.ShouldFire(AutoBattleVision.ResolvePromptKey, true, 1000));
            gate.Rearm(AutoBattleVision.ResolvePromptKey);   // 右键被安全守卫放弃 → 撤销已触发标记
            Assert.True(gate.ShouldFire(AutoBattleVision.ResolvePromptKey, true, 1050));
            Assert.False(gate.ShouldFire(AutoBattleVision.ResolvePromptKey, true, 1100));
        }

        [Fact]
        public void AppConfig_Default_AutoBattle_Is_OneKey_And_Enabled()
        {
            var config = new AppConfig();
            Assert.True(config.AutoBattleEnabled);
            Assert.Equal(AutoBattleMode.OneKey, config.AutoBattleMode);
        }

        [Fact]
        public void KeyCodeName_Should_Resolve_Prompt_Keys()
        {
            Assert.Equal("0", InputLogTagExtensions.KeyCodeName(KeyCode.D0));
            Assert.Equal("Shift", InputLogTagExtensions.KeyCodeName(KeyCode.Shift));
        }
    }
}