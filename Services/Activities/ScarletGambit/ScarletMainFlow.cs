using System;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;
using TrustSP.Infrastructure.ScarletGambit;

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
        private readonly ScarletMainFlowOptions _options;

        private bool _shopHandled;

        public ScarletMainFlow(
            IScarletScreenGateway screen,
            ScarletGambitTemplateBank bank,
            ScarletTableSideService tableSide,
            RoundCoordinator roundCoordinator,
            ScarletMainFlowOptions? options = null,
            IScarletTableSideContextReader? shopContextReader = null)
        {
            _screen = screen ?? throw new ArgumentNullException(nameof(screen));
            _bank = bank ?? throw new ArgumentNullException(nameof(bank));
            _tableSide = tableSide ?? throw new ArgumentNullException(nameof(tableSide));
            _roundCoordinator = roundCoordinator ?? throw new ArgumentNullException(nameof(roundCoordinator));
            _options = options ?? new ScarletMainFlowOptions();
            _shopContextReader = shopContextReader;
        }

        public ScarletMainFlowOptions Options => _options;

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
                        continue;
                    }

                    // 2) 桌边服务：先模版确认再 OCR 映射/购买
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

            Emit("INFO", $"桌边服务 OCR：{recognition.RawSummary}");
            foreach (var offer in recognition.Offers)
            {
                if (offer.IsEmptySlot) continue;
                string mapped = offer.Buff != null
                    ? $"{offer.Buff.CategoryName}#{offer.Buff.Id} {offer.Buff.Name}（售价 {offer.Buff.Buy}）"
                    : "未匹配到映射";
                Emit("INFO", $"  #{offer.Index + 1} “{offer.OcrText}” -> {mapped}");
            }

            ShopRecognized?.Invoke(recognition);

            if (_tableSide.Options.AutoPurchase && _shopContextReader != null)
            {
                var context = await _shopContextReader.ReadAsync(frame, ct).ConfigureAwait(false);
                var plan = _tableSide.BuildPurchasePlan(recognition, context);
                Emit("INFO", plan.Count == 0
                    ? "购买计划：无可购买项（未匹配/余额不足/槽位已满）"
                    : $"购买计划：{string.Join(" → ", plan.ConvertAll(o => o.Buff!.Name))}");

                var purchase = await _tableSide.PurchaseAsync(recognition, context, ct).ConfigureAwait(false);
                foreach (var attempt in purchase.Attempts)
                    Emit(attempt.Purchased ? "INFO" : "WARN", $"  #{attempt.Index + 1} {attempt.Name}：{attempt.Message}");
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

        private void Emit(string level, string message) => LogEmitted?.Invoke(level, message);
    }
}