using Guandan.Models;

namespace Guandan.Services;

/// <summary>AI 决策时可见的牌桌局面：只含公开信息、座位顺序与可选记牌统计。</summary>
internal readonly struct TableView
{
    public readonly Seat Seat;
    public readonly int Level;
    public readonly Play? Target;
    public readonly Seat? Last;
    public readonly int[] Remaining;
    public readonly int Passes;
    public readonly Seat? FirstFinisher;
    public readonly int FinishedCount;
    public readonly CardCountView? Counts;

    public TableView(Seat seat, int level, Play? target, Seat? last, int[] remaining,
        int passes = 0, Seat? firstFinisher = null, int finishedCount = -1, CardCountView? counts = null)
    {
        Seat = seat;
        Level = level;
        Target = target;
        Last = last;
        Remaining = remaining;
        Passes = passes;
        FirstFinisher = firstFinisher;
        if (finishedCount >= 0) FinishedCount = finishedCount;
        else
        {
            var done = 0;
            for (var i = 0; i < 4; i++) if (remaining[i] == 0) done++;
            FinishedCount = done;
        }
        Counts = counts;
    }

    public Seat Partner => Table.Partner(Seat);
    public Seat RightSeat => Table.Next(Seat);
    public Seat LeftSeat => Table.Next(Partner);
    public int MyRem => Remaining[(int)Seat];
    public int PartnerRem => Remaining[(int)Partner];
    public int RightRem => Remaining[(int)RightSeat];
    public int LeftRem => Remaining[(int)LeftSeat];
    public bool PartnerActive => PartnerRem > 0;
    public bool RightActive => RightRem > 0;
    public bool LeftActive => LeftRem > 0;
    public bool IsEnemy(Seat seat) => Table.Team(seat) != Table.Team(Seat);
    public bool PartnerFinished => PartnerRem == 0;
    public bool EnemyFinished => RightRem == 0 || LeftRem == 0;
    public bool PartnerIsFirst => FirstFinisher is { } f && f == Partner;
    public bool EnemyIsFirst => FirstFinisher is { } f && IsEnemy(f);
    public bool PartnerYetToAct => PartnerActive && Last is { } last && last == LeftSeat;

    /// <summary>本圈在我之后还有多少仍在局内的座位将行动（0 表示我过牌即立即换圈）。</summary>
    public int RemainingToAct
    {
        get
        {
            if (Last is not { } last) return 0;
            var active = 4 - FinishedCount;
            var lastActive = Remaining[(int)last] > 0 ? 1 : 0;
            var required = active - lastActive;
            var left = required - Passes - 1;
            return left > 0 ? left : 0;
        }
    }

    public int EnemyMin
    {
        get
        {
            var min = 99;
            if (RightRem > 0 && RightRem < min) min = RightRem;
            if (LeftRem > 0 && LeftRem < min) min = LeftRem;
            return min;
        }
    }

    public int EnemyMax
    {
        get
        {
            var max = 0;
            if (RightRem > max) max = RightRem;
            if (LeftRem > max) max = LeftRem;
            return max;
        }
    }

    public Seat NextActive
    {
        get
        {
            var next = Seat;
            for (var i = 0; i < 4; i++)
            {
                next = Table.Next(next);
                if (Remaining[(int)next] > 0) return next;
            }
            return Seat;
        }
    }

    public double EvalStrength(Play play) => HandPlanner.Strength(play);
    public bool IsBoss(Play play) => Counts is { } c ? c.IsBoss(play) : HandPlanner.Strength(play) >= 0.88;
}

/// <summary>
/// 参数化战术引擎：统一服务基础、中级、高级与蒙特卡洛推演内部。
/// 根据 AiParameters 自动启用不同深度的拆牌、记牌、门风卡位、双上/防双下、送牌、保配与控炸逻辑。
/// </summary>
internal static class AiTactics
{
    public static double Urgency(int remaining) => remaining switch
    {
        <= 0 => 0, 1 => 1.0, 2 => 0.92, 3 => 0.78, 4 => 0.68, <= 6 => 0.50, <= 9 => 0.30, <= 13 => 0.16, _ => 0.05
    };

