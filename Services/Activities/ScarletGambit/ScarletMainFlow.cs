using System;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;
using TrustSP.Infrastructure.ScarletGambit;
using TrustSP.Models.ScarletGambit;

namespace TrustSP.Services.Activities.ScarletGambit
{
    /// <summary>可选：读取桌边服务余额/剩余槽位，供自动购买前做余额与槽位校验。</summary>
    public interface IScarletTableSideContextReader
    {
        Task<TableSidePurchaseContext> ReadAsync(Mat frame, CancellationToken ct = default);
    }

    public sealed class ScarletMainFlowOptions
    {
        /// <summary>空闲/非牌桌状态轮询间隔（毫秒）。</summary>
        public int PollIntervalMs { get; set; } = 350;

        /// <summary>点击继续后等待界面切换的时间（毫秒）。</summary>
        public int ContinueClickDelayMs { get; set; } = 1200;

        /// <summary>btu_Continue 模板匹配阈值。</summary>
        public double ContinueThreshold { get; set; } = ScarletGambitLayout.DefaultTemplateThreshold;

        /// <summary>牌桌存在性锚点（出牌按钮）阈值。</summary>
        public double TableAnchorThreshold { get; set; } = 0.60;

        /// <summary>桌边服务“下一回合”按钮 ROI（默认 1143,940,1261,993，模板 btu_NextRound）。</summary>
        public ScarletRoi? ShopNextRoundButtonRoi { get; set; } = ScarletGambitLayout.NextRoundButtonRoi;

        /// <summary>btu_NextRound 模板匹配阈值。</summary>
        public double ShopNextRoundThreshold { get; set; } = ScarletGambitLayout.DefaultTemplateThreshold;

        /// <summary>进入牌桌后是否自动使用/出售火漆印章。</summary>
        public bool AutoUseSeals { get; set; } = true;

        /// <summary>“红藤尽头”按钮模板/文字匹配阈值。</summary>
        public double RedVineEndThreshold { get; set; } = ScarletGambitLayout.DefaultTemplateThreshold;
    }

    /// <summary>
    /// 红藤秘弈实机主流程（单独文件）：
    /// 只负责按屏幕状态调用逻辑，不写识别/计分/映射细节：
    ///   1) 每回合结束：在 867,937,975,990 找 btu_Continue 并点击继续；
    ///   2) 检测到桌边服务：调用 ScarletTableSideService 完成 OCR 映射、购买计划与（开启时）购买；
    ///   3) 牌桌阶段：调用 RoundCoordinator 单步完成 识别→策略→执行→对账。
    /// </summary>
    public sealed class ScarletMainFlow
    {
        private readonly IScarletScreenGateway _screen;
        private readonly ScarletGambitTemplateBank _bank;
        private readonly ScarletTableSideService _tableSide;
        private readonly RoundCoordinator _roundCoordinator;
        private readonly IScarletTableSideContextReader? _shopContextReader;
        private readonly IScarletOcrReader? _ocr;
        private readonly ScarletSealAutomationService? _sealAutomation;
        private readonly ScarletTableSideOptimizer? _tableSideOptimizer;
        private readonly ScarletMainFlowOptions _options;

        private bool _shopHandled;
        private bool _inRedVineStage;
        private int _lastKnownRound;
        private int _lastKnownRoundTotal;
        private bool _roundNumberSynced;

        public ScarletMainFlow(
            IScarletScreenGateway screen,
            ScarletGambitTemplateBank bank,
            ScarletTableSideService tableSide,
            RoundCoordinator roundCoordinator,
            ScarletMainFlowOptions? options = null,
            IScarletTableSideContextReader? shopContextReader = null,
            IScarletOcrReader? ocr = null,
            ScarletSealAutomationService? sealAutomation = null,
            ScarletTableSideOptimizer? tableSideOptimizer = null)
        {
            _screen = screen ?? throw new ArgumentNullException(nameof(screen));
            _bank = bank ?? throw new ArgumentNullException(nameof(bank));
            _tableSide = tableSide ?? throw new ArgumentNullException(nameof(tableSide));
            _roundCoordinator = roundCoordinator ?? throw new ArgumentNullException(nameof(roundCoordinator));
            _options = options ?? new ScarletMainFlowOptions();
            _shopContextReader = shopContextReader;
            _ocr = ocr;
            _sealAutomation = sealAutomation;
            _tableSideOptimizer = tableSideOptimizer;
        }

