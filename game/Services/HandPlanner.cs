using System.Numerics;
using Guandan.Models;

namespace Guandan.Services;

/// <summary>可复用的记牌缓冲区（每线程一份，实现推演内部零堆分配 O(1) 顶张与炸弹威胁查询）。</summary>
internal sealed class CardCountBuffer
{
    public readonly int[] UnseenNatural = new int[17];
    public readonly bool[] BossSingle = new bool[18];
    public readonly bool[] BossPair = new bool[18];
    public readonly bool[] BossTriple = new bool[18];
    public readonly bool[] BossStraight = new bool[15];
    public readonly bool[] BossThreePairs = new bool[15];
    public readonly bool[] BossSteel = new bool[15];
    public readonly int[] PowerToRank = new int[18];
}

/// <summary>从当前座位视角统计的未见牌信息（严格基于自己手牌与公开已出牌，O(1) 查表）。</summary>
internal readonly struct CardCountView
{
    public readonly int Level;
    public readonly CardCountBuffer Buf;
    public readonly int UnseenWilds;
    public readonly int TotalUnseen;
    public readonly int LiveBombRanks;
    public readonly bool JokerBombLive;
    public readonly bool AnyStraightPossible;
    public readonly bool HasRunTables;

    private CardCountView(int level, CardCountBuffer buf, int unseenWilds, bool computeRuns)
    {
        Level = level;
        Buf = buf;
        UnseenWilds = unseenWilds;
        HasRunTables = computeRuns;

        var nat = buf.UnseenNatural;
        var p2r = buf.PowerToRank;
        Array.Clear(p2r);
        for (var r = 2; r <= 16; r++) p2r[CardRules.Power(r, level)] = r;

        var total = unseenWilds;
        var bombRanks = 0;
        for (var r = 2; r <= 14; r++)
        {
            var c = nat[r];
            total += c;
            if (c + unseenWilds >= 4) bombRanks++;
        }
        total += nat[15] + nat[16];
        TotalUnseen = total;
        LiveBombRanks = bombRanks;
        JokerBombLive = nat[15] == 2 && nat[16] == 2;

        // 一次倒序扫描（16 步）计算单张、对子、三张的绝对顶张表
        int higherSingles = 0, higherPairs = 0, higherTriples = 0;
        for (var power = 17; power >= 2; power--)
        {
            var rank = p2r[power];
            if (rank == 0) continue;

            buf.BossSingle[power] = higherSingles == 0;
            buf.BossPair[power] = higherPairs == 0;
            buf.BossTriple[power] = higherTriples == 0;

            var countNat = nat[rank];
            higherSingles += countNat + (rank == level ? unseenWilds : 0);
            var multiAvail = rank >= 15 ? countNat : countNat + unseenWilds;
            if (multiAvail >= 2) higherPairs++;
            if (multiAvail >= 3) higherTriples++;
        }

        if (!computeRuns)
        {
            AnyStraightPossible = TotalUnseen >= 5;
            return;
        }

        int higherStr = 0, higher3P = 0, higherSteel = 0;
        var anyStr = false;
        for (var top = 14; top >= 5; top--)
        {
            buf.BossStraight[top] = higherStr == 0;
            if (CanFormRun(nat, unseenWilds, top - 4, 5, 1)) { higherStr++; anyStr = true; }
        }
        AnyStraightPossible = anyStr;

        for (var top = 14; top >= 3; top--)
        {
            buf.BossThreePairs[top] = higher3P == 0;
            if (CanFormRun(nat, unseenWilds, top - 2, 3, 2)) higher3P++;
        }

        for (var top = 14; top >= 2; top--)
        {
            buf.BossSteel[top] = higherSteel == 0;
            if (CanFormRun(nat, unseenWilds, top - 1, 2, 3)) higherSteel++;
        }
    }

    private static bool CanFormRun(int[] nat, int wilds, int start, int width, int copies)
    {
        var deficit = 0;
        for (var k = 0; k < width; k++)
        {
            var r = start + k == 1 ? 14 : start + k;
            var have = nat[r];
            if (have < copies)
            {
                deficit += copies - have;
                if (deficit > wilds) return false;
            }
        }
        return true;
    }

    public static CardCountView FromTurn(AiTurn turn)
    {
        var buf = new CardCountBuffer();
        var nat = buf.UnseenNatural;
        for (var r = 2; r <= 14; r++) nat[r] = r == turn.Level ? 6 : 8;
        nat[15] = 2;
        nat[16] = 2;
        var wilds = 2;

        for (var i = 0; i < turn.Hand.Length; i++)
        {
            var card = turn.Hand[i];
            if (card.IsWild(turn.Level)) wilds--;
            else nat[card.Rank]--;
        }
        for (var i = 0; i < turn.History.Count; i++)
        {
            if (turn.History[i].Play is not { } play) continue;
            for (var j = 0; j < play.Cards.Length; j++)
            {
                var card = play.Cards[j];
                if (card.IsWild(turn.Level)) wilds--;
                else nat[card.Rank]--;
            }
        }
        for (var r = 2; r <= 16; r++) if (nat[r] < 0) nat[r] = 0;
        if (wilds < 0) wilds = 0;
        return new CardCountView(turn.Level, buf, wilds, computeRuns: true);
    }

    /// <summary>推演内部零分配快速记牌（仅计算单/对/三顶张与炸弹威胁，约 25ns）。</summary>
    public static CardCountView FromPlayedFast(ReadOnlySpan<Card> ownHand, int[] playedNatural, int playedWilds, int level, CardCountBuffer buf)
    {
        var nat = buf.UnseenNatural;
        for (var r = 2; r <= 14; r++) nat[r] = (r == level ? 6 : 8) - playedNatural[r];
        nat[15] = 2 - playedNatural[15];
        nat[16] = 2 - playedNatural[16];
        var wilds = 2 - playedWilds;
        for (var i = 0; i < ownHand.Length; i++)
        {
            var card = ownHand[i];
            if (card.IsWild(level)) wilds--;
            else nat[card.Rank]--;
        }
        for (var r = 2; r <= 16; r++) if (nat[r] < 0) nat[r] = 0;
        if (wilds < 0) wilds = 0;
        return new CardCountView(level, buf, wilds, computeRuns: false);
    }

    /// <summary>普通牌型是否已无任何更大同型非炸弹牌可压（绝对顶张）。</summary>
    public bool IsBoss(Play play)
    {
        if (CardRules.Tier(play) > 0) return IsBombUnbeatable(play);
        var p = play.Power;
        return play.Kind switch
        {
            Kind.Single => (uint)p < 18u && Buf.BossSingle[p],
            Kind.Pair => (uint)p < 18u && Buf.BossPair[p],
            Kind.Triple or Kind.FullHouse => (uint)p < 18u && Buf.BossTriple[p],
            Kind.Straight => HasRunTables ? (uint)p < 15u && Buf.BossStraight[p] : p == 14,
            Kind.ThreePairs => HasRunTables ? (uint)p < 15u && Buf.BossThreePairs[p] : p == 14,
            Kind.Steel => HasRunTables ? (uint)p < 15u && Buf.BossSteel[p] : p == 14,
            _ => false
        };
    }

    /// <summary>炸弹是否已不可能被场外任何更大炸弹压制。</summary>
    public bool IsBombUnbeatable(Play bomb)
    {
        if (bomb.Kind == Kind.JokerBomb) return true;
        if (JokerBombLive) return false;
        var tier = CardRules.Tier(bomb);
        var nat = Buf.UnseenNatural;
        var minHigherBombLen = bomb.Kind == Kind.StraightFlush ? 6 : bomb.Cards.Length + 1;
        for (var r = 2; r <= 14; r++)
        {
            var avail = nat[r] + UnseenWilds;
            if (avail >= minHigherBombLen) return false;
            if (bomb.Kind == Kind.Bomb && avail >= bomb.Cards.Length && CardRules.Power(r, Level) > bomb.Power)
                return false;
        }
        if (tier < 3 && AnyStraightPossible) return false;
        if (bomb.Kind == Kind.StraightFlush && (!HasRunTables || !Buf.BossStraight[bomb.Power])) return false;
        return true;
    }

    public bool CanEnemyHaveBomb(int enemyMaxCards)
    {
        if (enemyMaxCards < 4) return false;
        if (JokerBombLive || LiveBombRanks > 0) return true;
        return enemyMaxCards >= 5 && AnyStraightPossible;
    }
}