    public static Play? Choose(AiTurn turn, AiParameters profile, CancellationToken token)
    {
        var legal = CardRules.LegalPlays(turn.Hand, turn.Level, turn.Target, token).ToArray();
        if (legal.Length == 0) return null;
        for (var i = 0; i < legal.Length; i++)
            if (legal[i].Cards.Length == turn.Hand.Length) return legal[i];

        if (profile.PlannerBudget <= 0)
            return ChooseBasic(turn, legal);

        CardCountView? counts = profile.UseCardCounting ? CardCountView.FromTurn(turn) : null;
        var plan = HandPlanner.Plan(turn.Hand, turn.Level, profile.PlannerBudget,
            profile.AllowTwoWildFlush, profile.ExactWildPairAlloc);
        var firstFinisher = turn.Finished.Count > 0 ? turn.Finished[0] : (Seat?)null;
        var view = new TableView(turn.Seat, turn.Level, turn.Target, turn.PreviousPlayer, turn.Remaining,
            turn.Passes, firstFinisher, turn.Finished.Count, counts);
        return Canonical(Decide(turn.Hand, plan, view, profile, exact: true, token), legal, turn.Level, turn.Target);
    }

    private static Play? ChooseBasic(AiTurn turn, Play[] moves)
    {
        var enemyLow = Table.Seats.Any(seat => Table.Team(seat) != Table.Team(turn.Seat) && turn.Remaining[(int)seat] is > 0 and <= 3);
        if (turn.PreviousPlayer is { } previous && Table.Team(previous) == Table.Team(turn.Seat))
            return null;
        if (turn.Target is null)
            return moves.MinBy(move => (CardRules.Tier(move) == 0 ? 0 : 1,
                enemyLow && move.Kind == Kind.Single ? 1 : 0, -move.Cards.Length, move.Power));

        return moves.MinBy(move => (CardRules.Tier(move), enemyLow && move.Kind == Kind.Single ? -move.Power : move.Power));
    }

    public static Play? Decide(IReadOnlyList<Card> hand, HandPlan plan, in TableView view,
        AiParameters profile, bool exact, CancellationToken token = default) =>
        view.Target is null
            ? Lead(hand is Card[] arr ? arr : hand.ToArray(), plan, view, profile)
            : Follow(hand, plan, view, profile, exact, token);

    /// <summary>推演热路径零分配入口（直接接收平铺手牌 Span，无需 List 包装）。</summary>
    public static Play? DecideFast(ReadOnlySpan<Card> hand, HandPlan plan, in TableView view, AiParameters profile) =>
        view.Target is null ? Lead(hand, plan, view, profile) : FollowFast(plan, view, profile);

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

    /// <summary>检测领出时是否存在数学上近乎无解的必胜兑现手（例如仅剩 2 组且首手为绝大顶张/无解炸弹）。</summary>
    public static Play? FindUnstoppableWinLead(HandPlan plan, in TableView view)
    {
        if (view.Counts is not { } counts) return null;
        var groups = plan.Groups;
        if (groups.Count == 0) return null;
        if (groups.Count == 1) return groups[0];

        var canEnemyBomb = counts.CanEnemyHaveBomb(view.EnemyMax);
        Play? bestBoss = null;
        Play? bestUnbeatableBomb = null;
        var nonBossCount = 0;

        for (var i = 0; i < groups.Count; i++)
        {
            var g = groups[i];
            if (CardRules.Tier(g) > 0)
            {
                if (counts.IsBombUnbeatable(g))
                {
                    if (bestUnbeatableBomb is null || CardRules.Tier(g) < CardRules.Tier(bestUnbeatableBomb))
                        bestUnbeatableBomb = g;
                }
                else nonBossCount++;
            }
            else if (!canEnemyBomb && counts.IsBoss(g))
            {
                if (bestBoss is null || g.Cards.Length > bestBoss.Cards.Length) bestBoss = g;
            }
            else nonBossCount++;
        }

        // 至多 1 手非绝大牌时，先兑现绝大普通牌或绝大炸弹即可必胜走完
        if (nonBossCount <= 1)
            return bestBoss ?? bestUnbeatableBomb;
        return null;
    }

