using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TrustSP.Models.ScarletGambit;

namespace TrustSP.Infrastructure.ScarletGambit
{
    /// <summary>基础设施层统一命名空间：截图/OCR/状态读取/点击注入/配置仓储都在这里实现抽象接口。</summary>
    public readonly record struct ScarletPoint(double X, double Y);

    /// <summary>手牌识别出的一张牌：带本手内稳定 CardId 与当前屏幕中心坐标。</summary>
    public sealed class RecognizedHandCard
    {
        public string CardId { get; init; } = string.Empty;
        public CardSuit Suit { get; init; }
        public int Number { get; init; }
        public PokerBuffType? BuffType { get; init; }
        public double BuffValue { get; init; }
        public int Edition { get; init; }
        public int Seal { get; init; }
        public double Confidence { get; init; } = 1.0;
        public double CenterX { get; init; }
        public double CenterY { get; init; }
        public string RawText { get; init; } = string.Empty;

        public ScarletCard ToCard()
        {
            return new ScarletCard
            {
                Id = CardId,
                Number = Number,
                Suit = Suit,
                BuffType = BuffType,
                BuffValue = BuffValue,
                Edition = Edition,
                Seal = Seal,
            };
        }
    }

    /// <summary>一次手牌识别快照。</summary>
    public sealed class HandRecognitionSnapshot
    {
        public IReadOnlyList<RecognizedHandCard> Cards { get; init; } = Array.Empty<RecognizedHandCard>();
        /// <summary>整手置信度（0~1）；低于阈值时 RoundCoordinator 会重新截图，不交给策略。</summary>
        public double HandConfidence { get; init; } = 1.0;
        public double MinCardConfidence { get; init; }
        public string RawText { get; init; } = string.Empty;
        public DateTime CapturedAt { get; init; }

        public RecognizedHandCard? FindCard(string cardId)
        {
            return Cards.FirstOrDefault(c => string.Equals(c.CardId, cardId, StringComparison.Ordinal));
        }

        public string ToHandText()
        {
            if (Cards.Count == 0) return "（空）";
            return string.Join(" ", Cards.Select(c => $"{c.ToCard().GetFullName()}({c.CardId})"));
        }
    }

    /// <summary>手牌识别器抽象：将截图转换为带稳定 CardId 的手牌列表（实现方负责截图/OCR/模板匹配）。</summary>
    public interface IScarletHandCardRecognizer
    {
        Task<HandRecognitionSnapshot> RecognizeAsync(CancellationToken ct);
    }

    /// <summary>界面上的回合状态读数，附带字段置信度，供账本与识别冲突时按置信度分别处理。</summary>
    public sealed class GameUiState
    {
        public int FieldId { get; init; }
        public int RoundIndex { get; init; }
        public double TargetScore { get; init; }
        public double TotalScore { get; init; }
        public int HandsRemaining { get; init; }
        public int DiscardsRemaining { get; init; }
        /// <summary>当前是否处于可出牌状态（非动画、非结算、非过线）。</summary>
        public bool IsPlayable { get; init; }
        public bool IsRoundWon { get; init; }
        /// <summary>整个对局是否已结束（胜利或失败）。</summary>
        public bool IsRunEnded { get; init; }
        /// <summary>当前是否处于带“点击继续”的结算/过场界面（此时顶部 HUD 已不可读）。</summary>
        public bool IsSettlementScreen { get; init; }
        public double StateConfidence { get; init; } = 1.0;
        public double TargetScoreConfidence { get; init; } = 1.0;
        public double TotalScoreConfidence { get; init; } = 1.0;
        public double HandsRemainingConfidence { get; init; } = 1.0;
        public string RawText { get; init; } = string.Empty;