/// <summary>一手牌的拆分方案：每个分组都是可直接打出的合法牌型。</summary>
public sealed class HandPlan(IReadOnlyList<Play> groups, double score)
{
    public IReadOnlyList<Play> Groups { get; } = groups;
    /// <summary>越高越好：非炸弹分组按「需要一手牌」计负分，炸弹按控牌力计正分。</summary>
    public double Score { get; } = score;
    /// <summary>不计炸弹时还需要出几手牌。</summary>
    public int Turns { get; } = CountNormal(groups);
    public int BombCount => Groups.Count - Turns;

    private static int CountNormal(IReadOnlyList<Play> groups)
    {
        var turns = 0;
        for (var i = 0; i < groups.Count; i++)
            if (CardRules.Tier(groups[i]) == 0) turns++;
        return turns;
    }

    public HandPlan Without(Play group)
    {
        var rest = new List<Play>(Groups.Count);
        var removed = false;
        for (var i = 0; i < Groups.Count; i++)
        {
            var item = Groups[i];
            if (!removed && ReferenceEquals(item, group)) removed = true;
            else rest.Add(item);
        }
        return new HandPlan(rest, Score - HandPlanner.Contribution(group));
    }
}

/// <summary>
/// 掼蛋高速拆牌规划：使用每线程复用的零分配工作区与位掩码剪枝枚举顺子、三连对、钢板与同花顺（含双配同花顺），
/// 余牌按点数自然成组，逢人配支持双配协同枚举（可把对子/三张直接升级成炸弹），三张配最弱对子组成三带二。
/// </summary>
public static class HandPlanner
{
    public const int FullBudget = 2400;
    public const int QuickBudget = 320;
    private const int MaxRuns = 3;