    public static Play Lead(ReadOnlySpan<Card> hand, HandPlan plan, in TableView view, AiParameters profile)
    {
        var groups = plan.Groups;
        var normalCount = 0;
        var bombCount = 0;
        Play? smallestBomb = null;
        Play? largestBomb = null;
        Play? singleNormal = null;

        for (var i = 0; i < groups.Count; i++)
        {
            var g = groups[i];
            var tier = CardRules.Tier(g);
            if (tier == 0)
            {
                normalCount++;
                singleNormal = g;
            }
            else
            {
                bombCount++;
                if (smallestBomb is null || tier < CardRules.Tier(smallestBomb)
                    || (tier == CardRules.Tier(smallestBomb) && g.Power < smallestBomb.Power))
                    smallestBomb = g;
                if (largestBomb is null || tier > CardRules.Tier(largestBomb)
                    || (tier == CardRules.Tier(largestBomb) && g.Power > largestBomb.Power))
                    largestBomb = g;
            }
        }

        if (normalCount == 0)
            return smallestBomb ?? Single(MinPowerCard(hand, view.Level), view.Level);

        // 1) 仅剩 1 组普通牌 + ≥1 组炸弹：若最后一手偏弱且炸弹安全/多炸/对手残牌紧张，先甩炸弹锁胜再清最后一手
        if (normalCount == 1)
        {
            if (bombCount > 0 && profile.TacticsDepth >= 0.7)
            {
                var lastStrength = view.EvalStrength(singleNormal!);
                var bombSafe = view.Counts is { } c
                    ? c.IsBombUnbeatable(largestBomb!)
                    : CardRules.Tier(largestBomb!) >= 3;
                if (lastStrength < 0.72 && (bombSafe || view.EnemyMin <= 6 || bombCount >= 2 || view.PartnerIsFirst))
                    return largestBomb!;
            }
            return singleNormal!;
        }

        // 2) 绝大顶张/残局兑现：若除 1 组外其余普通组几乎稳拿牌权（或炸弹足以收尾），先出顶张再走最后弱组
        if (profile.TacticsDepth >= 0.5)
        {
            var sureCount = 0;
            Play? bestSure = null;
            var bestSureScore = double.NegativeInfinity;
            for (var i = 0; i < groups.Count; i++)
            {
                var g = groups[i];
                if (CardRules.Tier(g) > 0) continue;
                var s = view.EvalStrength(g);
                if (s >= 0.85 || view.IsBoss(g))
                {
                    sureCount++;
                    var sc = s + 0.05 * g.Cards.Length;
                    if (sc > bestSureScore) { bestSureScore = sc; bestSure = g; }
                }
            }
            if (bestSure is not null && normalCount - sureCount <= 1)
                return bestSure;

            // 仅剩 2 组普通牌（不同牌型）且强组有较高控牌力：先打强组再清弱组，避免弱组被接后手里不同牌型无法回应
            if (normalCount == 2 && bombCount == 0 && profile.TacticsDepth >= 0.7)
            {
                Play? g1 = null, g2 = null;
                for (var i = 0; i < groups.Count; i++)
                {
                    if (CardRules.Tier(groups[i]) > 0) continue;
                    if (g1 is null) g1 = groups[i]; else { g2 = groups[i]; break; }
                }
                if (g1 is not null && g2 is not null && g1.Kind != g2.Kind)
                {
                    var s1 = view.EvalStrength(g1);
                    var s2 = view.EvalStrength(g2);
                    var stronger = s1 >= s2 ? g1 : g2;
                    var maxS = Math.Max(s1, s2);
                    if (maxS >= 0.52 || view.IsBoss(stronger)) return stronger;
                }
            }
        }

        // 3) 给少牌队友送牌（放对家）：考虑下家安全与队友实际残牌张数
        var coop = profile.CooperationWeight;
        var partnerLeft = view.PartnerRem;
        if (coop > 0 && view.PartnerActive && partnerLeft is >= 1 and <= 5)
        {
            // 对家直连（下家敌方已出完）最安全；否则需避免下家敌方仅剩同张数截胡
            var rightBlocks = view.RightActive && view.RightRem <= partnerLeft;
            var partnerCloser = partnerLeft <= 2
                || (partnerLeft <= 3 && view.MyRem >= 6)
                || (partnerLeft <= 5 && view.MyRem >= 10 && (!rightBlocks || view.EnemyIsFirst));
            if (partnerCloser && (!rightBlocks || (!view.RightActive)))
            {
                var feed = FindBestFeed(hand, groups, partnerLeft, view.Level);
                if (feed is not null) return feed;
            }
        }

        // 4) 避开敌方报牌张数（尤其防下家）：下家剩 1 张绝不轻出小单，剩 2 张避小对
        var danger = 0;
        if (view.RightActive && view.RightRem <= 3) danger = view.RightRem;
        if (view.LeftActive && view.LeftRem <= 3 && view.LeftRem > danger) danger = view.LeftRem;

        var rightDanger1 = view.RightActive && view.RightRem == 1;
        var rightDanger2 = view.RightActive && view.RightRem == 2;

        if (danger > 0)
        {
            Play? bestSafe = null;
            var bestSafeScore = double.NegativeInfinity;
            Play? strongestFallback = null;
            var strongestFallbackScore = double.NegativeInfinity;

            for (var i = 0; i < groups.Count; i++)
            {
                var g = groups[i];
                if (CardRules.Tier(g) > 0) continue;
                var s = view.EvalStrength(g);
                var len = g.Cards.Length;

                // 避开危险张数（若下家仅剩 1 张，任何非单张或绝大单张均相对安全）
                var safe = len > danger || (danger == 1 && g.Kind != Kind.Single);
                if (safe)
                {
                    var sc = LeadGroupScore(g, s, view, profile);
                    if (sc > bestSafeScore) { bestSafeScore = sc; bestSafe = g; }
                }
                else
                {
                    // 被迫打危险张数时，改按从大到小顶牌（卡死下家！）
                    var fb = s + 0.04 * len;
                    if (fb > strongestFallbackScore) { strongestFallbackScore = fb; strongestFallback = g; }
                }
            }
            if (bestSafe is not null) return bestSafe;
            if (strongestFallback is not null) return strongestFallback;
        }

        // 5) 常规领出打分：优先清多张弱组合（顺子/三带二/连对/钢板），保大牌与逢人配，兼顾队友残牌与下家回避
        Play? best = null;
        var bestScore = double.NegativeInfinity;
        for (var i = 0; i < groups.Count; i++)
        {
            var g = groups[i];
            if (CardRules.Tier(g) > 0) continue;
            var s = view.EvalStrength(g);
            var sc = LeadGroupScore(g, s, view, profile);
            if (rightDanger1 && g.Kind == Kind.Single && s < 0.85) sc -= 0.65;
            if (rightDanger2 && g.Kind == Kind.Pair && s < 0.80) sc -= 0.40;
            if (sc > bestScore) { bestScore = sc; best = g; }
        }
        return best ?? singleNormal!;
    }

