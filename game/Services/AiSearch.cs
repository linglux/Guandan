using System.Diagnostics;
using Guandan.Models;

namespace Guandan.Services;

/// <summary>
/// 高级 AI：记牌 + 信息集蒙特卡洛。只用自己的手牌和公开信息（出牌历史、贡还牌、剩余张数）
/// 推算未见牌，反复抽样出与公开信息一致的三家手牌，把每个候选出法推演到本副结束，
/// 以本队的升级收益与整场胜负期望选择出法。
/// </summary>
internal static class AiSearch
{
    private const int MaxCandidates = 14;

    private sealed class Candidate(Play? move, HandPlan rest, bool preferred)
    {
        public Play? Move { get; } = move;
        public HandPlan Rest { get; } = rest;
        public bool Preferred { get; } = preferred;
        public double Sum;
        public double SumSquares;
    }

    public static Play? Choose(AiTurn turn, CancellationToken token)
    {
        var hand = turn.Hand;
        var level = turn.Level;
        var target = turn.Target;
        var legal = CardRules.LegalPlays(hand, level, target, token).ToArray();
        if (legal.Length == 0) return null;
        if (legal.FirstOrDefault(move => move.Cards.Length == hand.Length) is { } finish) return finish;

        var plan = HandPlanner.Plan(hand, level);
        var view = new TableView(turn.Seat, level, target, turn.PreviousPlayer, turn.Remaining);
        var baseline = AiTactics.Canonical(AiTactics.Decide(hand, plan, view, exact: true, token), legal, level, target);
        var candidates = Candidates(hand, plan, legal, baseline, target, level, token);
        if (candidates.Count <= 1) return candidates.Count == 0 ? baseline : candidates[0].Move;

        var world = World.Create(turn);
        if (world is null) return baseline;
        var samples = Simulate(world, candidates, turn, token);
        if (samples == 0) return baseline;
        return candidates.MaxBy(candidate => candidate.Sum / samples + (candidate.Preferred ? 0.03 : 0))!.Move;
    }

    private static List<Candidate> Candidates(Card[] hand, HandPlan plan, Play[] legal, Play? baseline, Play? target, int level, CancellationToken token)
    {
        var list = new List<Candidate>();
        var keys = new HashSet<string>();

        void Add(Play? move, bool preferred = false)
        {
            if (list.Count >= MaxCandidates || (move is null && target is null)) return;
            if (move is not null && !CardRules.Beats(move, target)) return;
            var key = move is null ? "pass" : $"{move.Kind}:{move.Power}:{string.Join(",", move.Cards.Select(card => card.Id).Order())}";
            if (!keys.Add(key)) return;
            token.ThrowIfCancellationRequested();
            list.Add(new Candidate(move, RestPlan(move), preferred));
        }

        HandPlan RestPlan(Play? move)
        {
            if (move is null) return plan;
            var ids = move.Cards.Select(card => card.Id).ToHashSet();
            var group = plan.Groups.FirstOrDefault(item => item.Cards.Length == ids.Count && item.Cards.All(card => ids.Contains(card.Id)));
            return group is not null ? plan.Without(group) : HandPlanner.Plan(AiTactics.Without(hand, move.Cards), level);
        }

        Add(baseline, preferred: true);
        if (target is not null) Add(null);
        foreach (var group in plan.Groups)
            if (CardRules.Beats(group, target)) Add(AiTactics.Canonical(group, legal, level, target));

        var normal = legal.Where(play => CardRules.Tier(play) == 0).ToArray();
        if (target is null)
        {
            foreach (var kind in normal.GroupBy(play => play.Kind)) Add(kind.MinBy(play => play.Power));
        }
        else
        {
            var ordered = normal.OrderBy(play => play.Power).ToArray();
            foreach (var play in ordered.Take(2)) Add(play);
            if (ordered.Length > 0) Add(ordered[^1]);
        }
        foreach (var bomb in legal.Where(play => CardRules.Tier(play) > 0).OrderBy(play => CardRules.Tier(play)).ThenBy(play => play.Power).Take(2))
            Add(bomb);
        return list;
    }