    private readonly struct Shape
    {
        public readonly Kind Kind;
        public readonly int Start;
        public readonly int Width;
        public readonly int Copies;
        public readonly int Top;
        public readonly int Size;
        public readonly uint Mask;
        public readonly int R0, R1, R2, R3, R4;

        public Shape(Kind kind, int start, int width, int copies)
        {
            Kind = kind;
            Start = start;
            Width = width;
            Copies = copies;
            Top = start + width - 1;
            Size = width * copies;
            uint mask = 0;
            R0 = RankAt(start, 0);
            R1 = RankAt(start, 1);
            R2 = width > 2 ? RankAt(start, 2) : 0;
            R3 = width > 3 ? RankAt(start, 3) : 0;
            R4 = width > 4 ? RankAt(start, 4) : 0;
            for (var k = 0; k < width; k++) mask |= 1u << RankAt(start, k);
            Mask = mask;
        }

        private static int RankAt(int start, int index) => start + index == 1 ? 14 : start + index;
        public int RankOf(int index) => index switch { 0 => R0, 1 => R1, 2 => R2, 3 => R3, _ => R4 };
    }

    private sealed record Flush(Suit Suit, int Top, Card[] Naturals, int Missing);

    private static readonly Shape[] Shapes = BuildShapes();
    private static readonly Suit[] FlushSuits = [Suit.Clubs, Suit.Diamonds, Suit.Spades, Suit.Hearts];

    [ThreadStatic]
    private static SearchWorkspace? _workspace;

    private static SearchWorkspace GetWorkspace() => _workspace ??= new SearchWorkspace();

    public static HandPlan Plan(IReadOnlyList<Card> cards, int level, int budget = FullBudget) =>
        cards.Count == 0 ? new HandPlan([], 0) : GetWorkspace().Run(cards, level, budget, allowTwoWildFlush: true, exactWildPair: true);

    internal static HandPlan Plan(IReadOnlyList<Card> cards, int level, int budget,
        bool allowTwoWildFlush, bool exactWildPair) =>
        cards.Count == 0 ? new HandPlan([], 0) : GetWorkspace().Run(cards, level, budget, allowTwoWildFlush, exactWildPair);

    internal static HandPlan PlanSpan(ReadOnlySpan<Card> cards, int level, int budget,
        bool allowTwoWildFlush, bool exactWildPair) =>
        cards.Length == 0 ? new HandPlan([], 0) : GetWorkspace().RunSpan(cards, level, budget, allowTwoWildFlush, exactWildPair);