    private static double LeadGroupScore(Play g, double strength, in TableView view, AiParameters profile)
    {
        // 分越高越优先领出：先走弱组（-strength），优先清长牌型（+len），早期尽量少消耗逢人配
        var len = g.Cards.Length;
        var score = -strength + (0.045 + 0.02 * profile.TacticsDepth) * len;

        // 顺子/三连对/钢板/三带二在早期非常值得优先出手，防止后期卡手
        if (g.Kind is Kind.Straight or Kind.ThreePairs or Kind.Steel or Kind.FullHouse)
            score += 0.12 * profile.TacticsDepth;

        // 早期领出尽量保护逢人配
        if (view.MyRem > 8 && profile.TacticsDepth >= 0.5)
        {
            var wilds = CountWilds(g.Cards, view.Level);
            if (wilds > 0) score -= 0.22 * wilds;
        }

        // 若对手下家残牌 ≤ 5，避开刚好等于下家张数的组合
        if (view.RightActive && view.RightRem <= 5 && len == view.RightRem)
            score -= 0.30 * profile.TacticsDepth;

        // 若队友残牌 ≤ 5 且下家不会截胡，稍微偏向队友能接的张数
        if (profile.CooperationWeight > 0 && view.PartnerActive && view.PartnerRem <= 5 && len == view.PartnerRem
            && (!view.RightActive || view.RightRem > view.PartnerRem))
            score += 0.16 * profile.CooperationWeight;

        // 队友已是头游（拼双上）：稍微倾向快清多张
        if (view.PartnerIsFirst)
            score += 0.04 * len;

        return score;
    }