        public ScarletMainFlowOptions Options => _options;

        /// <summary>桌边服务自动购买开关；关闭时只识别商品，不点击购买或出售。</summary>
        public bool AutoPurchaseEnabled
        {
            get => _tableSide.Options.AutoPurchase;
            set => _tableSide.Options.AutoPurchase = value;
        }

        /// <summary>火漆使用开关；同时控制主流程与回合决策中的火漆评估。</summary>
        public bool AutoUseSealsEnabled
        {
            get => _options.AutoUseSeals && _roundCoordinator.Options.AutoUseSeals;
            set
            {
                _options.AutoUseSeals = value;
                _roundCoordinator.Options.AutoUseSeals = value;
            }
        }

        public event Action<string, string>? LogEmitted;
        public event Action<TableSideRecognitionResult>? ShopRecognized;

        public bool TryFindContinue(Mat frame, out ScarletPoint logicalPoint, out double score)
        {
            return _bank.TryMatch(frame, ScarletGambitLayout.ButtonContinue,
                ScarletGambitLayout.ContinueButtonRoi, _options.ContinueThreshold, out logicalPoint, out score);
        }

        public async Task RunAsync(CancellationToken ct)
        {
            Emit("INFO", "红藤秘弈主流程启动");
            Emit("INFO", $"组件：火漆自动={_sealAutomation != null} 桌边出售优化={_tableSideOptimizer != null}");
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using Mat? frame = await _screen.CaptureAsync(ct).ConfigureAwait(false);
                    if (frame == null || frame.Empty())
                    {
                        await Task.Delay(_options.PollIntervalMs, ct).ConfigureAwait(false);
                        continue;
                    }

                    // 1) 回合结束：优先找“点击继续”
                    if (TryFindContinue(frame, out var continuePoint, out double continueScore))
                    {
                        Emit("INFO", $"检测到继续按钮（分数 {continueScore:0.00}），点击 ({continuePoint.X:0},{continuePoint.Y:0})");
                        await _screen.ClickLogicalAsync((int)Math.Round(continuePoint.X),
                            (int)Math.Round(continuePoint.Y), ct).ConfigureAwait(false);
                        await Task.Delay(_options.ContinueClickDelayMs, ct).ConfigureAwait(false);
                        _roundCoordinator.Reset();
                        _shopHandled = false;
                        _roundNumberSynced = false;
                        continue;
                    }

                    // 1.5) 常规 14 回合胜利结算页：点击“红藤尽头”进入额外 10 回合（15~24）
                    if (await TryClickRedVineEndAsync(frame, ct).ConfigureAwait(false))
                    {
                        _roundCoordinator.Reset();
                        _shopHandled = false;
                        _roundNumberSynced = false;
                        _inRedVineStage = true;
                        continue;
                    }

                    // 1.6) 红藤尽头最终胜利页（已进入过 15~24 且无“红藤尽头”按钮）
                    if (await IsFinalVictoryScreenAsync(frame, ct).ConfigureAwait(false))
                    {
                        Emit("INFO", "检测到难度 VIII 最终胜利结算（红藤尽头已结束），全部 24 回合通关，停止自动流程");
                        await _screen.ClickLogicalAsync(700, 980, ct).ConfigureAwait(false);
                        await Task.Delay(1200, ct).ConfigureAwait(false);
                        break;
                    }

                    // 2) 失败/结束结算：先点空白处进入奖励页，再点“重新挑战”开始新一局
                    if (await IsFailureScreenAsync(frame, ct).ConfigureAwait(false))
                    {
                        await HandleFailureScreenAsync(ct).ConfigureAwait(false);
                        continue;
                    }

                    if (await IsTwoButtonRestartScreenAsync(frame, ct).ConfigureAwait(false))
                    {
                        Emit("INFO", $"检测到结算页重新挑战按钮，点击 ({ScarletGambitLayout.FailureRestartTwoButtonClickX},{ScarletGambitLayout.FailureRestartClickY}) 开始新一局");
                        await _screen.ClickLogicalAsync(ScarletGambitLayout.FailureRestartTwoButtonClickX,
                            ScarletGambitLayout.FailureRestartClickY, ct).ConfigureAwait(false);
                        await Task.Delay(1800, ct).ConfigureAwait(false);
                        _roundCoordinator.Reset();
                        _roundCoordinator.ResetRunProgress();
                        _shopHandled = false;
                        _roundNumberSynced = false;
                        _inRedVineStage = false;
                        _lastKnownRound = 0;
                        _lastKnownRoundTotal = 0;
                        continue;
                    }

                    // 2.5) 回合开始横幅：底部“点击空白处继续”，不点掉这条横幅牌桌 HUD 不显示
                    if (await IsRoundStartPromptAsync(frame, ct).ConfigureAwait(false))
                    {
                        Emit("INFO", "检测到回合开始横幅，点击空白处进入牌桌");
                        await _screen.ClickLogicalAsync(ScarletGambitLayout.RoundStartContinueClickX,
                            ScarletGambitLayout.RoundStartContinueClickY, ct).ConfigureAwait(false);
                        await Task.Delay(1000, ct).ConfigureAwait(false);
                        _roundCoordinator.Reset();
                        _shopHandled = false;
                        _roundNumberSynced = false;
                        continue;
                    }

                    // 3) 桌边服务：先模版确认再 OCR 映射/购买
                    if (_tableSide.IsShopOpen(frame, out double shopScore))
                    {
                        if (!_shopHandled)
                        {
                            _shopHandled = true;
                            Emit("INFO", $"检测到桌边服务（分数 {shopScore:0.00}），开始 OCR 与购买决策");
                            await HandleTableSideAsync(frame, ct).ConfigureAwait(false);
                        }

                        await Task.Delay(_options.PollIntervalMs, ct).ConfigureAwait(false);
                        continue;
                    }

                    // 桌边服务离开后视为进入下一回合，清空上一回合账本状态。
                    if (_shopHandled)
                    {
                        _shopHandled = false;
                        _roundCoordinator.Reset();
                    }

                    // 3) 牌桌：只调用 RoundCoordinator 执行单步闭环
                    if (!IsTableVisible(frame))
                    {
                        await Task.Delay(_options.PollIntervalMs, ct).ConfigureAwait(false);
                        continue;
                    }

                    if (!_roundNumberSynced)
                        await TrySyncRoundNumberAsync(frame, ct).ConfigureAwait(false);

                    // 火漆评估已并入 RoundCoordinator 的决策闭环：只有能靠这一手收尾时才用，读不到也不阻塞出牌。
                    var decision = await _roundCoordinator.RunSingleStepAsync(ct).ConfigureAwait(false);
                    if (_roundCoordinator.State == ScarletAutomationState.Faulted)
                    {
                        Emit("ERROR", "当前步骤异常停止（已按总控策略暂停，不再继续点击）");
                        break;
                    }

                    if (decision == null)
                        Emit("DEBUG", "本步未产生出牌决策（可能回合已结束或界面未就绪），继续轮询");
                    await Task.Delay(_options.PollIntervalMs, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    Emit("INFO", "红藤秘弈主流程已停止");
                    throw;
                }
            }
        }