    /// <summary>这一组牌在一圈中最终拿到牌权的大致概率（0–1）。炸弹视为 1。</summary>
    public static double Strength(Play play) => CardRules.Tier(play) > 0 ? 1 : Strength(play.Kind, play.Power);

    public static double Strength(Kind kind, int power) => kind switch
    {
        Kind.Single => power <= 14 ? Math.Max(0, power - 6) / 8.0 * 0.40 + (power - 2) * 0.003 : power == 15 ? 0.56 : power == 16 ? 0.72 : 0.88,
        Kind.Pair => power <= 14 ? Math.Max(0, power - 5) / 9.0 * 0.50 + (power - 2) * 0.003 : power == 15 ? 0.66 : power == 16 ? 0.85 : 0.95,
        Kind.Triple or Kind.FullHouse => power <= 14 ? Math.Max(0, power - 4) / 10.0 * 0.64 + (power - 2) * 0.002 : 0.80,
        Kind.Straight => Math.Max(0, power - 5) / 9.0 * 0.62 + (power - 5) * 0.002,
        Kind.ThreePairs => Math.Max(0, power - 4) / 10.0 * 0.70 + (power - 3) * 0.002,
        Kind.Steel => Math.Max(0, power - 3) / 11.0 * 0.76 + (power - 2) * 0.002,
        _ => 1
    };