    private static Play? FindBestFeed(ReadOnlySpan<Card> hand, IReadOnlyList<Play> groups, int partnerLeft, int level)
    {
        Play? best = null;
        for (var i = 0; i < groups.Count; i++)
        {
            var g = groups[i];
            if (CardRules.Tier(g) > 0 || g.Cards.Length != partnerLeft) continue;
            if (partnerLeft == 1 && g.Kind != Kind.Single) continue;
            if (partnerLeft == 2 && g.Kind != Kind.Pair) continue;
            if (partnerLeft == 3 && g.Kind != Kind.Triple) continue;
            if (partnerLeft == 5 && g.Kind is not (Kind.Straight or Kind.FullHouse)) continue;
            if (CountWilds(g.Cards, level) > 0) continue;
            if (best is null || g.Power < best.Power) best = g;
        }
        if (best is not null) return best;

        // 队友仅剩 1 张且无现成单张时，拆一张最小非配小牌送队友
        if (partnerLeft == 1)
        {
            Card smallest = default;
            var smallestPower = int.MaxValue;
            for (var i = 0; i < hand.Length; i++)
            {
                var c = hand[i];
                if (c.IsWild(level)) continue;
                var p = CardRules.Power(c.Rank, level);
                if (p < smallestPower) { smallestPower = p; smallest = c; }
            }
            if (smallestPower <= 13)
                return Single(smallest, level);
        }
        // 队友仅剩 2 张且无现成对子时，从非炸分组中拆一对最小非配小对（≤10）直接送走队友
        if (partnerLeft == 2)
        {
            Play? smallPair = null;
            for (var i = 0; i < groups.Count; i++)
            {
                var g = groups[i];
                if (CardRules.Tier(g) > 0 || g.Kind is not (Kind.FullHouse or Kind.ThreePairs or Kind.Triple)) continue;
                var cards = g.Cards;
                for (var a = 0; a < cards.Length; a++)
                {
                    if (cards[a].IsWild(level)) continue;
                    var p = CardRules.Power(cards[a].Rank, level);
                    if (p > 10 || (smallPair is not null && p >= smallPair.Power)) continue;
                    for (var b = a + 1; b < cards.Length; b++)
                    {
                        if (!cards[b].IsWild(level) && cards[b].Rank == cards[a].Rank)
                        {
                            smallPair = new Play(Kind.Pair, p, null, [cards[a], cards[b]], "", "");
                            break;
                        }
                    }
                }
            }
            if (smallPair is not null) return smallPair;
        }
        return null;
    }

    private static Play? FollowFast(HandPlan plan, in TableView view, AiParameters profile) =>
        Follow(Array.Empty<Card>(), plan, view, profile, exact: false, default);