        private async Task<bool> IsFailureScreenAsync(Mat frame, CancellationToken ct)
        {
            if (_ocr == null) return false;
            var ocr = await ReadRoiOcrAsync(frame, ScarletGambitLayout.FailureTitleRoi, ct).ConfigureAwait(false);
            string text = (ocr?.Text ?? string.Empty).Trim();
            return text.Contains("失败", StringComparison.Ordinal) && (ocr?.Confidence ?? 0) >= 0.25;
        }

        private async Task<bool> ContainsRestartButtonAsync(Mat frame, CancellationToken ct)
        {
            return await TryGetRestartClickPointAsync(frame, ct).ConfigureAwait(false) != null;
        }

        private async Task<(int X, int Y)?> TryGetRestartClickPointAsync(Mat frame, CancellationToken ct)
        {
            if (_ocr == null) return null;
            // 先看 2 按钮布局右侧：该位置在 3 按钮布局里是“领取奖励”，不会误判。
            var right = await ReadRoiOcrAsync(frame, ScarletGambitLayout.FailureRestartTwoButtonRoi, ct).ConfigureAwait(false);
            if (IsRestartText(right?.Text))
                return (ScarletGambitLayout.FailureRestartTwoButtonClickX, ScarletGambitLayout.FailureRestartClickY);

            var center = await ReadRoiOcrAsync(frame, ScarletGambitLayout.FailureRestartButtonRoi, ct).ConfigureAwait(false);
            if (IsRestartText(center?.Text))
                return (ScarletGambitLayout.FailureRestartClickX, ScarletGambitLayout.FailureRestartClickY);
            return null;
        }