    private static int Simulate(World world, List<Candidate> candidates, AiTurn turn, CancellationToken token)
    {
        var budget = turn.Budget;
        var threads = budget.Threads > 0 ? budget.Threads : Math.Clamp(Environment.ProcessorCount - 1, 1, 4);
        var seed = budget.Seed ?? Environment.TickCount;
        var clock = Stopwatch.StartNew();
        var gate = new object();
        var samples = 0;
        var stop = false;

        Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, worker =>
        {
            var random = new Random(unchecked(seed + worker * 7919));
            var values = new double[candidates.Count];
            while (!Volatile.Read(ref stop) && !token.IsCancellationRequested)
            {
                var hands = world.Deal(random);
                var plans = new HandPlan?[4];
                foreach (var seat in Table.Seats)
                    if (seat != turn.Seat && hands[(int)seat].Count > 0)
                        plans[(int)seat] = HandPlanner.Plan(hands[(int)seat], turn.Level, HandPlanner.QuickBudget);
                var root = new DealSim(turn.Level, hands, plans, turn.Seat, turn.Target, turn.PreviousPlayer, turn.Passes, world.Finished);
                for (var i = 0; i < candidates.Count && !token.IsCancellationRequested; i++)
                {
                    var sim = root.Clone();
                    sim.Play(candidates[i].Move, candidates[i].Rest);
                    values[i] = world.Outcome(sim.Run());
                }
                if (token.IsCancellationRequested) break;
                lock (gate)
                {
                    if (stop) break;
                    for (var i = 0; i < candidates.Count; i++)
                    {
                        candidates[i].Sum += values[i];
                        candidates[i].SumSquares += values[i] * values[i];
                    }
                    samples++;
                    if (samples >= budget.MaxSamples || clock.ElapsedMilliseconds >= budget.ThinkMilliseconds || Settled(candidates, samples))
                        stop = true;
                }
            }
        });
        token.ThrowIfCancellationRequested();
        return samples;
    }

    /// <summary>领先者的优势已远超抽样误差时提前结束思考。</summary>
    private static bool Settled(List<Candidate> candidates, int samples)
    {
        if (samples < 48) return false;
        double best = double.NegativeInfinity, second = double.NegativeInfinity, bestVar = 0, secondVar = 0;
        foreach (var candidate in candidates)
        {
            var mean = candidate.Sum / samples;
            var variance = Math.Max(0, candidate.SumSquares / samples - mean * mean);
            if (mean > best) { second = best; secondVar = bestVar; best = mean; bestVar = variance; }
            else if (mean > second) { second = mean; secondVar = variance; }
        }
        return best - second > 3 * Math.Sqrt((bestVar + secondVar) / samples);
    }

    /// <summary>从当前座位视角可推知的信息：未见牌池、已公开去向的贡还牌、各家张数与比赛形势。</summary>
    private sealed class World
    {
        private readonly AiTurn _turn;
        private readonly Card[] _pool;
        private readonly List<Card>[] _known;
        public IReadOnlyList<Seat> Finished { get; }

        private World(AiTurn turn, Card[] pool, List<Card>[] known, IReadOnlyList<Seat> finished)
        {
            _turn = turn;
            _pool = pool;
            _known = known;
            Finished = finished;
        }

        public static World? Create(AiTurn turn)
        {
            var own = turn.Hand.Select(card => card.Id).ToHashSet();
            var played = turn.History.Where(record => record.Play is not null).SelectMany(record => record.Play!.Cards).Select(card => card.Id).ToHashSet();
            var unseen = CardRules.FullDeck().Where(card => !own.Contains(card.Id) && !played.Contains(card.Id)).ToList();
            var others = Table.Seats.Where(seat => seat != turn.Seat).ToArray();
            if (turn.Remaining[(int)turn.Seat] != turn.Hand.Length || others.Sum(seat => turn.Remaining[(int)seat]) != unseen.Count) return null;

            // 贡还牌在牌桌上公开：收贡者仍持有贡牌、进贡者仍持有还牌，除非之后已经打出。
            var known = Table.Seats.Select(_ => new List<Card>()).ToArray();
            var free = unseen.Select(card => card.Id).ToHashSet();
            foreach (var exchange in turn.Exchanges)
            {
                if (exchange.Receiver != turn.Seat && free.Remove(exchange.Gift.Id)) known[(int)exchange.Receiver].Add(exchange.Gift);
                if (exchange.Returned is { } returned && exchange.Giver != turn.Seat && free.Remove(returned.Id)) known[(int)exchange.Giver].Add(returned);
            }
            if (others.Any(seat => known[(int)seat].Count > turn.Remaining[(int)seat]))
            {
                foreach (var list in known) list.Clear();
                free = unseen.Select(card => card.Id).ToHashSet();
            }

            var finished = turn.Finished.Count == turn.Remaining.Count(count => count == 0)
                ? turn.Finished
                : Table.Seats.Where(seat => turn.Remaining[(int)seat] == 0).ToArray();
            return new World(turn, unseen.Where(card => free.Contains(card.Id)).ToArray(), known, finished);
        }

        public List<Card>[] Deal(Random random)
        {
            var pool = (Card[])_pool.Clone();
            random.Shuffle(pool.AsSpan());
            var next = 0;
            var hands = new List<Card>[4];
            foreach (var seat in Table.Seats)
            {
                if (seat == _turn.Seat) { hands[(int)seat] = [.. _turn.Hand]; continue; }
                var hand = new List<Card>(_known[(int)seat]);
                var need = _turn.Remaining[(int)seat] - hand.Count;
                for (var i = 0; i < need; i++) hand.Add(pool[next++]);
                hands[(int)seat] = hand;
            }
            return hands;
        }

        /// <summary>本副结果对本队的价值：升级数、名次带来的贡牌优势，以及是否直接赢下或输掉整场。</summary>
        public double Outcome(IReadOnlyList<Seat> order)
        {
            var first = order[0];
            var team = Table.Team(first);
            var steps = order.Count - IndexOf(order, Table.Partner(first));
            var before = _turn.Levels[team];
            var overA = _turn.LevelTeam == team && _turn.Level == 14 && steps >= 2;
            var value = overA ? 8 : 1 + (Math.Min(14, before + steps) - before) + 0.25 * steps;
            return team == Table.Team(_turn.Seat) ? value : -value;
        }

        private static int IndexOf(IReadOnlyList<Seat> order, Seat seat)
        {
            for (var i = 0; i < order.Count; i++) if (order[i] == seat) return i;
            return order.Count - 1;
        }
    }
}

