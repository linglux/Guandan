using Guandan.Models;

namespace Guandan.Services;

public enum AiLevel { Basic, Intermediate, Advanced }

/// <summary>高级 AI 的思考预算。Threads 为 0 时按 CPU 自动选择；固定 Seed 且单线程时结果可复现。</summary>
public sealed record AiBudget(int ThinkMilliseconds = 1450, int MaxSamples = 6000, int Threads = 0, int? Seed = null)
{
    public static AiBudget Default { get; } = new();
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

    public static Play? Choose(AiTurn turn, CancellationToken token) => turn.Skill switch
    {
        AiLevel.Advanced => AiSearch.Choose(turn, token),
        AiLevel.Intermediate => AiTactics.Choose(turn, token),
        _ => ChooseBasic(turn, token)
    };

    /// <summary>UI 等待 AI 决策的硬上限；超过后改用保底出法，避免卡住对局。</summary>
    public static TimeSpan DecisionTimeout(AiLevel skill, AiBudget? budget = null) =>
        TimeSpan.FromMilliseconds(skill == AiLevel.Advanced ? (budget ?? AiBudget.Default).ThinkMilliseconds + 1500 : 700);

    /// <summary>进贡或还贡时选择要交出的牌（会话当前行动者）。</summary>
    public static Card ChooseExchange(MatchSession session, AiLevel skill)
    {
        var eligible = session.EligibleExchangeCards();
        var level = session.Level;
        if (skill == AiLevel.Basic || eligible.Count == 1) return eligible.MinBy(card => CardRules.Power(card.Rank, level));

        // 交出后剩余手牌的拆牌质量最高；还贡给对手时偏向小牌，还给队友时偏向大牌。
        var hand = session.Hand(session.Current);
        var returning = session.Phase == Phase.ReturnTribute ? session.Exchanges.FirstOrDefault(exchange => exchange.Returned is null) : null;
        var lean = returning is null ? 0 : Table.Team(returning.Giver) == Table.Team(returning.Receiver) ? 0.03 : -0.03;
        return eligible.MaxBy(card => HandPlanner.Plan(AiTactics.Without(hand, [card]), level).Score + lean * CardRules.Power(card.Rank, level));
    }

    public static Play? Fallback(AiTurn turn) => turn.Target is null
        ? CardRules.Interpret([turn.Hand.MinBy(card => CardRules.Power(card.Rank, turn.Level))], turn.Level)[0]
        : null;

    private static Play? ChooseBasic(AiTurn turn, CancellationToken token)
    {
        var moves = CardRules.LegalPlays(turn.Hand, turn.Level, turn.Target, token).ToArray();
        if (moves.Length == 0) return null;
        if (moves.FirstOrDefault(move => move.Cards.Length == turn.Hand.Length) is { } finish) return finish;

        var enemyLow = Table.Seats.Any(seat => Table.Team(seat) != Table.Team(turn.Seat) && turn.Remaining[(int)seat] is > 0 and <= 3);
        if (turn.PreviousPlayer is { } previous && Table.Team(previous) == Table.Team(turn.Seat))
            return null;
        if (turn.Target is null)
            return moves.MinBy(move => (CardRules.Tier(move) == 0 ? 0 : 1,
                enemyLow && move.Kind == Kind.Single ? 1 : 0, -move.Cards.Length, move.Power));

        return moves.MinBy(move => (CardRules.Tier(move), enemyLow && move.Kind == Kind.Single ? -move.Power : move.Power));
    }
}