        private static bool IsRestartText(string? text)
        {
            string value = (text ?? string.Empty).Trim();
            return value.Contains("挑战", StringComparison.Ordinal)
                   || value.Contains("重新", StringComparison.Ordinal)
                   || value.Contains("重试", StringComparison.Ordinal);
        }

        private async Task<bool> IsRoundStartPromptAsync(Mat frame, CancellationToken ct)
        {
            if (_ocr == null) return false;
            var ocr = await ReadRoiOcrAsync(frame, ScarletGambitLayout.RoundStartPromptRoi, ct).ConfigureAwait(false);
            string text = (ocr?.Text ?? string.Empty).Trim();
            return text.Contains("点击空白", StringComparison.Ordinal)
                   || text.Contains("空白处", StringComparison.Ordinal);
        }

        private async Task<bool> IsTwoButtonRestartScreenAsync(Mat frame, CancellationToken ct)
        {
            if (_ocr == null) return false;
            // 只有“退出 / 重新挑战”两个按钮、没有继续/红藤尽头入口时，直接重新挑战。
            var right = await ReadRoiOcrAsync(frame, ScarletGambitLayout.FailureRestartTwoButtonRoi, ct).ConfigureAwait(false);
            return IsRestartText(right?.Text);
        }

        private async Task<ScarletOcrResult?> ReadRoiOcrAsync(Mat frame, ScarletRoi roi, CancellationToken ct)
        {
            if (_ocr == null) return null;
            Rect rect = roi.ToRect(frame.Size(),
                ScarletGambitLayout.ReferenceWidth, ScarletGambitLayout.ReferenceHeight);
            using var crop = new Mat(frame, rect).Clone();
            return await _ocr.RecognizeAsync(crop, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// 牌桌右上角 HUD 的“回合 x/y”只存在于牌桌阶段，商店界面没有该读数。
        /// 每回合首次看到牌桌时缓存一次，供紧接着的桌边服务判断前期/后期购买阶段。
        /// </summary>
        private async Task TrySyncRoundNumberAsync(Mat frame, CancellationToken ct)
        {
            _roundNumberSynced = true;
            if (_ocr == null) return;

            var ocr = await ReadRoiOcrAsync(frame, ScarletGambitLayout.RoundTextRoi, ct).ConfigureAwait(false);
            string text = (ocr?.Text ?? string.Empty).Trim();
            if (TryParseRoundText(text, out int round, out int total))
            {
                bool changed = round != _lastKnownRound || total != _lastKnownRoundTotal;
                _lastKnownRound = round;
                _lastKnownRoundTotal = total;
                if (changed)
                    Emit("INFO", $"牌桌回合读数：{round}/{total}（OCR “{text}”）");
                if (round > 14) _inRedVineStage = true;
            }
            else if (!string.IsNullOrEmpty(text))
            {
                Emit("DEBUG", $"牌桌回合读数未解析：“{text}”，沿用上次 {_lastKnownRound}/{_lastKnownRoundTotal}");
            }
        }

        private static bool TryParseRoundText(string? text, out int round, out int total)
        {
            round = 0;
            total = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;
            string compact = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", string.Empty);
            var match = System.Text.RegularExpressions.Regex.Match(compact, @"(\d{1,2})\s*[/lI|]\s*(\d{1,2})");
            if (!match.Success && compact.Contains("回合", StringComparison.Ordinal))
                match = System.Text.RegularExpressions.Regex.Match(compact, @"回合.{0,2}?(\d{1,2})(\d{2})");
            if (!match.Success) return false;
            if (!int.TryParse(match.Groups[1].Value, out int r)) return false;
            if (!int.TryParse(match.Groups[2].Value, out int t)) return false;
            if (r < 1 || t < r || t > 30) return false;
            round = r;
            total = t;
            return true;
        }

        private async Task HandleFailureScreenAsync(CancellationToken ct)
        {
            Emit("WARN", "检测到竞秘失败结算画面，自动点击空白处并重新挑战");
            for (int attempt = 1; attempt <= 10; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                using Mat? frame = await _screen.CaptureAsync(ct).ConfigureAwait(false);
                if (frame == null || frame.Empty())
                {
                    await Task.Delay(500, ct).ConfigureAwait(false);
                    continue;
                }

                if (!await IsFailureScreenAsync(frame, ct).ConfigureAwait(false))
                {
                    Emit("INFO", "失败结算画面已切换，交给主流程继续");
                    return;
                }

                var restartPoint = await TryGetRestartClickPointAsync(frame, ct).ConfigureAwait(false);
                if (restartPoint.HasValue)
                {
                    Emit("INFO", $"检测到重新挑战按钮，点击 ({restartPoint.Value.X},{restartPoint.Value.Y})");
                    bool restarted = await _screen.ClickLogicalAsync(
                        restartPoint.Value.X, restartPoint.Value.Y, ct).ConfigureAwait(false);
                    if (restarted)
                    {
                        await Task.Delay(2000, ct).ConfigureAwait(false);
                        _roundCoordinator.Reset();
                        _roundCoordinator.ResetRunProgress();
                        _shopHandled = false;
                        _inRedVineStage = false;
                        _roundNumberSynced = false;
                        _lastKnownRound = 0;
                        _lastKnownRoundTotal = 0;
                        Emit("INFO", "已点击重新挑战，等待新一局开始");
                        return;
                    }
                }

                // “点击空白处继续”不能点底部提示文字，必须点结算面板外的空白区域才能推进。
                bool clicked = await _screen.ClickLogicalAsync(
                    ScarletGambitLayout.FailureBlankClickX, ScarletGambitLayout.FailureBlankClickY, ct).ConfigureAwait(false);
                Emit("INFO", clicked
                    ? $"点击空白处推进失败结算（第 {attempt} 次）"
                    : "点击空白处被安全守卫放弃");
                await Task.Delay(1200, ct).ConfigureAwait(false);
            }
            Emit("WARN", "失败结算画面多次推进仍未出现重新挑战按钮，保持轮询");
        }

        private async Task<bool> TryClickRedVineEndAsync(Mat frame, CancellationToken ct)
        {
            bool found = _bank.TryMatch(frame, ScarletGambitLayout.ButtonRedVineEnd,
                ScarletGambitLayout.RedVineEndButtonRoi, _options.RedVineEndThreshold, out _, out double score);
            string source = $"模板分数 {score:0.00}";
            if (!found && _ocr != null)
            {
                var ocr = await ReadRoiOcrAsync(frame, ScarletGambitLayout.RedVineEndTextRoi, ct).ConfigureAwait(false);
                string text = (ocr?.Text ?? string.Empty).Trim();
                if (text.Contains("红藤", StringComparison.Ordinal) || text.Contains("尽头", StringComparison.Ordinal))
                {
                    found = true;
                    source = $"文字“{text}”";
                }
            }

            if (!found) return false;
            Emit("INFO", $"检测到红藤尽头入口（{source}），点击 ({ScarletGambitLayout.RedVineEndClickX},{ScarletGambitLayout.RedVineEndClickY}) 进入回合 15~24");
            await _screen.ClickLogicalAsync(ScarletGambitLayout.RedVineEndClickX,
                ScarletGambitLayout.RedVineEndClickY, ct).ConfigureAwait(false);
            await Task.Delay(_options.ContinueClickDelayMs, ct).ConfigureAwait(false);
            return true;
        }

        private async Task<bool> IsFinalVictoryScreenAsync(Mat frame, CancellationToken ct)
        {
            // 只有已经进入过红藤尽头（或本次运行从 >14 回合界面接管）时，
            // 无“红藤尽头”按钮的胜利页才是最终通关，避免把常规 14/14 误判为全程结束。
            if (!_inRedVineStage) return false;
            if (_ocr == null) return false;
            var ocr = await ReadRoiOcrAsync(frame, ScarletGambitLayout.ResultTitleRoi, ct).ConfigureAwait(false);
            string title = (ocr?.Text ?? string.Empty).Trim();
            return (title.Contains("成功", StringComparison.Ordinal)
                    || title.Contains("胜利", StringComparison.Ordinal)
                    || title.Contains("通关", StringComparison.Ordinal))
                   && (ocr?.Confidence ?? 0) >= 0.25;
        }

        public bool IsTableVisible(Mat frame)
        {
            // 未选牌时出牌按钮是暗色，btu_PlayCard 只匹配选牌后的米白态；
            // 牌桌存在性用始终可见的弃牌按钮锚点，避免主流程在主界面空转。
            double discardScore = _bank.MatchInRoi(frame, ScarletGambitLayout.ButtonDiscardCard,
                ScarletGambitLayout.DiscardButtonRoi, out _);
            double playScore = _bank.MatchInRoi(frame, ScarletGambitLayout.ButtonPlayCard,
                ScarletGambitLayout.PlayButtonRoi, out _);
            return Math.Max(discardScore, playScore) >= _options.TableAnchorThreshold;
        }

        private async Task HandleTableSideAsync(Mat frame, CancellationToken ct)
        {
            var recognition = await _tableSide.TryRecognizeAsync(frame, ct).ConfigureAwait(false);
            if (!recognition.IsOpen) return;

            try
            {
                string debugPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "scarlet_shop_last.png");
                Cv2.ImWrite(debugPath, frame);
            }
            catch
            {
                // 仅用于离线核对桌边服务 ROI，写入失败不影响主流程。
            }

            Emit("INFO", $"桌边服务 OCR：{recognition.RawSummary}");
            foreach (var offer in recognition.Offers)
            {
                if (offer.IsEmptySlot) continue;
                string mapped = offer.Buff != null
                    ? $"{offer.Buff.CategoryName}#{offer.Buff.Id} {offer.Buff.Name}（售价 {offer.EffectivePrice}，表价 {offer.Buff.Buy}，OCR价 “{offer.PriceOcrText}”）"
                    : $"未匹配到映射（售价 {offer.EffectivePrice}，OCR价 “{offer.PriceOcrText}”）";
                Emit("INFO", $"  #{offer.Index + 1} “{offer.OcrText}” -> {mapped}");
            }

            ShopRecognized?.Invoke(recognition);

            if (_tableSide.Options.AutoPurchase && _shopContextReader != null)
            {
                var context = await _shopContextReader.ReadAsync(frame, ct).ConfigureAwait(false);
                ApplyCachedRoundContext(context);
                context.OwnedJokerNames = _roundCoordinator.LastOwnedJokerNames;
                context.FocusHandType = _roundCoordinator.RunState.FocusHandType;
                LogTableSideContext("购买上下文", context);
                if (context.RoundNumber.HasValue)
                {
                    if (context.RoundNumber.Value > 14) _inRedVineStage = true;
                }

                // 刷到更强 Buff/可用道具但槽位或金币不够时，先卖弱 Buff / 低效火漆再买。
                if (_tableSideOptimizer != null)
                {
                    await _tableSideOptimizer.OptimizeAsync(frame, context, recognition.Offers, Emit, ct)
                        .ConfigureAwait(false);
                    using Mat? refreshedFrame = await _screen.CaptureAsync(ct).ConfigureAwait(false);
                    if (refreshedFrame != null && !refreshedFrame.Empty()
                        && _tableSide.IsShopOpen(refreshedFrame, out _))
                    {
                        context = await _shopContextReader.ReadAsync(refreshedFrame, ct).ConfigureAwait(false);
                        ApplyCachedRoundContext(context);
                        context.OwnedJokerNames = _roundCoordinator.LastOwnedJokerNames;
                        context.FocusHandType = _roundCoordinator.RunState.FocusHandType;
                        LogTableSideContext("出售后上下文", context);
                    }
                }

                var plan = _tableSide.BuildPurchasePlan(recognition, context);
                Emit("INFO", plan.Count == 0
                    ? "购买计划：无可购买项（阶段过滤/未匹配/余额不足/槽位已满）"
                    : $"购买计划：{string.Join(" → ", plan.ConvertAll(o => $"{o.Buff!.Name}({o.EffectivePrice})"))}");

                _roundCoordinator.RunState.BeginShopVisit();
                var purchase = await _tableSide.PurchaseAsync(recognition, context, ct).ConfigureAwait(false);
                foreach (var attempt in purchase.Attempts)
                {
                    Emit(attempt.Purchased ? "INFO" : "WARN", $"  #{attempt.Index + 1} {attempt.Name}：{attempt.Message}");
                    if (!attempt.Purchased) continue;
                    var boughtOffer = FindOfferByIndex(recognition.Offers, attempt.Index);
                    var boughtBuff = boughtOffer?.Buff;
                    HandType? upgraded = null;
                    if (boughtBuff != null
                        && boughtBuff.Category == ScarletBuffCategory.Planet
                        && TryMapPlanetHandType(boughtBuff.Id, out HandType upgradedType))
                    {
                        upgraded = upgradedType;
                        _roundCoordinator.UpgradeRunHandLevel(upgradedType, boughtBuff.Name);
                    }
                    _roundCoordinator.RecordRunPurchase(boughtBuff, attempt.Name,
                        boughtOffer?.EffectivePrice ?? 0, context.RoundNumber, upgraded);
                }
                if (purchase.StoppedOnUncertainty)
                    Emit("WARN", "桌边服务购买因结果不确定提前停止，不再补点");
            }
            else if (_tableSide.Options.AutoPurchase)
            {
                Emit("WARN", "已开启自动购买但未提供余额/槽位读取器，只做识别，不点击购买");
            }

            if (_options.ShopNextRoundButtonRoi.HasValue)
            {
                var roi = _options.ShopNextRoundButtonRoi.Value;
                using Mat? afterShop = await _screen.CaptureAsync(ct).ConfigureAwait(false);
                if (afterShop != null && !afterShop.Empty()
                    && _bank.TryMatch(afterShop, ScarletGambitLayout.ButtonNextRound, roi,
                        _options.ShopNextRoundThreshold, out var nextPoint, out double nextScore))
                {
                    Emit("INFO", $"检测到下一回合按钮（分数 {nextScore:0.00}），点击 ({nextPoint.X:0},{nextPoint.Y:0})");
                    await _screen.ClickLogicalAsync((int)Math.Round(nextPoint.X),
                        (int)Math.Round(nextPoint.Y), ct).ConfigureAwait(false);
                    await Task.Delay(_options.ContinueClickDelayMs, ct).ConfigureAwait(false);
                }
                else
                {
                    Emit("WARN", "未识别到下一回合按钮，保持当前界面并继续轮询");
                }
            }
            else
            {
                Emit("WARN", "未配置桌边服务“下一回合”按钮模板/ROI，等待界面自行切回牌桌");
            }
        }

        /// <summary>商店界面没有回合 HUD，按刚打完的牌桌回合推断下一回合，避免中后期仍按前期名单购买。</summary>
        private void ApplyCachedRoundContext(TableSidePurchaseContext context)
        {
            if (_lastKnownRound <= 0) return;
            int total = _lastKnownRoundTotal > 0 ? _lastKnownRoundTotal : 24;
            context.RoundTotal = total;
            context.RoundNumber = Math.Min(total, _lastKnownRound + 1);
            context.RoundOcrText = $"{context.RoundOcrText}|牌桌缓存 {_lastKnownRound}/{total}".Trim('|');
        }

        private void LogTableSideContext(string prefix, TableSidePurchaseContext context)
        {
            string round = context.RoundNumber.HasValue
                ? $"{context.RoundNumber}{(context.RoundTotal.HasValue ? "/" + context.RoundTotal : string.Empty)}"
                : $"未知({context.RoundOcrText})";
            Emit("INFO",
                $"{prefix}：回合={round} 余额={context.Funds?.ToString() ?? "未知"} " +
                $"知情者空位={context.FreeInformantSlots?.ToString() ?? "未知"} " +
                $"火漆空位={context.FreeSealSlots?.ToString() ?? "未知"}");
        }

        private static TableSideOffer? FindOfferByIndex(System.Collections.Generic.IReadOnlyList<TableSideOffer> offers, int index)
        {
            foreach (var offer in offers)
                if (offer.Index == index) return offer;
            return null;
        }

        /// <summary>行星牌 Id 按 p_balatroplanetstable 的 TargetHandType 对应牌型。</summary>
        private static bool TryMapPlanetHandType(int planetId, out HandType type)
        {
            switch (planetId)
            {
                case 1: type = HandType.Pair; return true;
                case 2: type = HandType.ThreeOfAKind; return true;
                case 3: type = HandType.FullHouse; return true;
                case 4: type = HandType.FourOfAKind; return true;
                case 5: type = HandType.Flush; return true;
                case 6: type = HandType.Straight; return true;
                case 7: type = HandType.TwoPair; return true;
                case 8: type = HandType.StraightFlush; return true;
                case 9: type = HandType.HighCard; return true;
                default: type = default; return false;
            }
        }

        private void Emit(string level, string message) => LogEmitted?.Invoke(level, message);
    }
}