    /// <summary>炸弹的控牌价值；张数越多、档位越高价值越大。</summary>
    public static double BombValue(Kind kind, int power, int length) => kind switch
    {
        Kind.JokerBomb => 2.25,
        Kind.StraightFlush => 1.15 + (power - 5) / 85.0,
        _ => length switch { 4 => 0.62, 5 => 0.85, 6 => 1.28, 7 => 1.48, 8 => 1.68, 9 => 1.85, _ => 2.00 } + (power - 2) / 95.0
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

    private static Play Make(Kind kind, int power, Suit? suit, Card[] cards) =>
        new(kind, power, suit, cards, "", "");

    /// <summary>每线程一份的可复用拆牌工作区，彻底消除高并发推演中的临时容器 GC 压力。</summary>
    private sealed class SearchWorkspace
    {
        private readonly List<Card>[] _byRank = new List<Card>[15];
        private readonly List<Card>[] _pools = new List<Card>[15];
        private readonly int[] _suitCounts = new int[4];
        private readonly List<Card> _wilds = new(2);
        private readonly List<Card> _small = new(2);
        private readonly List<Card> _big = new(2);
        private readonly int[] _counts = new int[15];
        private readonly int[] _alloc = new int[15];
        private readonly int[] _bestAlloc = new int[15];
        private readonly int[] _tmpAlloc = new int[15];
        private readonly int[][] _taken = [new int[5], new int[5], new int[5]];
        private readonly int[] _runs = new int[MaxRuns];
        private readonly int[] _bestRuns = new int[MaxRuns];
        private readonly List<Flush> _flushes = new(16);
        private readonly List<Play> _triples = new(8);
        private readonly List<Play> _pairs = new(10);

        private int _level;
        private int _budget;
        private bool _allowTwoWildFlush;
        private bool _exactWildPair;
        private double _jokerScore;
        private int _wildsLeft;
        private int _nodes;
        private int _limit;
        private double _runScore;
        private double _flushScore;
        private int _flushChoice;
        private double _bestScore;
        private int _runCount;
        private int _bestRunCount;
        private int _bestFlush;

        public SearchWorkspace()
        {
            for (var r = 0; r < 15; r++)
            {
                _byRank[r] = new List<Card>(8);
                _pools[r] = new List<Card>(8);
            }
        }

        private void Reset(int level, int budget, bool allowTwoWildFlush, bool exactWildPair)
        {
            _level = level;
            _budget = budget;
            _allowTwoWildFlush = allowTwoWildFlush;
            _exactWildPair = exactWildPair;
            for (var r = 2; r <= 14; r++) _byRank[r].Clear();
            Array.Clear(_suitCounts);
            _wilds.Clear();
            _small.Clear();
            _big.Clear();
            _flushes.Clear();
            _runCount = 0;
            _bestRunCount = 0;
            _runScore = 0;
            _flushScore = 0;
            _flushChoice = -1;
            _bestFlush = -1;
            _bestScore = double.NegativeInfinity;
            Array.Clear(_bestAlloc);
        }

        private void AddCard(Card card)
        {
            if (card.IsWild(_level)) _wilds.Add(card);
            else if (card.Rank == 15) _small.Add(card);
            else if (card.Rank == 16) _big.Add(card);
            else
            {
                _byRank[card.Rank].Add(card);
                var s = (int)card.Suit;
                if ((uint)s < 4u) _suitCounts[s]++;
            }
        }

        public HandPlan Run(IReadOnlyList<Card> cards, int level, int budget, bool allowTwoWildFlush, bool exactWildPair)
        {
            Reset(level, budget, allowTwoWildFlush, exactWildPair);
            for (var i = 0; i < cards.Count; i++) AddCard(cards[i]);
            return Execute();
        }

        public HandPlan RunSpan(ReadOnlySpan<Card> cards, int level, int budget, bool allowTwoWildFlush, bool exactWildPair)
        {
            Reset(level, budget, allowTwoWildFlush, exactWildPair);
            for (var i = 0; i < cards.Length; i++) AddCard(cards[i]);
            return Execute();
        }

        private HandPlan Execute()
        {
            for (var rank = 2; rank <= 14; rank++) _counts[rank] = _byRank[rank].Count;
            _wildsLeft = _wilds.Count;
            _jokerScore = _small.Count == 2 && _big.Count == 2
                ? BombValue(Kind.JokerBomb, 17, 4)
                : Loose(_small.Count, 16) + Loose(_big.Count, 17);

            FindFlushes();
            var share = Math.Max(120, _budget / (1 + _flushes.Count));
            Explore(share);
            for (var i = 0; i < _flushes.Count; i++)
            {
                var flush = _flushes[i];
                var nats = flush.Naturals;
                for (var j = 0; j < nats.Length; j++) { _byRank[nats[j].Rank].Remove(nats[j]); _counts[nats[j].Rank]--; }
                _wildsLeft -= flush.Missing;
                _flushChoice = i;
                _flushScore = BombValue(Kind.StraightFlush, flush.Top, 5);
                Explore(share);
                for (var j = 0; j < nats.Length; j++) { _byRank[nats[j].Rank].Add(nats[j]); _counts[nats[j].Rank]++; }
                _wildsLeft += flush.Missing;
            }
            _flushChoice = -1;
            _flushScore = 0;
            return Materialize();
        }

        private static double Loose(int count, int power) => count switch
        {
            0 => 0, 1 => Strength(Kind.Single, power) - 1, _ => Strength(Kind.Pair, power) - 1
        };

        private void FindFlushes()
        {
            var maxMissing = Math.Min(_allowTwoWildFlush ? 2 : 1, _wilds.Count);
            Span<Card> buf = stackalloc Card[5];
            for (var si = 0; si < 4; si++)
            {
                if (_suitCounts[si] + maxMissing < 5) continue;
                var suit = FlushSuits[si];
                for (var start = 1; start <= 10; start++)
                {
                    var natCount = 0;
                    var missing = 0;
                    for (var k = 0; k < 5 && missing <= maxMissing; k++)
                    {
                        var rank = start + k == 1 ? 14 : start + k;
                        var list = _byRank[rank];
                        var found = -1;
                        for (var j = 0; j < list.Count; j++)
                            if (list[j].Suit == suit) { found = j; break; }
                        if (found < 0) missing++;
                        else buf[natCount++] = list[found];
                    }
                    if (missing <= maxMissing) _flushes.Add(new Flush(suit, start + 4, buf[..natCount].ToArray(), missing));
                }
            }
            if (_flushes.Count <= 1) return;
            var keep = _budget >= FullBudget ? 6 : 2;
            _flushes.Sort((a, b) =>
            {
                var cmp = a.Missing.CompareTo(b.Missing);
                return cmp != 0 ? cmp : b.Top.CompareTo(a.Top);
            });
            if (_flushes.Count > keep) _flushes.RemoveRange(keep, _flushes.Count - keep);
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

            uint has1 = 0, has2 = 0, has3 = 0;
            for (var r = 2; r <= 14; r++)
            {
                var c = _counts[r];
                if (c >= 1)
                {
                    var bit = 1u << r;
                    has1 |= bit;
                    if (c >= 2)
                    {
                        has2 |= bit;
                        if (c >= 3) has3 |= bit;
                    }
                }
            }

            var taken = _taken[depth];
            var wilds = _wildsLeft;
            for (var i = from; i < Shapes.Length && _nodes < _limit; i++)
            {
                ref readonly var shape = ref Shapes[i];
                if (shape.Copies == 1)
                {
                    if (BitOperations.PopCount(shape.Mask & ~has1) > wilds) continue;
                }
                else if (wilds == 0)
                {
                    var req = shape.Copies == 2 ? has2 : has3;
                    if ((shape.Mask & req) != shape.Mask) continue;
                }
                else
                {
                    var missing1 = BitOperations.PopCount(shape.Mask & ~has1);
                    if (missing1 * shape.Copies > wilds) continue;
                }

                var deficit = 0;
                for (var k = 0; k < shape.Width; k++)
                {
                    var have = _counts[shape.RankOf(k)];
                    if (have < shape.Copies) deficit += shape.Copies - have;
                }
                if (deficit > wilds) continue;

                for (var k = 0; k < shape.Width; k++)
                {
                    var rank = shape.RankOf(k);
                    taken[k] = Math.Min(_counts[rank], shape.Copies);
                    _counts[rank] -= taken[k];
                }
                var gain = Strength(shape.Kind, shape.Top) - 1;
                _wildsLeft -= deficit;
                _runScore += gain;
                _runs[_runCount++] = i;
                Dfs(i, depth + 1);
                _runCount--;
                _runScore -= gain;
                _wildsLeft += deficit;
                for (var k = 0; k < shape.Width; k++) _counts[shape.RankOf(k)] += taken[k];
            }
        }

        private void Evaluate()
        {
            Array.Clear(_alloc);
            var score = GroupScore();
            if (_wildsLeft == 1)
            {
                var bestRank = _level;
                var best = double.NegativeInfinity;
                for (var rank = 2; rank <= 14; rank++)
                {
                    if (_counts[rank] == 0 && rank != _level) continue;
                    _alloc[rank] = 1;
                    var value = GroupScore();
                    _alloc[rank] = 0;
                    if (value > best) { best = value; bestRank = rank; }
                }
                _alloc[bestRank] = 1;
                score = best;
            }
            else if (_wildsLeft >= 2)
            {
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

                if (_exactWildPair && _wildsLeft == 2)
                {
                    Array.Copy(_alloc, _tmpAlloc, _alloc.Length);
                    var bestScore = score;
                    var bestDoubleRank = -1;
                    Array.Clear(_alloc);
                    for (var rank = 2; rank <= 14; rank++)
                    {
                        if (_counts[rank] == 0 && rank != _level) continue;
                        _alloc[rank] = 2;
                        var value = GroupScore();
                        _alloc[rank] = 0;
                        if (value > bestScore) { bestScore = value; bestDoubleRank = rank; }
                    }
                    if (bestDoubleRank >= 0)
                    {
                        _alloc[bestDoubleRank] = 2;
                        score = bestScore;
                    }
                    else
                    {
                        Array.Copy(_tmpAlloc, _alloc, _alloc.Length);
                    }
                }
            }

            score += _runScore + _flushScore + _jokerScore;
            if (score <= _bestScore) return;
            _bestScore = score;
            _bestRunCount = _runCount;
            for (var i = 0; i < _runCount; i++) _bestRuns[i] = _runs[i];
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
                var absorb = Math.Min(triples, pairCount);
                for (var i = 0; i < absorb && weak[i] <= 14; i++)
                {
                    var keepPenalty = weak[i] == 14 ? 0.14 : 0.0;
                    var gain = 1 - Strength(Kind.Pair, weak[i]) - keepPenalty;
                    if (gain > 0) score += gain;
                }
            }
            return score;
        }

        private HandPlan Materialize()
        {
            for (var r = 2; r <= 14; r++)
            {
                _pools[r].Clear();
                var src = _byRank[r];
                for (var i = 0; i < src.Count; i++) _pools[r].Add(src[i]);
            }
            var wildPos = 0;
            var wildTotal = _wilds.Count;
            var groups = new List<Play>(14);

            if (_bestFlush >= 0)
            {
                var flush = _flushes[_bestFlush];
                var nats = flush.Naturals;
                var cards = new Card[nats.Length + Math.Min(flush.Missing, wildTotal - wildPos)];
                var p = 0;
                for (var i = 0; i < nats.Length; i++)
                {
                    _pools[nats[i].Rank].Remove(nats[i]);
                    cards[p++] = nats[i];
                }
                for (var i = 0; i < flush.Missing && wildPos < wildTotal; i++) cards[p++] = _wilds[wildPos++];
                groups.Add(Make(Kind.StraightFlush, flush.Top, flush.Suit, cards));
            }

            for (var ri = 0; ri < _bestRunCount; ri++)
            {
                ref readonly var shape = ref Shapes[_bestRuns[ri]];
                var cards = new Card[shape.Size];
                var p = 0;
                var usedWild = false;
                for (var k = 0; k < shape.Width; k++)
                {
                    var pool = _pools[shape.RankOf(k)];
                    for (var copy = 0; copy < shape.Copies; copy++)
                    {
                        if (pool.Count > 0)
                        {
                            var last = pool.Count - 1;
                            cards[p++] = pool[last];
                            pool.RemoveAt(last);
                        }
                        else if (wildPos < wildTotal)
                        {
                            cards[p++] = _wilds[wildPos++];
                            usedWild = true;
                        }
                    }
                }
                var kind = shape.Kind;
                Suit? suit = null;
                if (kind == Kind.Straight && !usedWild)
                {
                    var sameSuit = true;
                    var s0 = cards[0].Suit;
                    for (var c = 1; c < cards.Length; c++)
                        if (cards[c].Suit != s0) { sameSuit = false; break; }
                    if (sameSuit) { kind = Kind.StraightFlush; suit = s0; }
                }
                groups.Add(Make(kind, shape.Top, suit, cards));
            }

            _triples.Clear();
            _pairs.Clear();
            for (var rank = 2; rank <= 14; rank++)
            {
                var pool = _pools[rank];
                var addWilds = Math.Min(_bestAlloc[rank], wildTotal - wildPos);
                var len = pool.Count + addWilds;
                if (len == 0) continue;
                var cards = new Card[len];
                var p = 0;
                for (var i = 0; i < pool.Count; i++) cards[p++] = pool[i];
                for (var i = 0; i < addWilds; i++) cards[p++] = _wilds[wildPos++];
                var kind = len switch { 1 => Kind.Single, 2 => Kind.Pair, 3 => Kind.Triple, _ => Kind.Bomb };
                var group = Make(kind, CardRules.Power(rank, _level), null, cards);
                if (kind == Kind.Triple) _triples.Add(group);
                else if (kind == Kind.Pair) _pairs.Add(group);
                else groups.Add(group);
            }
            while (wildPos < wildTotal)
                groups.Add(Make(Kind.Single, CardRules.Power(_level, _level), null, [_wilds[wildPos++]]));

            if (_pairs.Count > 1) _pairs.Sort((a, b) => a.Power.CompareTo(b.Power));
            if (_triples.Count > 1) _triples.Sort((a, b) => a.Power.CompareTo(b.Power));
            var next = 0;
            for (var i = 0; i < _triples.Count; i++)
            {
                var triple = _triples[i];
                if (next < _pairs.Count && _pairs[next].Power <= 14)
                {
                    var keepPenalty = _pairs[next].Power == 14 ? 0.14 : 0.0;
                    if (1 - Strength(Kind.Pair, _pairs[next].Power) - keepPenalty > 0)
                    {
                        var pair = _pairs[next++];
                        var fh = new Card[5];
                        fh[0] = triple.Cards[0]; fh[1] = triple.Cards[1]; fh[2] = triple.Cards[2];
                        fh[3] = pair.Cards[0]; fh[4] = pair.Cards[1];
                        groups.Add(Make(Kind.FullHouse, triple.Power, null, fh));
                        continue;
                    }
                }
                groups.Add(triple);
            }
            for (; next < _pairs.Count; next++) groups.Add(_pairs[next]);

            if (_small.Count == 2 && _big.Count == 2)
                groups.Add(Make(Kind.JokerBomb, 17, null, [_small[0], _small[1], _big[0], _big[1]]));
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
            groups.Add(Make(jokers.Count == 1 ? Kind.Single : Kind.Pair, power, null, jokers.ToArray()));
        }
    }
}
