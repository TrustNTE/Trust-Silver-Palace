using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;
using TrustSP.Infrastructure.ScarletGambit;
using TrustSP.Models.ScarletGambit;
using TrustSP.Services.Activities.ScarletGambit;
using Xunit;

namespace TrustSP.Tests
{
    /// <summary>
    /// 红藤秘弈 M4 实机基础设施测试：模板图集加载、OCR 文本→Buff 映射、手牌/出牌区模板识别、
    /// 桌边服务 4 格 OCR + 第 4 格兜底 + 购买前后核验。
    /// </summary>
    public class ScarletGambitRealInfraTests
    {
        private static string ResolveAssetsDir(string sub)
        {
            string bin = Path.Combine(AppContext.BaseDirectory, "Assets", "ScarletGambit", sub);
            if (Directory.Exists(bin)) return bin;

            string repo = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
                "..", "..", "..", "..", "Assets", "ScarletGambit", sub));
            if (Directory.Exists(repo)) return repo;

            throw new DirectoryNotFoundException($"找不到红藤秘弈资源目录：{bin}");
        }

        private static string ResolveTemplateDir() => ResolveAssetsDir("ScarletGambit");
        private static string ResolveBuffCatalogPath() => Path.Combine(ResolveAssetsDir("Config"), "TableSideServiceBuffs.json");

        private static void PasteTemplate(Mat grayFrame, ScarletGambitTemplateBank bank, string templateName, ScarletRoi roi)
        {
            Assert.True(bank.TryGetTemplate(templateName, out var tpl), $"缺少模板 {templateName}");
            Rect rect = roi.ToRect(grayFrame.Size(), ScarletGambitLayout.ReferenceWidth, ScarletGambitLayout.ReferenceHeight);
            int x = rect.X + Math.Max(0, (rect.Width - tpl.Width) / 2);
            int y = rect.Y + Math.Max(0, (rect.Height - tpl.Height) / 2);
            using var dst = new Mat(grayFrame, new Rect(x, y, tpl.Width, tpl.Height));
            if (tpl.Mask != null) tpl.Gray.CopyTo(dst, tpl.Mask);
            else tpl.Gray.CopyTo(dst);
        }

        private sealed class FakeOcrReader : IScarletOcrReader
        {
            private readonly Func<Mat, (string Text, double Confidence)> _handler;
            public int Calls { get; private set; }
            public List<(int Width, int Height)> CropSizes { get; } = new();

            public FakeOcrReader(Func<Mat, (string Text, double Confidence)> handler) => _handler = handler;

            public Task<ScarletOcrResult> RecognizeAsync(Mat croppedImage, CancellationToken ct = default)
            {
                Calls++;
                CropSizes.Add((croppedImage.Width, croppedImage.Height));
                var (text, confidence) = _handler(croppedImage);
                return Task.FromResult(new ScarletOcrResult { Text = text, Confidence = confidence });
            }
        }

        private sealed class QueueScreenGateway : IScarletScreenGateway
        {
            private readonly Queue<Mat> _frames;
            public List<(int X, int Y)> Clicks { get; } = new();

            public QueueScreenGateway(IEnumerable<Mat> frames) => _frames = new Queue<Mat>(frames);

            public Task<Mat?> CaptureAsync(CancellationToken ct = default)
            {
                if (_frames.Count == 0) return Task.FromResult<Mat?>(null);
                return Task.FromResult<Mat?>(_frames.Dequeue());
            }

            public Task<bool> ClickLogicalAsync(int logicalX, int logicalY, CancellationToken ct = default)
            {
                Clicks.Add((logicalX, logicalY));
                return Task.FromResult(true);
            }
        }

        [Fact]
        public void TemplateBank_LoadsAtlasAndButtons()
        {
            var bank = new ScarletGambitTemplateBank(ResolveTemplateDir());

            Assert.True(bank.HasTemplate("TableSideServic"));
            Assert.True(bank.HasTemplate("two_Small"));
            Assert.True(bank.HasTemplate("Ace_Small"));
            Assert.True(bank.HasTemplate("two_Big"));
            Assert.True(bank.HasTemplate("Ace_Big"));
            Assert.True(bank.HasTemplate("Feather_Small"));
            Assert.True(bank.HasTemplate("Feather_Small_1"));
            Assert.True(bank.HasTemplate("Moon_Big_1"));
            Assert.True(bank.HasTemplate("Snowflake_Small"));
            Assert.True(bank.HasTemplate("Rose_Big_1"));
            Assert.True(bank.HasTemplate(ScarletGambitLayout.ButtonContinue));
            Assert.True(bank.HasTemplate(ScarletGambitLayout.ButtonPlayCard));
            Assert.True(bank.HasTemplate(ScarletGambitLayout.ButtonDiscardCard));
            Assert.True(bank.HasTemplate(ScarletGambitLayout.ButtonPurchase));
            Assert.True(bank.HasTemplate(ScarletGambitLayout.ButtonNextRound));
            Assert.True(bank.HasTemplate(ScarletGambitLayout.ButtonChange));
            Assert.Empty(bank.MissingButtons);
        }

        [Fact]
        public void BuffCatalog_MapsRealOcrTexts_AndKnownAlias()
        {
            var catalog = ScarletBuffCatalog.LoadFromFile(ResolveBuffCatalogPath());

            Assert.True(catalog.TryMatch("镜中之冠", out var crown, out _));
            Assert.Equal(ScarletBuffCategory.Joker, crown!.Category);
            Assert.Equal(7, crown.Id);

            Assert.True(catalog.TryMatch("镭射", out var radiate, out _));
            Assert.Equal("辐射", radiate!.Name);
            Assert.Equal(15, radiate.Id);

            Assert.True(catalog.TryMatch("双料拉格", out var lager, out _));
            Assert.Equal(ScarletBuffCategory.Planet, lager!.Category);
            Assert.Equal(7, lager.Id);

            Assert.True(catalog.TryMatch("威慑", out var deter, out _));
            Assert.Equal(ScarletBuffCategory.Tarot, deter!.Category);
            Assert.Equal(13, deter.Id);

            Assert.True(catalog.TryMatch("溢流", out var overflow, out _));
            Assert.Equal(ScarletBuffCategory.Tarot, overflow!.Category);
            Assert.Equal(4, overflow.Id);

            Assert.False(catalog.TryMatch("根本不存在的道具", out _, out _));
        }

        [Fact]
        public void HandRecognizer_RecognizesSyntheticHand_AndPlayedCards()
        {
            var bank = new ScarletGambitTemplateBank(ResolveTemplateDir());
            var handRanks = new[] { "Ace_Small", "Ten_Small", "King_Small", "Queen_Small", "Jack_Small", "nine_Small", "two_Small", "three_Small" };
            var handNumbers = new[] { 1, 10, 13, 12, 11, 9, 2, 3 };
            var handSuits = new[] { "Moon_Small", "Rose_Small", "Snowflake_Small", "Feather_Small", "Moon_Small_1", "Rose_Small_1", "Snowflake_Small_1", "Feather_Small_1" };
            var handSuitEnums = new[]
            {
                CardSuit.Spades, CardSuit.Hearts, CardSuit.Diamonds, CardSuit.Clubs,
                CardSuit.Spades, CardSuit.Hearts, CardSuit.Diamonds, CardSuit.Clubs,
            };

            using var handFrame = new Mat(ScarletGambitLayout.ReferenceHeight, ScarletGambitLayout.ReferenceWidth,
                MatType.CV_8UC1, new Scalar(225));
            for (int i = 0; i < 8; i++)
            {
                PasteTemplate(handFrame, bank, handRanks[i], ScarletGambitLayout.HandPointRois[i]);
                PasteTemplate(handFrame, bank, handSuits[i], ScarletGambitLayout.HandSuitRois[i]);
            }

            var gateway = new QueueScreenGateway(new[] { handFrame });
            var recognizer = new ScarletHandCardRecognizer(gateway, bank);
            var snapshot = recognizer.RecognizeHand(handFrame);

            Assert.Equal(8, snapshot.Cards.Count);
            for (int i = 0; i < 8; i++)
            {
                Assert.Equal($"H{i + 1}", snapshot.Cards[i].CardId);
                Assert.Equal(handNumbers[i], snapshot.Cards[i].Number);
                Assert.Equal(handSuitEnums[i], snapshot.Cards[i].Suit);
                Assert.True(snapshot.Cards[i].Confidence >= 0.6,
                    $"槽位 {i + 1} 置信度 {snapshot.Cards[i].Confidence:0.00} 过低：{snapshot.Cards[i].RawText}");
            }
            Assert.True(snapshot.HandConfidence >= 0.6);

            // 出牌区 Big 模板同样验证
            using var playedFrame = new Mat(ScarletGambitLayout.ReferenceHeight, ScarletGambitLayout.ReferenceWidth,
                MatType.CV_8UC1, new Scalar(225));
            PasteTemplate(playedFrame, bank, "Ace_Big", ScarletGambitLayout.PlayedPointRois[0]);
            PasteTemplate(playedFrame, bank, "Rose_Big", ScarletGambitLayout.PlayedSuitRois[0]);
            PasteTemplate(playedFrame, bank, "Ten_Big", ScarletGambitLayout.PlayedPointRois[1]);
            PasteTemplate(playedFrame, bank, "Moon_Big_1", ScarletGambitLayout.PlayedSuitRois[1]);

            var played = recognizer.RecognizePlayed(playedFrame);
            Assert.Equal(2, played.Cards.Count);
            Assert.Equal((1, CardSuit.Hearts), (played.Cards[0].Number, played.Cards[0].Suit));
            Assert.Equal((10, CardSuit.Spades), (played.Cards[1].Number, played.Cards[1].Suit));

            var expected = new[]
            {
                new ScarletCard { Id = "a", Number = 1, Suit = CardSuit.Hearts },
                new ScarletCard { Id = "b", Number = 10, Suit = CardSuit.Spades },
            };
            Assert.True(ScarletHandCardRecognizer.VerifyPlayedMatches(expected, played.Cards, out string error), error);
        }

        [Fact]
        public void HandRecognizer_RecognizesSyntheticNineCardHand()
        {
            var bank = new ScarletGambitTemplateBank(ResolveTemplateDir());
            var ranks = new[]
            {
                "Ace_Small", "Queen_Small", "Jack_Small", "nine_Small", "eight_Small",
                "seven_Small", "five_Small", "three_Small", "two_Small",
            };
            var numbers = new[] { 1, 12, 11, 9, 8, 7, 5, 3, 2 };
            var suits = new[]
            {
                "Snowflake_Big", "Feather_Small", "Snowflake_Big", "Snowflake_Big", "Feather_Small",
                "Snowflake_Big", "Snowflake_Big_1", "Feather_Small", "Feather_Small_1",
            };
            var suitEnums = new[]
            {
                CardSuit.Diamonds, CardSuit.Clubs, CardSuit.Diamonds, CardSuit.Diamonds, CardSuit.Clubs,
                CardSuit.Diamonds, CardSuit.Diamonds, CardSuit.Clubs, CardSuit.Clubs,
            };

            using var handFrame = new Mat(ScarletGambitLayout.ReferenceHeight, ScarletGambitLayout.ReferenceWidth,
                MatType.CV_8UC1, new Scalar(225));
            for (int i = 0; i < 9; i++)
            {
                PasteTemplate(handFrame, bank, ranks[i], ScarletGambitLayout.HandPointRois9[i]);
                PasteTemplate(handFrame, bank, suits[i], ScarletGambitLayout.HandSuitRois9[i]);
            }

            var gateway = new QueueScreenGateway(Array.Empty<Mat>());
            var recognizer = new ScarletHandCardRecognizer(gateway, bank);
            var snapshot = recognizer.RecognizeHand(handFrame);

            Assert.Equal(9, snapshot.Cards.Count);
            for (int i = 0; i < 9; i++)
            {
                Assert.Equal(numbers[i], snapshot.Cards[i].Number);
                Assert.Equal(suitEnums[i], snapshot.Cards[i].Suit);
                Assert.True(snapshot.Cards[i].Confidence >= 0.6,
                    $"9 张槽位 {i + 1} 置信度 {snapshot.Cards[i].Confidence:0.00} 过低：{snapshot.Cards[i].RawText}");
            }
        }

        [Fact]
        public async Task TableSideService_DetectsShop_ReadsOcrWithFallback_MapsAndPlans()
        {
            var bank = new ScarletGambitTemplateBank(ResolveTemplateDir());
            var catalog = ScarletBuffCatalog.LoadFromFile(ResolveBuffCatalogPath());

            using var frame = new Mat(ScarletGambitLayout.ReferenceHeight, ScarletGambitLayout.ReferenceWidth,
                MatType.CV_8UC1, new Scalar(225));
            PasteTemplate(frame, bank, ScarletGambitLayout.TemplateTableSideService,
                ScarletGambitLayout.TableSideServiceDetectRoi);

            // 依据各 OCR ROI 的裁剪宽高精确区分，避免顺序耦合。
            static (string Text, double Confidence) ResolveByCrop(Mat crop)
            {
                if (crop.Width == 198 && crop.Height == 40) return ("镜中之冠", 0.96); // 第 1 格名称
                if (crop.Width == 205 && crop.Height == 45) return ("镭射", 0.94);    // 第 2 格名称
                if (crop.Width == 201 && crop.Height == 42) return ("双料拉格", 0.93); // 第 3 格名称
                if (crop.Width == 208 && crop.Height == 38) return ("", 0.0);          // 第 4 格主区域无文字
                if (crop.Width == 55 && crop.Height == 32) return ("溢流", 0.90);       // 第 4 格兜底窄区域
                if (crop.Width == 73 && crop.Height == 49) return ("8 购买", 0.92);    // 第 1 格购买按钮
                if (crop.Width == 81 && crop.Height == 49) return ("7 购买", 0.91);    // 第 2 格购买按钮
                if (crop.Width == 73 && crop.Height == 54) return ("3 购买", 0.93);    // 第 3 格购买按钮
                if (crop.Width == 95 && crop.Height == 51) return ("3 购买", 0.90);    // 第 4 格购买按钮
                return ("", 0.0);
            }

            // 根据裁剪宽度返回对应 OCR 文本：第 4 格主区域为空、窄区域返回“溢流”。
            var ocr = new FakeOcrReader(ResolveByCrop);

            var gateway = new QueueScreenGateway(Array.Empty<Mat>());
            var service = new ScarletTableSideService(gateway, ocr, bank, catalog,
                new TableSideServiceOptions { AutoPurchase = false });

            var recognition = await service.TryRecognizeAsync(frame);
            Assert.True(recognition.IsOpen);
            Assert.Equal(4, recognition.Offers.Count);
            Assert.Equal("镜中之冠", recognition.Offers[0].OcrText);
            Assert.Equal("辐射", recognition.Offers[1].Buff?.Name);
            Assert.Equal("双料拉格", recognition.Offers[2].OcrText);
            Assert.Equal("溢流", recognition.Offers[3].OcrText);
            Assert.Equal(ScarletGambitLayout.TableSideOffer4FallbackOcrRoi, recognition.Offers[3].OcrRoiUsed);
            Assert.Equal(8, recognition.Offers[0].Price);
            Assert.Equal(7, recognition.Offers[1].EffectivePrice);
            Assert.Equal(9, ocr.Calls); // 4 格名称 + 第 4 格兜底 + 4 格购买按钮价格

            var context = new TableSidePurchaseContext
            {
                Funds = 30,
                FreeInformantSlots = 1,
                FreeSealSlots = 0,
                RoundNumber = 9,
                RoundTotal = 24,
            };
            var plan = service.BuildPurchasePlan(recognition, context);
            Assert.DoesNotContain(plan, o => o.Buff!.Category == ScarletBuffCategory.Tarot);
            Assert.Equal(ScarletBuffCategory.Joker, plan[0].Buff!.Category);
            Assert.Contains(plan, o => o.Buff!.Name == "双料拉格");
        }

        [Fact]
        public async Task TableSideService_Purchase_VerifiesButtonDisappears_AndStopsWhenStillPresent()
        {
            var bank = new ScarletGambitTemplateBank(ResolveTemplateDir());
            var catalog = ScarletBuffCatalog.LoadFromFile(ResolveBuffCatalogPath());
            var offerBuff = catalog.Entries.First(e => e.Name == "公信之冠");
            var purchaseRoi = ScarletGambitLayout.TableSidePurchaseRois[1];
            var recognition = new TableSideRecognitionResult
            {
                IsOpen = true,
                Offers = new[]
                {
                    new TableSideOffer
                    {
                        Index = 1,
                        OcrText = "公信之冠",
                        Buff = offerBuff,
                        MatchScore = 1,
                        PurchaseRoi = purchaseRoi,
                    },
                },
            };

            Mat MakeFrame(bool withButton)
            {
                var m = new Mat(ScarletGambitLayout.ReferenceHeight, ScarletGambitLayout.ReferenceWidth,
                    MatType.CV_8UC1, new Scalar(225));
                PasteTemplate(m, bank, ScarletGambitLayout.TemplateTableSideService,
                    ScarletGambitLayout.TableSideServiceDetectRoi);
                if (withButton)
                    PasteTemplate(m, bank, ScarletGambitLayout.ButtonPurchase, purchaseRoi);
                return m;
            }

            // 情形 1：点击后购买按钮消失 → 购买成功并扣款
            var okGateway = new QueueScreenGateway(new[] { MakeFrame(true), MakeFrame(false) });
            var service = new ScarletTableSideService(okGateway, new FakeOcrReader(_ => ("", 0)), bank, catalog,
                new TableSideServiceOptions { AfterBuyVerifyDelayMs = 0, ClickIntervalMs = 0 });
            var context = new TableSidePurchaseContext
            {
                Funds = 10, FreeInformantSlots = 3, FreeSealSlots = 2, RoundNumber = 9, RoundTotal = 24,
            };
            var okResult = await service.PurchaseAsync(recognition, context);

            Assert.Single(okResult.Attempts);
            Assert.True(okResult.Attempts[0].Purchased);
            Assert.Equal(10 - offerBuff.Buy, context.Funds);
            Assert.Single(okGateway.Clicks);

            // 情形 2：点击后按钮仍在 → 不补点，停止并标记不确定
            var stuckGateway = new QueueScreenGateway(new[] { MakeFrame(true), MakeFrame(true) });
            var service2 = new ScarletTableSideService(stuckGateway, new FakeOcrReader(_ => ("", 0)), bank, catalog,
                new TableSideServiceOptions { AfterBuyVerifyDelayMs = 0, ClickIntervalMs = 0 });
            var context2 = new TableSidePurchaseContext
            {
                Funds = 10, FreeInformantSlots = 3, FreeSealSlots = 2, RoundNumber = 9, RoundTotal = 24,
            };
            var stuckResult = await service2.PurchaseAsync(recognition, context2);

            Assert.Single(stuckResult.Attempts);
            Assert.False(stuckResult.Attempts[0].Purchased);
            Assert.True(stuckResult.StoppedOnUncertainty);
            Assert.Single(stuckGateway.Clicks); // 只点了一次，不补点
            Assert.Equal(10, context2.Funds);
        }

        [Fact]
        public void LayoutAndTemplateBank_FindsContinueAndPlayButtons()
        {
            var bank = new ScarletGambitTemplateBank(ResolveTemplateDir());
            using var frame = new Mat(ScarletGambitLayout.ReferenceHeight, ScarletGambitLayout.ReferenceWidth,
                MatType.CV_8UC1, new Scalar(225));
            PasteTemplate(frame, bank, ScarletGambitLayout.ButtonContinue, ScarletGambitLayout.ContinueButtonRoi);
            PasteTemplate(frame, bank, ScarletGambitLayout.ButtonPlayCard, ScarletGambitLayout.PlayButtonRoi);

            Assert.True(bank.TryMatch(frame, ScarletGambitLayout.ButtonContinue, ScarletGambitLayout.ContinueButtonRoi,
                ScarletGambitLayout.DefaultTemplateThreshold, out var continuePoint, out double continueScore));
            Assert.True(continueScore >= ScarletGambitLayout.DefaultTemplateThreshold);
            Assert.InRange(continuePoint.X, ScarletGambitLayout.ContinueButtonRoi.X1, ScarletGambitLayout.ContinueButtonRoi.X2);
            Assert.InRange(continuePoint.Y, ScarletGambitLayout.ContinueButtonRoi.Y1, ScarletGambitLayout.ContinueButtonRoi.Y2);

            Assert.True(bank.TryMatch(frame, ScarletGambitLayout.ButtonPlayCard, ScarletGambitLayout.PlayButtonRoi,
                ScarletGambitLayout.DefaultTemplateThreshold, out _, out double playScore));
            Assert.True(playScore >= ScarletGambitLayout.DefaultTemplateThreshold);
        }

        [Fact]
        public void TableSideService_PurchasePriority_EarlyOnlyExcellentAndLateFollowsOrder()
        {
            var bank = new ScarletGambitTemplateBank(ResolveTemplateDir());
            var catalog = ScarletBuffCatalog.LoadFromFile(ResolveBuffCatalogPath());
            var service = new ScarletTableSideService(new QueueScreenGateway(Array.Empty<Mat>()),
                new FakeOcrReader(_ => ("", 0)), bank, catalog,
                new TableSideServiceOptions { AutoPurchase = false });

            TableSideOffer Offer(string name, int index)
            {
                var buff = catalog.Entries.First(e => e.Name == name);
                return new TableSideOffer { Index = index, OcrText = name, Buff = buff, MatchScore = 1 };
            }

            var earlyRecognition = new TableSideRecognitionResult
            {
                IsOpen = true,
                Offers = new[]
                {
                    Offer("镜中之冠", 0), Offer("公信之冠", 1), Offer("赋权", 2), Offer("双料拉格", 3),
                },
            };
            var earlyContext = new TableSidePurchaseContext
            {
                Funds = 15, FreeInformantSlots = 5, FreeSealSlots = 2, RoundNumber = 3, RoundTotal = 24,
            };
            var earlyPlan = service.BuildPurchasePlan(earlyRecognition, earlyContext);
            Assert.Single(earlyPlan);
            Assert.Equal("公信之冠", earlyPlan[0].Buff!.Name);

            // 前期即使有钱也不买名单外的普通知情者。
            var weakOnly = new TableSideRecognitionResult { IsOpen = true, Offers = new[] { Offer("镜中之冠", 0) } };
            var weakContext = new TableSidePurchaseContext
            {
                Funds = 30, FreeInformantSlots = 5, FreeSealSlots = 2, RoundNumber = 4, RoundTotal = 24,
            };
            Assert.Empty(service.BuildPurchasePlan(weakOnly, weakContext));

            var lateRecognition = new TableSideRecognitionResult
            {
                IsOpen = true,
                Offers = new[]
                {
                    Offer("奇数至上", 0), Offer("同谋", 1), Offer("亲与爱", 2),
                },
            };
            var lateContext = new TableSidePurchaseContext
            {
                Funds = 40, FreeInformantSlots = 5, FreeSealSlots = 2, RoundNumber = 10, RoundTotal = 24,
            };
            var latePlan = service.BuildPurchasePlan(lateRecognition, lateContext);
            Assert.Equal(2, latePlan.Count);
            Assert.Equal("亲与爱", latePlan[0].Buff!.Name);
            Assert.Equal("奇数至上", latePlan[1].Buff!.Name);

            // 中后期扣款后不足 LateReserveGold 时不买。
            var tightContext = new TableSidePurchaseContext
            {
                Funds = 8, FreeInformantSlots = 5, FreeSealSlots = 2, RoundNumber = 10, RoundTotal = 24,
            };
            Assert.Empty(service.BuildPurchasePlan(new TableSideRecognitionResult
            {
                IsOpen = true, Offers = new[] { Offer("公信之冠", 0) },
            }, tightContext));
        }

        [Fact]
        public async Task TableSideContextReader_ParsesGoldAndPrice()
        {
            // 金币 ROI 已收窄为纯数字区域 48×48（旧 ROI 会把左侧卡牌图标读成“自o”）。
            var ocr = new FakeOcrReader(crop =>
                crop.Width == 48 && crop.Height == 48 ? ("17", 0.95) : ("", 0.0));
            var reader = new ScarletTableSideContextReader(ocr);
            using var frame = new Mat(ScarletGambitLayout.ReferenceHeight, ScarletGambitLayout.ReferenceWidth,
                MatType.CV_8UC1, new Scalar(225));

            var context = await reader.ReadAsync(frame);
            Assert.Equal(17, context.Funds);

            Assert.Equal(7, ScarletTableSideService.ParsePrice("7 购买"));
            Assert.Equal(13, ScarletTableSideService.ParsePrice("| 13 | 购买"));
            Assert.Null(ScarletTableSideService.ParsePrice("购买"));
            Assert.Null(ScarletTableSideService.ParsePrice(""));
        }
    }
}