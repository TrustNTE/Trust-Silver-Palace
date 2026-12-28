using System;
using System.Text;
using OpenCvSharp;
using TrustSP.Tests.Core;
using TrustSP.Tests.DebugTools;
using TrustSP.Tests.Tools.ActivityProgress;
using TrustSP.Tests.Tools.QEnergy;
using TrustSP.Tests.Tools.HuanHe;
using TrustSP.Tests.Tools.InputTest;

namespace TrustSP.Tests
{
    public class ProgramTest
    {
        // ═══════════ 工具注册表：新增工具 = 在这里加一行 ═══════════
        private static readonly IDebugToolTest[] Tools =
        {
            new QEnergyToolTest(),              // Q 能量检测
            new ActivityToolTest(),             // 活跃度进度条检测
            new ActivityClaimClickerTest(),     // 活跃度执行情况
            new HuanHeToolTest(),               // 环合数值采集
            new RawInputClickTest(),            // WM_INPUT(Raw Input) 注入点击实验
            // new XxxTool(),                  // ← 以后新工具在这里加一行
        };

        [STAThread]
        public static void Main(string[] args)
        {
            // 强制控制台使用 UTF-8 编码，解决 Emoji 和状态字符乱码
            Console.OutputEncoding = Encoding.UTF8;

            // 独立校验白银之城协议栈：抓包 dump → 解密 → 业务分发 → DPS 汇总（不依赖游戏进程/网卡）
            if (args.Length > 0 && string.Equals(args[0], "--silver-replay", StringComparison.OrdinalIgnoreCase))
            {
                Environment.ExitCode = TrustSP.Tests.DebugTools.SilverReplayTool.Run(args);
                return;
            }

            // 离线回放回归：dotnet run --project TrustSP.Tests -- --replay [pcap目录]
            // 不依赖截图无人机/游戏，逐包喂解码器跑四断言 + 两用例。
            if (args.Length > 0 && string.Equals(args[0], "--replay", StringComparison.OrdinalIgnoreCase))
            {
                var dir = args.Length > 1 ? args[1] : null;
                new TrustSP.Tests.Position.PcapReplayTool(dir).Run(Console.WriteLine);
                return;
            }

            // 红藤秘弈手牌帧离线诊断：dotnet run --project TrustSP.Tests -- --scarlet-frame <截图路径> [张数]
            if (args.Length > 0 && string.Equals(args[0], "--scarlet-frame", StringComparison.OrdinalIgnoreCase))
            {
                Environment.ExitCode = ScarletFrameDiagTool.Run(args);
                return;
            }

            // 咖啡工坊单帧识别日志（离线）：--coffee-frame <截图路径>
            if (args.Length > 0 && string.Equals(args[0], "--coffee-frame", StringComparison.OrdinalIgnoreCase))
            {
                Environment.ExitCode = CoffeeFrameDiagTool.Run(args);
                return;
            }

            // 咖啡工坊控火/打发颜色判据日志（离线）：--coffee-gauge <截图路径>
            if (args.Length > 0 && string.Equals(args[0], "--coffee-gauge", StringComparison.OrdinalIgnoreCase))
            {
                Environment.ExitCode = CoffeeGaugeDiagTool.Run(args);
                return;
            }

            // 官方 512 原图烘焙/比例拟合（离线）：--coffee-bake fit|bake ...
            if (args.Length > 0 && string.Equals(args[0], "--coffee-bake", StringComparison.OrdinalIgnoreCase))
            {
                Environment.ExitCode = CoffeeBakeTool.Run(args);
                return;
            }

            Console.WriteLine("========================================");
            Console.WriteLine("  TrustSP 调试工具集");
            Console.WriteLine("========================================");
            for (int i = 0; i < Tools.Length; i++)
                Console.WriteLine($"  [{i + 1}] {Tools[i].Name,-16} {Tools[i].Description}");
            Console.WriteLine("  [0] 退出");
            Console.WriteLine("========================================");
            Console.Write("请输入编号: ");

            string? input = Console.ReadLine();
            if (string.IsNullOrWhiteSpace(input) || input == "0") return;
            if (!int.TryParse(input, out int idx) || idx < 1 || idx > Tools.Length)
            {
                Console.WriteLine("无效编号。");
                return;
            }

            // 统一启动截图无人机，传给工具
            using var drone = new TestCaptureDrone();
            if (!drone.BindAndStart(50))
            {
                Console.WriteLine("❌ 启动失败，请确保白银之城游戏已运行。");
                return;
            }

            try
            {
                Tools[idx - 1].Run(drone);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"\n工具执行异常: {ex.Message}");
            }
            finally
            {
                Cv2.DestroyAllWindows();
            }
        }
    }
}
