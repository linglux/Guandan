using Guandan.Models;

namespace Guandan.Services;

/// <summary>一手牌的拆分方案：每个分组都是可直接打出的合法牌型。</summary>
public sealed class HandPlan(IReadOnlyList<Play> groups, double score)
{
    public IReadOnlyList<Play> Groups { get; } = groups;
    /// <summary>越高越好：非炸弹分组按「需要一手牌」计负分，炸弹按控牌力计正分。</summary>
    public double Score { get; } = score;
    /// <summary>不计炸弹时还需要出几手牌。</summary>
    public int Turns { get; } = groups.Count(group => CardRules.Tier(group) == 0);
    public int BombCount => Groups.Count - Turns;

    public HandPlan Without(Play group)
    {
        var rest = new List<Play>(Groups.Count);
        var removed = false;
        foreach (var item in Groups)
            if (!removed && ReferenceEquals(item, group)) removed = true;
            else rest.Add(item);
        return new HandPlan(rest, Score - HandPlanner.Contribution(group));
    }
}

/// <summary>
/// 掼蛋拆牌规划：枚举顺子、三连对、钢板与同花顺的取舍，余牌按点数自然成组，
/// 逢人配贪心补到收益最大的点数，三张再配最弱的对子组成三带二。
/// </summary>
public static class HandPlanner
{
    public const int FullBudget = 2400;
    public const int QuickBudget = 320;
    private const int MaxRuns = 3;

    private readonly record struct Shape(Kind Kind, int Start, int Width, int Copies)
    {
        public int Top => Start + Width - 1;
        public int Size => Width * Copies;
        public int RankAt(int index) => Start + index == 1 ? 14 : Start + index;
    }

    private sealed record Flush(Suit Suit, int Top, Card[] Naturals, int Missing);

    private static readonly Shape[] Shapes = BuildShapes();
    private static readonly Suit[] FlushSuits = [Suit.Clubs, Suit.Diamonds, Suit.Spades, Suit.Hearts];

    public static HandPlan Plan(IReadOnlyList<Card> cards, int level, int budget = FullBudget) =>
        cards.Count == 0 ? new HandPlan([], 0) : new Search(cards, level, budget).Run();

    /// <summary>这一组牌在一圈中最终拿到牌权的大致概率（0–1）。炸弹视为 1。</summary>
    public static double Strength(Play play) => CardRules.Tier(play) > 0 ? 1 : Strength(play.Kind, play.Power);

    public static double Strength(Kind kind, int power) => kind switch
    {
        Kind.Single => power <= 14 ? Math.Max(0, power - 6) / 8.0 * 0.4 : power == 15 ? 0.55 : power == 16 ? 0.72 : 0.88,
        Kind.Pair => power <= 14 ? Math.Max(0, power - 5) / 9.0 * 0.5 : power == 15 ? 0.66 : power == 16 ? 0.85 : 0.95,
        Kind.Triple or Kind.FullHouse => power <= 14 ? Math.Max(0, power - 4) / 10.0 * 0.6 : 0.78,
        Kind.Straight => Math.Max(0, power - 5) / 9.0 * 0.6,
        Kind.ThreePairs => Math.Max(0, power - 4) / 10.0 * 0.65,
        Kind.Steel => Math.Max(0, power - 3) / 11.0 * 0.7,
        _ => 1
    };

    /// <summary>炸弹的控牌价值；张数越多、档位越高价值越大。</summary>
    public static double BombValue(Kind kind, int power, int length) => kind switch
    {
        Kind.JokerBomb => 2.0,
        Kind.StraightFlush => 0.95 + (power - 5) / 90.0,
        _ => length switch { 4 => 0.55, 5 => 0.75, 6 => 1.05, 7 => 1.25, 8 => 1.45, 9 => 1.6, _ => 1.75 } + (power - 2) / 100.0
    };

    public static double Contribution(Play play) =>
        CardRules.Tier(play) > 0 ? BombValue(play.Kind, play.Power, play.Cards.Length) : Strength(play) - 1;

    private static Shape[] BuildShapes()
    {
        var shapes = new List<Shape>();
        foreach (var (kind, width, copies) in new[] { (Kind.Straight, 5, 1), (Kind.ThreePairs, 3, 2), (Kind.Steel, 2, 3) })
            for (var start = 1; start + width - 1 <= 14; start++)
                shapes.Add(new Shape(kind, start, width, copies));
        return shapes.ToArray();
    }

    private static Play Make(Kind kind, int power, Suit? suit, IEnumerable<Card> cards) =>
        new(kind, power, suit, cards.ToArray(), "", "");

