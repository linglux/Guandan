using Guandan.Models;

namespace Guandan.Services;

/// <summary>AI 决策时可见的牌桌局面：只含公开信息与座位关系。</summary>
internal readonly record struct TableView(Seat Seat, int Level, Play? Target, Seat? Last, int[] Remaining)
{
    public Seat Partner => Table.Partner(Seat);
    public bool PartnerActive => Remaining[(int)Partner] > 0;
    public bool IsEnemy(Seat seat) => Table.Team(seat) != Table.Team(Seat);

    public int EnemyMin
    {
        get
        {
            var min = 99;
            foreach (var seat in Table.Seats)
                if (IsEnemy(seat) && Remaining[(int)seat] > 0) min = Math.Min(min, Remaining[(int)seat]);
            return min;
        }
    }

    public Seat NextActive
    {
        get
        {
            var next = Seat;
            do next = Table.Next(next); while (Remaining[(int)next] == 0 && next != Seat);
            return next;
        }
    }
}

/// <summary>
/// 中级战术：以拆牌规划为核心，领出先走弱组、给少牌队友送牌、避开对手的残牌张数；
/// 跟牌时不压队友，对手逼近出完时才拆牌或动用炸弹。
/// </summary>
internal static class AiTactics
{
    public static double Urgency(int remaining) => remaining switch
    {
        <= 0 => 0, 1 => 1, 2 => 0.9, <= 4 => 0.7, <= 7 => 0.45, <= 12 => 0.2, _ => 0.05
    };

    public static Play? Choose(AiTurn turn, CancellationToken token)
    {
        var legal = CardRules.LegalPlays(turn.Hand, turn.Level, turn.Target, token).ToArray();
        if (legal.Length == 0) return null;
        if (legal.FirstOrDefault(move => move.Cards.Length == turn.Hand.Length) is { } finish) return finish;
        var plan = HandPlanner.Plan(turn.Hand, turn.Level);
        var view = new TableView(turn.Seat, turn.Level, turn.Target, turn.PreviousPlayer, turn.Remaining);
        return Canonical(Decide(turn.Hand, plan, view, exact: true, token), legal, turn.Level, turn.Target);
    }

    public static Play? Decide(IReadOnlyList<Card> hand, HandPlan plan, TableView view, bool exact, CancellationToken token = default) =>
        view.Target is null ? Lead(hand, plan, view) : Follow(hand, plan, view, exact, token);

    /// <summary>把规划中的分组换成规则引擎认可的出法（含名称与逢人配说明）。</summary>
    public static Play? Canonical(Play? move, IReadOnlyList<Play> legal, int level, Play? target)
    {
        if (move is null)
            return target is null ? legal.Where(play => CardRules.Tier(play) == 0).MinBy(play => play.Power) ?? legal.FirstOrDefault() : null;
        if (legal.Contains(move)) return move;
        var interpretations = CardRules.Interpret(move.Cards, level).Where(play => CardRules.Beats(play, target)).ToArray();
        var exact = interpretations.FirstOrDefault(play => play.Kind == move.Kind && play.Power == move.Power)
            ?? interpretations.OrderByDescending(play => CardRules.Tier(play)).ThenByDescending(play => play.Power).FirstOrDefault();
        if (exact is not null) return exact;
        return target is null ? Canonical(null, legal, level, null) : null;
    }

    public static Play Lead(IReadOnlyList<Card> hand, HandPlan plan, TableView view)
    {
        var normal = new List<Play>();
        var bombs = new List<Play>();
        foreach (var group in plan.Groups) (CardRules.Tier(group) == 0 ? normal : bombs).Add(group);
        if (normal.Count == 0)
            return bombs.Count > 0 ? bombs.MinBy(bomb => (CardRules.Tier(bomb), bomb.Power))! : Single(hand.MinBy(card => CardRules.Power(card.Rank, view.Level)), view.Level);
        if (normal.Count == 1) return normal[0];

        // 剩下的非炸弹分组几乎都能收回牌权时，先打大的，最后一手走小的。
        var sure = normal.Where(group => HandPlanner.Strength(group) >= 0.85).ToList();
        if (sure.Count > 0 && normal.Count - sure.Count <= 1) return sure.MaxBy(group => group.Cards.Length)!;

        var enemyMin = view.EnemyMin;
        var partnerLeft = view.Remaining[(int)view.Partner];
        if (view.PartnerActive && partnerLeft <= 2 && enemyMin > 2)
        {
            var feed = normal.Where(group => group.Cards.Length == partnerLeft && group.Kind is Kind.Single or Kind.Pair).MinBy(group => group.Power);
            if (feed is null && partnerLeft == 1)
                feed = Single(hand.Where(card => !card.IsWild(view.Level)).DefaultIfEmpty(hand[0]).MinBy(card => CardRules.Power(card.Rank, view.Level)), view.Level);
            if (feed is not null) return feed;
        }

        var danger = 0;
        foreach (var seat in Table.Seats)
            if (view.IsEnemy(seat) && view.Remaining[(int)seat] is > 0 and <= 3) danger = Math.Max(danger, view.Remaining[(int)seat]);
        var pool = normal;
        if (danger > 0)
        {
            var safe = normal.Where(group => group.Cards.Length > danger).ToList();
            if (safe.Count == 0) return normal.MaxBy(group => (HandPlanner.Strength(group), group.Cards.Length))!;
            pool = safe;
        }
        return pool.MinBy(group => HandPlanner.Strength(group) - 0.035 * group.Cards.Length)!;
    }