    public static Play? Follow(IReadOnlyList<Card> hand, HandPlan plan, in TableView view,
        AiParameters profile, bool exact, CancellationToken token)
    {
        var target = view.Target!;
        var groups = plan.Groups;
        if (groups.Count == 1 && CardRules.Beats(groups[0], target)) return groups[0];

        Play? smallestBeater = null;
        Play? largestBeater = null;
        Play? smallestNonWildBeater = null;
        Play? smallestBomb = null;
        var bombCount = 0;

        for (var i = 0; i < groups.Count; i++)
        {
            var g = groups[i];
            var tier = CardRules.Tier(g);
            if (tier > 0)
            {
                bombCount++;
                if (CardRules.Beats(g, target))
                {
                    if (smallestBomb is null || tier < CardRules.Tier(smallestBomb)
                        || (tier == CardRules.Tier(smallestBomb) && g.Power < smallestBomb.Power))
                        smallestBomb = g;
                }
            }
            else if (CardRules.Beats(g, target))
            {
                if (smallestBeater is null || g.Power < smallestBeater.Power) smallestBeater = g;
                if (largestBeater is null || g.Power > largestBeater.Power) largestBeater = g;
                if (CountWilds(g.Cards, view.Level) == 0 && (smallestNonWildBeater is null || g.Power < smallestNonWildBeater.Power))
                    smallestNonWildBeater = g;
            }
        }

        // 1) 上一手是队友出牌：精细配合（绝不无谓压队友，保护接风，必要时顶牌卡敌或接手收尾）
        if (view.Last is { } mate && mate != view.Seat && !view.IsEnemy(mate))
        {
            // 若我之后无人行动，过牌直接保队友赢圈（队友刚出完则我直接拿接风！）
            if (view.RemainingToAct == 0)
                return null;

            var targetTier = CardRules.Tier(target);
            var targetStr = view.EvalStrength(target);

            // 若队友刚刚出完最后一手，评估是否需要保护接风不被下家敌方偷走
            if (view.PartnerFinished)
            {
                if (targetTier > 0 || targetStr >= 0.70) return null;
                if (profile.CooperationWeight >= 0.7 && largestBeater is not null && view.RightActive && view.RightRem <= 4)
                    return largestBeater;
                return null;
            }

            // 下家敌方即将走完且队友牌偏小 → 顶大牌拦截！
            var next = view.NextActive;
            var nextLeft = view.Remaining[(int)next];
            if (view.IsEnemy(next) && Urgency(nextLeft) >= 0.78 && nextLeft >= target.Cards.Length
                && targetTier == 0 && targetStr < 0.55 && largestBeater is not null)
                return largestBeater;

            // 队友手牌很多而我已进入 2 手收尾（且拿到牌权即可稳出）→ 接手冲头游
            if (profile.CooperationWeight >= 0.7 && targetTier == 0 && targetStr < 0.45
                && view.PartnerRem >= 9 && plan.Turns <= 2 && smallestBeater is not null
                && (plan.Groups.Count == 2 || view.MyRem <= 5))
                return smallestBeater;

            return null;
        }

        // 2) 上一手是敌方出牌：克制且精准地计算紧迫度（避免中局过度恐慌导致滥拆手牌）
        var lastRem = view.Last is { } who ? view.Remaining[(int)who] : 27;
        var urgency = Math.Max(Urgency(lastRem), 0.80 * Urgency(view.EnemyMin));
        if (view.EnemyIsFirst && view.EnemyMin <= 6) urgency = Math.Min(1.0, urgency + 0.20 * profile.TacticsDepth);
        if (target.Cards.Length >= 5 && lastRem <= 6) urgency = Math.Min(1.0, urgency + 0.12 * profile.TacticsDepth);

        var targetStrength = view.EvalStrength(target);
        var needHighBlock = profile.TacticsDepth >= 0.5
            && ((view.RightActive && view.RightRem <= 2 && target.Cards.Length == view.RightRem)
                || (lastRem <= 2 && target.Cards.Length == lastRem));

        // 2a) 优先用拆牌规划中的现成非炸弹压制组
        if (smallestBeater is not null)
        {
            Play pick;
            if (needHighBlock && largestBeater is not null && view.EvalStrength(largestBeater) >= 0.55)
                pick = largestBeater;
            else if (smallestNonWildBeater is not null && urgency < 0.75
                     && view.EvalStrength(smallestNonWildBeater) - view.EvalStrength(smallestBeater) <= 0.16)
                pick = smallestNonWildBeater;
            else
                pick = smallestBeater;

            var pickStrength = view.EvalStrength(pick);
            var isBoss = view.IsBoss(pick);
            var wildPenalty = CountWilds(pick.Cards, view.Level) > 0 && urgency < 0.70 && plan.Turns > 2;

            // 若唯一现成压制组偏大而敌方出小牌且不紧迫，先看拆牌是否有更低代价解法
            if (exact && profile.ExactHandBreaking && pickStrength >= 0.62 && targetStrength < 0.35 && urgency < 0.50)
            {
                var alt = BreakExact(hand, plan, view, profile, urgency, token);
                if (alt is not null && view.EvalStrength(alt) < pickStrength - 0.18)
                    return alt;
            }

            // 记牌确认是绝大顶张：残局/末位防敌拿自由领出/敌方出中大牌时果断抢回牌权
            if (!wildPenalty && isBoss && (plan.Turns <= 4 || view.RemainingToAct == 0 || targetStrength >= 0.30 || urgency >= 0.25))
                return pick;

            // 我是末位防守（过牌即让敌方直接换圈自由领出）或即将收尾（≤4 手）时，积极抢回牌权
            var maxStr = plan.Turns <= 4 ? 0.78 : (view.RemainingToAct == 0 ? 0.68 : 0.58);
            if (!wildPenalty && (pickStrength < maxStr || urgency >= 0.35 || targetStrength >= 0.35
                || plan.Turns <= 3 || target.Cards.Length >= 5 || (view.EnemyIsFirst && view.EnemyMin <= 6)))
                return pick;
            if (wildPenalty && (urgency >= 0.65 || plan.Turns <= 2))
                return pick;
        }
        else if (CardRules.Tier(target) == 0)
        {
            // 2b) 无现成压制组时，权衡拆牌代价
            var broken = exact && profile.ExactHandBreaking
                ? BreakExact(hand, plan, view, profile, urgency, token)
                : BreakQuick(plan, view, urgency, needHighBlock);
            if (broken is not null) return broken;
        }

        // 2c) 炸弹时机决策：积极抢节奏冲头游/双上、拦即将走完或双下、送 1-2 张队友走完
        if (smallestBomb is not null)
        {
            var bombTier = CardRules.Tier(smallestBomb);
            var targetTier = CardRules.Tier(target);
            var remAfterBomb = view.MyRem - smallestBomb.Cards.Length;

            // (1) 收尾锁胜：炸完剩余手数 ≤ 炸弹数，或仅差 1 手小牌即可冲完
            var canCloseOut = plan.Turns <= bombCount
                || (plan.Turns == bombCount + 1 && remAfterBomb <= 5);

            // (2) 敌方即将走完或威胁双下
            var enemyAboutToWin = lastRem <= 3
                || (lastRem <= 5 && (targetStrength >= 0.50 || target.Cards.Length >= 5))
                || (view.EnemyIsFirst && view.EnemyMin <= 6)
                || urgency >= 0.75;

            // (3) 多炸弹在手且敌方打出 5+ 长牌型或大牌压节奏
            var tempoBomb = bombCount >= 2 && view.EnemyMin <= 8
                && (target.Cards.Length >= 5 || targetStrength >= 0.60) && bombTier <= 2;

            // (4) 队友仅剩 1-2 张且下家无法截胡：炸回牌权立刻送队友走完
            var partnerWinAssist = profile.CooperationWeight >= 0.7
                && view.PartnerActive && view.PartnerRem <= 2
                && (!view.RightActive || view.RightRem > 2)
                && bombTier <= 2;

            // (5) 对方出小炸弹时：避免早期用大炸/同花顺/天王炸去硬换，除非紧迫或锁胜
            var overkillPenalty = bombTier >= 3 && targetTier <= 1 && !canCloseOut && lastRem > 3 && !(view.EnemyIsFirst && view.EnemyMin <= 5);

            if ((canCloseOut || enemyAboutToWin || tempoBomb || partnerWinAssist) && !overkillPenalty)
                return smallestBomb;
            if (overkillPenalty && (lastRem <= 2 || (view.EnemyIsFirst && view.EnemyMin <= 3)))
                return smallestBomb;
        }

        return null;
    }