    private sealed class Search
    {
        private readonly int _level;
        private readonly int _budget;
        private readonly List<Card>[] _byRank = new List<Card>[15];
        private readonly List<Card> _wilds = [];
        private readonly List<Card> _small = [];
        private readonly List<Card> _big = [];
        private readonly int[] _counts = new int[15];
        private readonly int[] _alloc = new int[15];
        private readonly int[] _bestAlloc = new int[15];
        private readonly int[][] _taken = [new int[5], new int[5], new int[5]];
        private readonly List<int> _runs = [];
        private readonly List<Flush> _flushes = [];
        private readonly double _jokerScore;
        private int _wildsLeft;
        private int _nodes;
        private int _limit;
        private double _runScore;
        private double _flushScore;
        private int _flushChoice = -1;
        private double _bestScore = double.NegativeInfinity;
        private int[] _bestRuns = [];
        private int _bestFlush = -1;

        public Search(IReadOnlyList<Card> cards, int level, int budget)
        {
            _level = level;
            _budget = budget;
            for (var rank = 0; rank < _byRank.Length; rank++) _byRank[rank] = [];
            foreach (var card in cards)
            {
                if (card.IsWild(level)) _wilds.Add(card);
                else if (card.Rank == 15) _small.Add(card);
                else if (card.Rank == 16) _big.Add(card);
                else _byRank[card.Rank].Add(card);
            }
            for (var rank = 2; rank <= 14; rank++) _counts[rank] = _byRank[rank].Count;
            _wildsLeft = _wilds.Count;
            _jokerScore = _small.Count == 2 && _big.Count == 2
                ? BombValue(Kind.JokerBomb, 17, 4)
                : Loose(_small.Count, 16) + Loose(_big.Count, 17);
        }

        private static double Loose(int count, int power) => count switch
        {
            0 => 0, 1 => Strength(Kind.Single, power) - 1, _ => Strength(Kind.Pair, power) - 1
        };

        public HandPlan Run()
        {
            FindFlushes();
            var share = Math.Max(120, _budget / (1 + _flushes.Count));
            Explore(share);
            for (var i = 0; i < _flushes.Count; i++)
            {
                var flush = _flushes[i];
                foreach (var card in flush.Naturals) { _byRank[card.Rank].Remove(card); _counts[card.Rank]--; }
                _wildsLeft -= flush.Missing;
                _flushChoice = i;
                _flushScore = BombValue(Kind.StraightFlush, flush.Top, 5);
                Explore(share);
                foreach (var card in flush.Naturals) { _byRank[card.Rank].Add(card); _counts[card.Rank]++; }
                _wildsLeft += flush.Missing;
            }
            _flushChoice = -1;
            _flushScore = 0;
            return Materialize();
        }

        private void FindFlushes()
        {
            var maxMissing = Math.Min(1, _wilds.Count);
            foreach (var suit in FlushSuits)
                for (var start = 1; start <= 10; start++)
                {
                    var naturals = new List<Card>(5);
                    var missing = 0;
                    for (var k = 0; k < 5 && missing <= maxMissing; k++)
                    {
                        var rank = start + k == 1 ? 14 : start + k;
                        var index = _byRank[rank].FindIndex(card => card.Suit == suit);
                        if (index < 0) missing++;
                        else naturals.Add(_byRank[rank][index]);
                    }
                    if (missing <= maxMissing) _flushes.Add(new Flush(suit, start + 4, naturals.ToArray(), missing));
                }
            var keep = _budget >= FullBudget ? 4 : 2;
            var chosen = _flushes.OrderBy(flush => flush.Missing).ThenByDescending(flush => flush.Top).Take(keep).ToList();
            _flushes.Clear();
            _flushes.AddRange(chosen);
        }

        private void Explore(int limit)
        {
            _nodes = 0;
            _limit = limit;
            Dfs(0, 0);
        }

        private void Dfs(int from, int depth)
        {
            _nodes++;
            Evaluate();
            if (depth == MaxRuns) return;
            var taken = _taken[depth];
            for (var i = from; i < Shapes.Length && _nodes < _limit; i++)
            {
                var shape = Shapes[i];
                var deficit = 0;
                for (var k = 0; k < shape.Width; k++)
                {
                    var have = _counts[shape.RankAt(k)];
                    if (have < shape.Copies) deficit += shape.Copies - have;
                }
                if (deficit > _wildsLeft) continue;
                for (var k = 0; k < shape.Width; k++)
                {
                    var rank = shape.RankAt(k);
                    taken[k] = Math.Min(_counts[rank], shape.Copies);
                    _counts[rank] -= taken[k];
                }
                var gain = Strength(shape.Kind, shape.Top) - 1;
                _wildsLeft -= deficit;
                _runScore += gain;
                _runs.Add(i);
                Dfs(i, depth + 1);
                _runs.RemoveAt(_runs.Count - 1);
                _runScore -= gain;
                _wildsLeft += deficit;
                for (var k = 0; k < shape.Width; k++) _counts[shape.RankAt(k)] += taken[k];
            }
        }