    public static Play? Follow(IReadOnlyList<Card> hand, HandPlan plan, TableView view, bool exact, CancellationToken token)
    {
        var target = view.Target!;
        var groups = plan.Groups;
        if (groups.Count == 1 && CardRules.Beats(groups[0], target)) return groups[0];
        var bombs = groups.Where(group => CardRules.Tier(group) > 0).ToList();
        var beaters = groups.Where(group => CardRules.Tier(group) == 0 && CardRules.Beats(group, target)).ToList();

        if (view.Last is { } mate && mate != view.Seat && !view.IsEnemy(mate))
        {
            // 队友的牌一般不压；只有下家对手即将走完且队友的牌偏小时才顶大牌拦截。
            var next = view.NextActive;
            var nextLeft = view.Remaining[(int)next];
            if (view.IsEnemy(next) && Urgency(nextLeft) >= 0.9 && nextLeft >= target.Cards.Length
                && CardRules.Tier(target) == 0 && HandPlanner.Strength(target) < 0.5 && beaters.Count > 0)
                return beaters.MaxBy(group => group.Power);
            return null;
        }

        var urgency = Math.Max(view.Last is { } who ? Urgency(view.Remaining[(int)who]) : 0, 0.8 * Urgency(view.EnemyMin));
        var targetStrength = HandPlanner.Strength(target);
        if (beaters.Count > 0)
        {
            var pick = beaters.MinBy(group => group.Power)!;
            if (HandPlanner.Strength(pick) < 0.55 || urgency >= 0.35 || targetStrength >= 0.35 || plan.Turns <= 3) return pick;
        }
        else if (CardRules.Tier(target) == 0)
        {
            var broken = exact ? BreakExact(hand, plan, view, urgency, token) : BreakQuick(plan, view, urgency);
            if (broken is not null) return broken;
        }

        if (bombs.Count > 0 && (urgency >= 0.7 || plan.Turns <= bombs.Count))
            return bombs.Where(bomb => CardRules.Beats(bomb, target)).MinBy(bomb => (CardRules.Tier(bomb), bomb.Power));
        return null;
    }

    private static Play? BreakExact(IReadOnlyList<Card> hand, HandPlan plan, TableView view, double urgency, CancellationToken token)
    {
        var need = 0.1 - 0.8 * urgency;
        Play? best = null;
        var bestGain = double.NegativeInfinity;
        var options = CardRules.LegalPlays(hand, view.Level, view.Target, token)
            .Where(play => CardRules.Tier(play) == 0).OrderBy(play => play.Power).Take(10);
        foreach (var move in options)
        {
            var gain = HandPlanner.Plan(Without(hand, move.Cards), view.Level).Score - plan.Score;
            if (gain > bestGain) { bestGain = gain; best = move; }
        }
        return bestGain >= need ? best : null;
    }

    private static Play? BreakQuick(HandPlan plan, TableView view, double urgency)
    {
        var target = view.Target!;
        if (urgency < 0.45 || target.Kind is not (Kind.Single or Kind.Pair)) return null;
        Play? best = null;
        foreach (var group in plan.Groups)
        {
            if (CardRules.Tier(group) > 0 || group.Kind == Kind.Single) continue;
            if (target.Kind == Kind.Single)
            {
                foreach (var card in group.Cards)
                {
                    var power = CardRules.Power(card.Rank, view.Level);
                    if (power > target.Power && (best is null || power < best.Power)) best = Single(card, view.Level);
                }
                continue;
            }
            foreach (var rank in group.Cards.Where(card => !card.IsWild(view.Level)).GroupBy(card => card.Rank).Where(cards => cards.Count() >= 2))
            {
                var power = CardRules.Power(rank.Key, view.Level);
                if (power > target.Power && (best is null || power < best.Power))
                    best = new Play(Kind.Pair, power, null, rank.Take(2).ToArray(), "", "");
            }
        }
        return best;
    }

    public static Play Single(Card card, int level) => new(Kind.Single, CardRules.Power(card.Rank, level), null, [card], "", "");

    public static Card[] Without(IReadOnlyList<Card> hand, IReadOnlyList<Card> cards)
    {
        var used = new HashSet<int>(cards.Select(card => card.Id));
        return hand.Where(card => !used.Contains(card.Id)).ToArray();
    }
}