    private static Play? BreakExact(IReadOnlyList<Card> hand, HandPlan plan, in TableView view,
        AiParameters profile, double urgency, CancellationToken token)
    {
        var need = 0.08 - 0.82 * urgency
            - (view.EnemyIsFirst && view.EnemyMin <= 6 ? 0.12 : 0.0)
            - (plan.Turns <= 3 ? 0.10 : 0.0)
            - (view.RemainingToAct == 0 ? 0.06 : 0.0);
        Play? best = null;
        var bestScore = double.NegativeInfinity;
        var target = view.Target!;

        var all = CardRules.LegalPlays(hand, view.Level, target, token)
            .Where(play => CardRules.Tier(play) == 0)
            .OrderBy(play => play.Power)
            .ToArray();
        if (all.Length == 0) return null;

        // 覆盖最小 10 种 + 最大 3 种（顶大牌卡下家），避免只看最小而漏掉好的顶牌
        var evalCount = Math.Min(all.Length, 13);
        var indices = new List<int>(evalCount);
        for (var i = 0; i < Math.Min(10, all.Length); i++) indices.Add(i);
        for (var i = Math.Max(10, all.Length - 3); i < all.Length; i++) indices.Add(i);

        var highBlockBonus = (view.RightActive && view.RightRem <= 2 && target.Cards.Length == view.RightRem) ? 0.25 : 0.0;
        var subBudget = Math.Min(profile.PlannerBudget, HandPlanner.QuickBudget * 2);

        for (var idx = 0; idx < indices.Count; idx++)
        {
            var move = all[indices[idx]];
            var wilds = CountWilds(move.Cards, view.Level);
            if (wilds > 0 && urgency < 0.65) continue;

            var rest = Without(hand, move.Cards);
            var nextPlan = HandPlanner.Plan(rest, view.Level, subBudget,
                profile.AllowTwoWildFlush, profile.ExactWildPairAlloc);
            var gain = nextPlan.Score - plan.Score - 0.18 * wilds;
            if (highBlockBonus > 0) gain += highBlockBonus * view.EvalStrength(move);
            if (gain > bestScore) { bestScore = gain; best = move; }
        }
        return bestScore >= need ? best : null;
    }

