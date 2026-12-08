using Guandan.Models;

namespace Guandan.Services;

public enum AiLevel { Basic, Intermediate, Advanced }

/// <summary>高级 AI 的思考预算。Threads 为 0 时按 CPU 自动选择；固定 Seed 且单线程时结果可复现。</summary>
public sealed record AiBudget(int ThinkMilliseconds = 1450, int MaxSamples = 6000, int Threads = 0, int? Seed = null)
{
    public static AiBudget Default { get; } = new();
}

/// <summary>
/// 统一 AI 引擎的参数配置：基础、中级、高级通过调整这些参数实现不同的智能分级，
/// 共享同一套拆牌规划、局势战术、记牌推理与两阶段蒙特卡洛搜索架构。
/// </summary>
public sealed record AiParameters(
    int PlannerBudget,
    bool AllowTwoWildFlush,
    bool ExactWildPairAlloc,
    bool UseCardCounting,
    double CooperationWeight,
    double TacticsDepth,
    bool ExactHandBreaking,
    double SearchTimeScale,
    int MaxSearchSamples,
    int MaxCandidates,
    int Phase1Samples,
    int Phase2TopK,
    bool UseHistoryInference,
    double InferenceStrength,
    double PlayoutEpsilon,
    bool UsePlayoutCardCount,
    double BaselinePrior)
{
    public static AiParameters Basic { get; } = new(
        PlannerBudget: 0,
        AllowTwoWildFlush: false,
        ExactWildPairAlloc: false,
        UseCardCounting: false,
        CooperationWeight: 0.0,
        TacticsDepth: 0.0,
        ExactHandBreaking: false,
        SearchTimeScale: 0.0,
        MaxSearchSamples: 0,
        MaxCandidates: 0,
        Phase1Samples: 0,
        Phase2TopK: 0,
        UseHistoryInference: false,
        InferenceStrength: 0.0,
        PlayoutEpsilon: 0.0,
        UsePlayoutCardCount: false,
        BaselinePrior: 0.0);

    public static AiParameters Intermediate { get; } = new(
        PlannerBudget: 1200,
        AllowTwoWildFlush: false,
        ExactWildPairAlloc: true,
        UseCardCounting: false,
        CooperationWeight: 0.75,
        TacticsDepth: 0.80,
        ExactHandBreaking: true,
        SearchTimeScale: 0.0,
        MaxSearchSamples: 0,
        MaxCandidates: 0,
        Phase1Samples: 0,
        Phase2TopK: 0,
        UseHistoryInference: false,
        InferenceStrength: 0.0,
        PlayoutEpsilon: 0.0,
        UsePlayoutCardCount: false,
        BaselinePrior: 0.0);

    public static AiParameters Advanced { get; } = new(
        PlannerBudget: 3200,
        AllowTwoWildFlush: true,
        ExactWildPairAlloc: true,
        UseCardCounting: true,
        CooperationWeight: 1.0,
        TacticsDepth: 1.0,
        ExactHandBreaking: true,
        SearchTimeScale: 1.0,
        MaxSearchSamples: 6000,
        MaxCandidates: 14,
        Phase1Samples: 32,
        Phase2TopK: 6,
        UseHistoryInference: true,
        InferenceStrength: 0.75,
        PlayoutEpsilon: 0.0,
        UsePlayoutCardCount: true,
        BaselinePrior: 0.025);

    public static AiParameters For(AiLevel level) => level switch
    {
        AiLevel.Advanced => Advanced,
        AiLevel.Intermediate => Intermediate,
        _ => Basic
    };
}

/// <summary>AI 一次决策能看到的全部信息：自己的手牌，以及所有座位都能看到的公开信息。</summary>
public sealed record AiTurn(Seat Seat, Card[] Hand, int Level, Play? Target, Seat? PreviousPlayer, int[] Remaining)
{
    public AiLevel Skill { get; init; } = AiLevel.Basic;
    public IReadOnlyList<PlayRecord> History { get; init; } = [];
    public IReadOnlyList<Exchange> Exchanges { get; init; } = [];
    public IReadOnlyList<Seat> Finished { get; init; } = [];
    public int Passes { get; init; }
    public int LevelTeam { get; init; } = -1;
    public IReadOnlyList<int> Levels { get; init; } = [2, 2];
    public AiBudget Budget { get; init; } = AiBudget.Default;
}