        private void Evaluate()
        {
            Array.Clear(_alloc);
            var score = GroupScore();
            for (var wild = 0; wild < _wildsLeft; wild++)
            {
                var bestRank = _level;
                var best = double.NegativeInfinity;
                for (var rank = 2; rank <= 14; rank++)
                {
                    if (_counts[rank] + _alloc[rank] == 0 && rank != _level) continue;
                    _alloc[rank]++;
                    var value = GroupScore();
                    _alloc[rank]--;
                    if (value > best) { best = value; bestRank = rank; }
                }
                _alloc[bestRank]++;
                score = best;
            }
            score += _runScore + _flushScore + _jokerScore;
            if (score <= _bestScore) return;
            _bestScore = score;
            _bestRuns = _runs.ToArray();
            _bestFlush = _flushChoice;
            Array.Copy(_alloc, _bestAlloc, _alloc.Length);
        }

        private double GroupScore()
        {
            double score = 0;
            Span<int> pairs = stackalloc int[13];
            int triples = 0, pairCount = 0;
            for (var rank = 2; rank <= 14; rank++)
            {
                var count = _counts[rank] + _alloc[rank];
                if (count == 0) continue;
                var power = CardRules.Power(rank, _level);
                switch (count)
                {
                    case 1: score += Strength(Kind.Single, power) - 1; break;
                    case 2: score += Strength(Kind.Pair, power) - 1; pairs[pairCount++] = power; break;
                    case 3: score += Strength(Kind.Triple, power) - 1; triples++; break;
                    default: score += BombValue(Kind.Bomb, power, count); break;
                }
            }
            if (triples > 0 && pairCount > 0)
            {
                var weak = pairs[..pairCount];
                weak.Sort();
                for (var i = 0; i < Math.Min(triples, pairCount) && weak[i] <= 13; i++)
                    score += 1 - Strength(Kind.Pair, weak[i]);
            }
            return score;
        }

        private HandPlan Materialize()
        {
            var pools = _byRank.Select(cards => new List<Card>(cards)).ToArray();
            var wilds = new Queue<Card>(_wilds);
            var groups = new List<Play>();
            if (_bestFlush >= 0)
            {
                var flush = _flushes[_bestFlush];
                var cards = new List<Card>(flush.Naturals);
                foreach (var card in flush.Naturals) pools[card.Rank].Remove(card);
                for (var i = 0; i < flush.Missing && wilds.Count > 0; i++) cards.Add(wilds.Dequeue());
                groups.Add(Make(Kind.StraightFlush, flush.Top, flush.Suit, cards));
            }
            foreach (var index in _bestRuns)
            {
                var shape = Shapes[index];
                var cards = new List<Card>(shape.Size);
                var usedWild = false;
                for (var k = 0; k < shape.Width; k++)
                {
                    var pool = pools[shape.RankAt(k)];
                    for (var copy = 0; copy < shape.Copies; copy++)
                    {
                        if (pool.Count > 0) { cards.Add(pool[^1]); pool.RemoveAt(pool.Count - 1); }
                        else if (wilds.Count > 0) { cards.Add(wilds.Dequeue()); usedWild = true; }
                    }
                }
                var kind = shape.Kind;
                Suit? suit = null;
                if (kind == Kind.Straight && !usedWild && cards.All(card => card.Suit == cards[0].Suit))
                {
                    kind = Kind.StraightFlush;
                    suit = cards[0].Suit;
                }
                groups.Add(Make(kind, shape.Top, suit, cards));
            }

            var triples = new List<Play>();
            var pairs = new List<Play>();
            for (var rank = 2; rank <= 14; rank++)
            {
                var cards = new List<Card>(pools[rank]);
                for (var i = 0; i < _bestAlloc[rank] && wilds.Count > 0; i++) cards.Add(wilds.Dequeue());
                if (cards.Count == 0) continue;
                var kind = cards.Count switch { 1 => Kind.Single, 2 => Kind.Pair, 3 => Kind.Triple, _ => Kind.Bomb };
                var group = Make(kind, CardRules.Power(rank, _level), null, cards);
                if (kind == Kind.Triple) triples.Add(group);
                else if (kind == Kind.Pair) pairs.Add(group);
                else groups.Add(group);
            }
            while (wilds.Count > 0) groups.Add(Make(Kind.Single, CardRules.Power(_level, _level), null, [wilds.Dequeue()]));

            pairs.Sort((a, b) => a.Power.CompareTo(b.Power));
            triples.Sort((a, b) => a.Power.CompareTo(b.Power));
            var next = 0;
            foreach (var triple in triples)
            {
                if (next < pairs.Count && pairs[next].Power <= 13)
                    groups.Add(Make(Kind.FullHouse, triple.Power, null, [.. triple.Cards, .. pairs[next++].Cards]));
                else groups.Add(triple);
            }
            for (; next < pairs.Count; next++) groups.Add(pairs[next]);

            if (_small.Count == 2 && _big.Count == 2) groups.Add(Make(Kind.JokerBomb, 17, null, [.. _small, .. _big]));
            else
            {
                AddLoose(groups, _small, 16);
                AddLoose(groups, _big, 17);
            }
            return new HandPlan(groups, _bestScore);
        }

        private static void AddLoose(List<Play> groups, List<Card> jokers, int power)
        {
            if (jokers.Count == 0) return;
            groups.Add(Make(jokers.Count == 1 ? Kind.Single : Kind.Pair, power, null, jokers));
        }
    }
}