        // 可选：若状态读取器能同时提供知情者/牌型等级（实机由 OCR 或画面状态读取，模拟世界直接给出），
        // 新回合初始化账本时会采用；为 null 表示当前读取器不提供，由账本沿用已有快照或默认值。
        public IReadOnlyList<ScarletJoker>? Jokers { get; init; }
        /// <summary>当前已识别到的知情者名称，供桌边服务按持有阵容选择要升级的牌型。</summary>
        public IReadOnlyList<string>? InformantNames { get; init; }
        /// <summary>带槽位、版本词条的知情者完整快照，供整局状态服务记录与策略计分使用。</summary>
        public IReadOnlyList<ScarletInformantSnapshot>? InformantSnapshots { get; init; }
        public IReadOnlyDictionary<HandType, int>? HandLevels { get; init; }
    }

    /// <summary>读取界面上的目标分、累计分、剩余次数及回合状态。</summary>
    public interface IGameStateReader
    {
        Task<GameUiState> ReadAsync(CancellationToken ct);
    }

    /// <summary>等待回合稳定（发牌/动画结束），以界面锚点及连续稳定帧为准，不只依赖固定延时。</summary>
    public interface IScarletStabilityWaiter
    {
        Task WaitStableAsync(CancellationToken ct);
    }

    /// <summary>出牌执行结果。</summary>
    public sealed class ScarletPlayExecutionResult
    {
        public bool Executed { get; init; }
        public string ErrorMessage { get; init; } = string.Empty;
        public IReadOnlyList<string> ClickedCardIds { get; init; } = Array.Empty<string>();
        public IReadOnlyList<ScarletPoint> ClickedPositions { get; init; } = Array.Empty<ScarletPoint>();
    }

    /// <summary>
    /// 出牌执行器抽象：把策略返回的 CardId 映射为最新手牌位置并执行点击。
    /// 坐标只在执行前由实现方根据最新识别结果计算，策略本身不接触屏幕坐标。
    /// </summary>
    public interface IPlayCardExecutor
    {
        Task<ScarletPlayExecutionResult> PlayCardsAsync(IReadOnlyList<string> cardIds, CancellationToken ct);
    }

    /// <summary>弃牌执行器抽象：选牌后点击弃牌按钮，不消耗出牌次数，用于补强当前手牌。</summary>
    public interface IScarletDiscardExecutor
    {
        Task<ScarletPlayExecutionResult> DiscardCardsAsync(IReadOnlyList<string> cardIds, CancellationToken ct);
    }

    /// <summary>配置仓储抽象：加载原始 16 份 JSON。</summary>
    public interface IScarletConfigRepository
    {
        ScarletGambitConfig Current { get; }
        void Reload();
    }

    /// <summary>配置文件定位与 JSON 仓储实现。</summary>
    public static class ScarletConfigPaths
    {
        public const string RelativeConfigDirectory = "Assets/ScarletGambit/Config";

        public static string DefaultConfigDirectory
        {
            get
            {
                string baseDir = Path.Combine(AppContext.BaseDirectory, "Assets", "ScarletGambit", "Config");
                if (Directory.Exists(baseDir)) return baseDir;

                // 设计器/调试宿主工作目录兜底
                string cwdDir = Path.Combine(Environment.CurrentDirectory, "Assets", "ScarletGambit", "Config");
                if (Directory.Exists(cwdDir)) return cwdDir;

                return baseDir;
            }
        }
    }

    public sealed class JsonScarletConfigRepository : IScarletConfigRepository
    {
        private readonly object _lock = new();
        private readonly string _configDirectory;
        private ScarletGambitConfig? _current;

        public JsonScarletConfigRepository(string? configDirectory = null)
        {
            _configDirectory = string.IsNullOrWhiteSpace(configDirectory)
                ? ScarletConfigPaths.DefaultConfigDirectory
                : configDirectory;
        }

        public string ConfigDirectory => _configDirectory;

        public ScarletGambitConfig Current
        {
            get
            {
                if (_current != null) return _current;
                lock (_lock)
                {
                    _current ??= ScarletGambitConfigLoader.LoadFromDirectory(_configDirectory);
                    return _current;
                }
            }
        }

        public void Reload()
        {
            lock (_lock)
            {
                _current = ScarletGambitConfigLoader.LoadFromDirectory(_configDirectory);
            }
        }
    }
}