public static class AiPlayer
{
    /// <summary>为当前行动座位采集决策输入；其他座位只取张数，不取手牌。</summary>
    public static AiTurn Observe(MatchSession session, AiLevel skill, AiBudget? budget = null)
    {
        var seat = session.Current;
        return new AiTurn(seat, session.Hand(seat).ToArray(), session.Level, session.Target, session.LastPlayer,
            Table.Seats.Select(item => session.Hand(item).Count).ToArray())
        {
            Skill = skill,
            History = session.History.ToArray(),
            Exchanges = session.Exchanges.ToArray(),
            Finished = session.Finished.ToArray(),
            Passes = session.Passes,
            LevelTeam = session.LevelTeam,
            Levels = session.Levels.ToArray(),
            Budget = budget ?? AiBudget.Default
        };
    }

    /// <summary>所有难度统一进入同一套参数化 AI 引擎，按 AiParameters.For(turn.Skill) 分级。</summary>
    public static Play? Choose(AiTurn turn, CancellationToken token) =>
        Choose(turn, AiParameters.For(turn.Skill), token);

    /// <summary>允许直接传入自定义 AI 参数，便于调参、分级扩展与评测。</summary>
    public static Play? Choose(AiTurn turn, AiParameters parameters, CancellationToken token) =>
        AiSearch.Choose(turn, parameters, token);

    /// <summary>UI 等待 AI 决策的硬上限；超过后改用保底出法，避免卡住对局。</summary>
    public static TimeSpan DecisionTimeout(AiLevel skill, AiBudget? budget = null)
    {
        var profile = AiParameters.For(skill);
        if (profile.SearchTimeScale > 0)
        {
            var thinkMs = (int)Math.Ceiling((budget ?? AiBudget.Default).ThinkMilliseconds * profile.SearchTimeScale);
            return TimeSpan.FromMilliseconds(thinkMs + 1500);
        }
        return TimeSpan.FromMilliseconds(700);
    }

    /// <summary>进贡或还贡时选择要交出的牌（按当前难度的参数配置决定评估深度）。</summary>
    public static Card ChooseExchange(MatchSession session, AiLevel skill)
    {
        var eligible = session.EligibleExchangeCards();
        var level = session.Level;
        var profile = AiParameters.For(skill);
        if (profile.PlannerBudget <= 0 || eligible.Count == 1)
            return eligible.MinBy(card => CardRules.Power(card.Rank, level));

        var hand = session.Hand(session.Current);
        var returning = session.Phase == Phase.ReturnTribute
            ? session.Exchanges.FirstOrDefault(exchange => exchange.Returned is null)
            : null;
        var sameTeam = returning is not null && Table.Team(returning.Giver) == Table.Team(returning.Receiver);

        Card bestCard = eligible[0];
        var bestScore = double.NegativeInfinity;
        foreach (var card in eligible)
        {
            // 还贡时已知收到的贡牌，把「交出候选牌 + 收到贡牌」后的真实手牌送入拆牌规划评估。
            var nextHand = returning is not null
                ? AiTactics.ReplaceOne(hand, card, returning.Gift)
                : AiTactics.Without(hand, [card]);
            var score = HandPlanner.Plan(nextHand, level, profile.PlannerBudget,
                profile.AllowTwoWildFlush, profile.ExactWildPairAlloc).Score;

            var power = CardRules.Power(card.Rank, level);
            if (returning is not null)
            {
                if (sameTeam)
                {
                    // 还给队友：尽量在保护自身牌型的前提下送高点数牌
                    score += (0.04 + 0.04 * profile.CooperationWeight) * power;
                }
                else
                {
                    // 还给对手：偏向低点，且尽量少送 5–9（成顺子连接度最高的点数）
                    score -= (0.035 + 0.025 * profile.TacticsDepth) * power;
                    if (card.Rank is >= 5 and <= 9) score -= 0.035 * profile.TacticsDepth;
                    else if (card.Rank is 2 or 3 or 4 or 10) score += 0.02 * profile.TacticsDepth;
                }
            }
            if (score > bestScore)
            {
                bestScore = score;
                bestCard = card;
            }
        }
        return bestCard;
    }

    public static Play? Fallback(AiTurn turn) => turn.Target is null
        ? CardRules.Interpret([turn.Hand.MinBy(card => CardRules.Power(card.Rank, turn.Level))], turn.Level)[0]
        : null;
}