    /// <summary>推演内部的零 LINQ 快速拆牌：覆盖单张、对子与三张的紧急拦截。</summary>
    private static Play? BreakQuick(HandPlan plan, in TableView view, double urgency, bool needHighBlock)
    {
        var target = view.Target!;
        if (urgency < 0.42 || target.Kind is not (Kind.Single or Kind.Pair or Kind.Triple)) return null;
        Play? best = null;
        var groups = plan.Groups;
        var level = view.Level;

        for (var i = 0; i < groups.Count; i++)
        {
            var group = groups[i];
            if (CardRules.Tier(group) > 0 || group.Kind == Kind.Single) continue;
            var cards = group.Cards;

            if (target.Kind == Kind.Single)
            {
                for (var j = 0; j < cards.Length; j++)
                {
                    var card = cards[j];
                    if (card.IsWild(level) && urgency < 0.78) continue;
                    var power = CardRules.Power(card.Rank, level);
                    if (power <= target.Power) continue;
                    if (best is null || (needHighBlock ? power > best.Power : power < best.Power))
                        best = Single(card, level);
                }
                continue;
            }

            if (target.Kind == Kind.Pair && cards.Length >= 3)
            {
                // 从三张/三带二/连对/钢板中找一对能压过的非配牌
                for (var j = 0; j < cards.Length; j++)
                {
                    var c1 = cards[j];
                    if (c1.IsWild(level)) continue;
                    var power = CardRules.Power(c1.Rank, level);
                    if (power <= target.Power) continue;
                    if (best is not null && (needHighBlock ? power <= best.Power : power >= best.Power)) continue;
                    for (var k = j + 1; k < cards.Length; k++)
                    {
                        var c2 = cards[k];
                        if (!c2.IsWild(level) && c2.Rank == c1.Rank)
                        {
                            best = new Play(Kind.Pair, power, null, [c1, c2], "", "");
                            break;
                        }
                    }
                }
                continue;
            }

            if (target.Kind == Kind.Triple && cards.Length >= 5 && group.Kind is Kind.FullHouse or Kind.Steel)
            {
                for (var j = 0; j < cards.Length; j++)
                {
                    var c1 = cards[j];
                    if (c1.IsWild(level)) continue;
                    var power = CardRules.Power(c1.Rank, level);
                    if (power <= target.Power) continue;
                    if (best is not null && power >= best.Power) continue;
                    Card c2 = default, c3 = default;
                    var found = 1;
                    for (var k = j + 1; k < cards.Length; k++)
                    {
                        if (!cards[k].IsWild(level) && cards[k].Rank == c1.Rank)
                        {
                            if (found == 1) c2 = cards[k];
                            else if (found == 2) { c3 = cards[k]; found = 3; break; }
                            found++;
                        }
                    }
                    if (found == 3)
                        best = new Play(Kind.Triple, power, null, [c1, c2, c3], "", "");
                }
            }
        }
        return best;
    }

    public static int CountWilds(IReadOnlyList<Card> cards, int level)
    {
        var count = 0;
        for (var i = 0; i < cards.Count; i++)
            if (cards[i].IsWild(level)) count++;
        return count;
    }

    private static Card MinPowerCard(ReadOnlySpan<Card> hand, int level)
    {
        var best = hand[0];
        var bestPower = CardRules.Power(best.Rank, level);
        for (var i = 1; i < hand.Length; i++)
        {
            var p = CardRules.Power(hand[i].Rank, level);
            if (p < bestPower) { bestPower = p; best = hand[i]; }
        }
        return best;
    }

    public static Play Single(Card card, int level) => new(Kind.Single, CardRules.Power(card.Rank, level), null, [card], "", "");

    public static Card[] Without(IReadOnlyList<Card> hand, IReadOnlyList<Card> cards)
    {
        var result = new Card[hand.Count - cards.Count];
        var pos = 0;
        for (var i = 0; i < hand.Count; i++)
        {
            var id = hand[i].Id;
            var remove = false;
            for (var j = 0; j < cards.Count; j++)
            {
                if (cards[j].Id == id) { remove = true; break; }
            }
            if (!remove && pos < result.Length) result[pos++] = hand[i];
        }
        return pos == result.Length ? result : result[..pos];
    }

    public static Card[] ReplaceOne(IReadOnlyList<Card> hand, Card remove, Card add)
    {
        var result = new Card[hand.Count];
        var replaced = false;
        var pos = 0;
        for (var i = 0; i < hand.Count; i++)
        {
            if (!replaced && hand[i].Id == remove.Id) { replaced = true; continue; }
            result[pos++] = hand[i];
        }
        if (pos < result.Length) result[pos++] = add;
        return pos == result.Length ? result : result[..pos];
    }
}
