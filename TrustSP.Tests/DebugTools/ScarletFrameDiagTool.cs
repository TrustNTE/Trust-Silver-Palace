using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;
using TrustSP.Infrastructure.ScarletGambit;
using TrustSP.Models.ScarletGambit;

namespace TrustSP.Tests.DebugTools
{
    /// <summary>
    /// 红藤秘弈手牌帧离线诊断：打印布局判定、逐槽点数/花色前三候选，便于实机截图调模板与 ROI。
    /// 用法：dotnet run --project TrustSP.Tests -- --scarlet-frame &lt;截图路径&gt; [张数]
    /// </summary>
    public static class ScarletFrameDiagTool
    {
        private sealed class EmptyGateway : IScarletScreenGateway
        {
            public Task<Mat?> CaptureAsync(CancellationToken ct = default) => Task.FromResult<Mat?>(null);
            public Task<bool> ClickLogicalAsync(int logicalX, int logicalY, CancellationToken ct = default)
                => Task.FromResult(false);
        }

        private static string ResolveTemplateDir()
        {
            string bin = Path.Combine(AppContext.BaseDirectory, "Assets", "ScarletGambit", "ScarletGambit");
            if (Directory.Exists(bin)) return bin;
            string repo = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
                "..", "..", "..", "..", "Assets", "ScarletGambit", "ScarletGambit"));
            if (Directory.Exists(repo)) return repo;
            throw new DirectoryNotFoundException($"找不到红藤模板目录：{bin}");
        }

        public static int Run(string[] args)
        {
            if (args.Length < 2)
            {
                Console.WriteLine("用法：--scarlet-frame <截图路径> [手牌张数]");
                return 1;
            }

            string path = args.Length >= 8 && string.Equals(args[1], "locate", StringComparison.OrdinalIgnoreCase)
                ? args[2] : args[1];
            using var frame = Cv2.ImRead(path, ImreadModes.Unchanged);
            if (frame.Empty())
            {
                Console.WriteLine($"截图读取失败：{path}");
                return 2;
            }

            int requestedCount = args.Length >= 3 && int.TryParse(args[2], out int n) ? n : 0;
            var bank = new ScarletGambitTemplateBank(ResolveTemplateDir());

            // 模板定位模式：--scarlet-frame locate <截图> <模板名> <x1> <y1> <x2> <y2>
            if (args.Length >= 8 && string.Equals(args[1], "locate", StringComparison.OrdinalIgnoreCase))
            {
                int x1 = int.Parse(args[4]), y1 = int.Parse(args[5]), x2 = int.Parse(args[6]), y2 = int.Parse(args[7]);
                double score = bank.MatchInRoi(frame, args[3], new ScarletRoi(x1, y1, x2, y2), out var center);
                Console.WriteLine($"{args[3]} score={score:0.000} center=({center.X:0.0},{center.Y:0.0})");
                return 0;
            }
            var recognizer = new ScarletHandCardRecognizer(new EmptyGateway(), bank);
            var snapshot = recognizer.RecognizeHand(frame);

            Console.WriteLine($"frame={frame.Width}x{frame.Height} handConf={snapshot.HandConfidence:0.000} minCard={snapshot.MinCardConfidence:0.000}");
            Console.WriteLine(snapshot.RawText);

            int slotCount = requestedCount > 0 ? requestedCount : Math.Clamp(snapshot.Cards.Count, 8, 13);
            var (pointRois, suitRois) = ScarletGambitLayout.GetHandSlotRois(slotCount);
            string[] rankTemplates =
            {
                "two_Small", "three_Small", "four_Small", "five_Small", "six_Small", "seven_Small",
                "eight_Small", "nine_Small", "Ten_Small", "Jack_Small", "Queen_Small", "King_Small", "Ace_Small",
            };
            string[] suitTemplates =
            {
                "Feather_Small", "Feather_Small_1", "Feather_Big", "Feather_Big_1",
                "Moon_Small", "Moon_Small_1", "Moon_Big", "Moon_Big_1",
                "Snowflake_Small", "Snowflake_Small_1", "Snowflake_Big", "Snowflake_Big_1",
                "Rose_Small", "Rose_Small_1", "Rose_Big", "Rose_Big_1",
            };

            Console.WriteLine($"--- {slotCount} 槽逐位候选（前 3）---");
            for (int i = 0; i < slotCount; i++)
            {
                var ranks = rankTemplates
                    .Select(t => (Name: t, Score: bank.MatchInRoi(frame, t, pointRois[i], out _)))
                    .OrderByDescending(x => x.Score).Take(3).ToList();
                var suits = suitTemplates
                    .Where(t => bank.HasTemplate(t))
                    .Select(t => (Name: t, Score: bank.MatchInRoi(frame, t, suitRois[i], out _)))
                    .OrderByDescending(x => x.Score).Take(3).ToList();
                Console.WriteLine(
                    $"H{i + 1} rank=[{string.Join(", ", ranks.Select(x => $"{x.Name}:{x.Score:0.000}"))}] " +
                    $"suit=[{string.Join(", ", suits.Select(x => $"{x.Name}:{x.Score:0.000}"))}]");
            }

            return 0;
        }
    }
}