/// <summary>与 MatchSession 相同的出牌、过牌、换圈与接风规则的轻量推演器。</summary>
internal sealed class DealSim
{
    private readonly int _level;
    private readonly List<Card>[] _hands;
    private readonly HandPlan?[] _plans;
    private readonly List<Seat> _finished;
    private Seat _current;
    private Play? _target;
    private Seat? _last;
    private int _passes;
    private bool _over;

    public DealSim(int level, List<Card>[] hands, HandPlan?[] plans, Seat current, Play? target, Seat? last, int passes, IEnumerable<Seat> finished)
    {
        _level = level;
        _hands = hands;
        _plans = plans;
        _current = current;
        _target = target;
        _last = last;
        _passes = passes;
        _finished = [.. finished];
    }

    public DealSim Clone() =>
        new(_level, _hands.Select(hand => new List<Card>(hand)).ToArray(), (HandPlan?[])_plans.Clone(), _current, _target, _last, _passes, _finished);

    /// <summary>当前座位打出指定牌（null 为过牌），并使用调用方给出的剩余拆牌方案。</summary>
    public void Play(Play? move, HandPlan rest)
    {
        _plans[(int)_current] = rest;
        Apply(move);
    }

    public IReadOnlyList<Seat> Run(int maxSteps = 900)
    {
        var remaining = new int[4];
        for (var step = 0; step < maxSteps && !_over; step++)
        {
            var seat = _current;
            var hand = _hands[(int)seat];
            var plan = _plans[(int)seat];
            if (plan is null || plan.Groups.Count == 0) plan = _plans[(int)seat] = HandPlanner.Plan(hand, _level, HandPlanner.QuickBudget);
            for (var i = 0; i < remaining.Length; i++) remaining[i] = _hands[i].Count;
            var view = new TableView(seat, _level, _target, _last, remaining);
            var move = AiTactics.Decide(hand, plan, view, exact: false);
            if (move is null && _target is null) move = AiTactics.Single(hand[0], _level);
            _plans[(int)seat] = move is not null && plan.Groups.Contains(move) ? plan.Without(move) : move is null ? plan : null;
            Apply(move);
        }
        return [.. _finished, .. Table.Seats.Where(seat => !_finished.Contains(seat))];
    }

    private void Apply(Play? move)
    {
        var seat = _current;
        if (move is not null)
        {
            var hand = _hands[(int)seat];
            foreach (var card in move.Cards) hand.Remove(card);
            _target = move;
            _last = seat;
            _passes = 0;
            if (hand.Count == 0)
            {
                _finished.Add(seat);
                if ((_finished.Count == 2 && Table.Team(_finished[0]) == Table.Team(_finished[1])) || _finished.Count == 3)
                {
                    _over = true;
                    return;
                }
            }
            _current = NextActive(seat);
            return;
        }

        if (_last is not { } last) { _current = NextActive(seat); return; }
        var lastActive = _hands[(int)last].Count != 0;
        var required = 4 - _finished.Count - (lastActive ? 1 : 0);
        if (++_passes < required)
        {
            _current = NextActive(seat);
            return;
        }
        var partner = Table.Partner(last);
        _current = lastActive ? last : _hands[(int)partner].Count != 0 ? partner : NextActive(last);
        _target = null;
        _last = null;
        _passes = 0;
    }

    private Seat NextActive(Seat after)
    {
        var next = after;
        for (var i = 0; i < 4; i++)
        {
            next = Table.Next(next);
            if (_hands[(int)next].Count != 0) return next;
        }
        return next;
    }
}
