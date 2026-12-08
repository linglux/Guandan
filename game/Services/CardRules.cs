using Guandan.Models;

namespace Guandan.Services;

public static class CardRules
{
    private sealed record Pattern(Kind Kind, int Main, Suit? Suit, int[] Ranks);
    private static readonly Pattern[] Patterns = BuildPatterns().ToArray();
    private static readonly Suit[] Suits = [Suit.Clubs, Suit.Diamonds, Suit.Spades, Suit.Hearts];

    public static int Power(int rank, int level) => rank switch
    {
        16 => 17, 15 => 16, _ when rank == level => 15, _ => rank
    };

    public static Card[] DealDeck(Random random)
    {
        var deck = FullDeck();
        random.Shuffle(deck.AsSpan());
        return deck;
    }

    /// <summary>未洗的两副牌；每张牌的 Id 与发牌时一致，供 AI 根据公开信息推算未见牌。</summary>
    public static Card[] FullDeck()
    {
        var cards = new List<Card>(108);
        for (var copy = 0; copy < 2; copy++)
        {
            for (var rank = 2; rank <= 14; rank++)
                foreach (var suit in Suits)
                    cards.Add(new Card(cards.Count, rank, suit));
            cards.Add(new Card(cards.Count, 15, Suit.Joker));
            cards.Add(new Card(cards.Count, 16, Suit.Joker));
        }
        return cards.ToArray();
    }

    public static IReadOnlyList<Play> Interpret(IReadOnlyList<Card> selected, int level)
    {
        if (selected.Count is < 1 or > 10 || selected.Select(card => card.Id).Distinct().Count() != selected.Count)
            return [];
        if (selected.Count == 1)
            return [CreateSingle(selected[0], level)];

        var bag = new Inventory(selected, level);
        return Patterns.Where(p => p.Ranks.Length == selected.Count)
            .Select(pattern => bag.Match(pattern))
            .OfType<Play>()
            .Where(play => play.Kind != Kind.Straight || play.Cards.Any(card => card.IsWild(level))
                || play.Cards.Select(card => card.Suit).Distinct().Count() > 1)
            .DistinctBy(play => (play.Kind, play.Power, play.FlushSuit, Detail: play.Kind == Kind.FullHouse ? play.Name : ""))
            .OrderBy(play => play.Kind).ThenBy(play => play.Power).ThenBy(play => play.FlushSuit)
            .ToArray();
    }

    public static IEnumerable<Play> LegalPlays(IReadOnlyList<Card> hand, int level, Play? target, CancellationToken token = default)
    {
        var bag = new Inventory(hand, level);
        if (target is null || target.Kind == Kind.Single)
            foreach (var card in hand)
            {
                token.ThrowIfCancellationRequested();
                var single = CreateSingle(card, level);
                if (Beats(single, target)) yield return single;
            }
        foreach (var pattern in Patterns)
        {
            token.ThrowIfCancellationRequested();
            if (pattern.Ranks.Length > hand.Count || (target is not null && pattern.Kind != target.Kind && Tier(pattern.Kind, pattern.Ranks.Length) == 0))
                continue;
            if (bag.Match(pattern) is not { } play || !Beats(play, target)) continue;
            if (play.Kind == Kind.Straight && !play.Cards.Any(card => card.IsWild(level))
                && play.Cards.Select(card => card.Suit).Distinct().Count() == 1)
            {
                play = bag.Match(pattern, avoidFlush: true);
                if (play is null) continue;
            }
            yield return play;
        }
    }

    public static int Tier(Play play) => Tier(play.Kind, play.Cards.Length);

    public static bool Beats(Play play, Play? target)
    {
        if (target is null) return true;
        var tier = Tier(play);
        var other = Tier(target);
        if (tier != other) return tier > other;
        return play.Kind == target.Kind && play.Cards.Length == target.Cards.Length && play.Power > target.Power;
    }

    public static string KindName(Kind kind) => kind switch
    {
        Kind.Single => "单张", Kind.Pair => "对子", Kind.Triple => "三张", Kind.FullHouse => "三带二",
        Kind.Straight => "顺子", Kind.ThreePairs => "三连对", Kind.Steel => "钢板", Kind.Bomb => "炸弹",
        Kind.StraightFlush => "同花顺", _ => "天王炸"
    };

    private static int Tier(Kind kind, int length) => kind switch
    {
        Kind.Bomb => length <= 5 ? length - 3 : length - 2,
        Kind.StraightFlush => 3, Kind.JokerBomb => 9, _ => 0
    };

    private static Play CreateSingle(Card card, int level) =>
        new(Kind.Single, Power(card.Rank, level), null, [card], $"单张 · {card.RankText}", "");

    private static IEnumerable<Pattern> BuildPatterns()
    {
        for (var rank = 2; rank <= 16; rank++)
        {
            yield return new(Kind.Pair, rank, null, [rank, rank]);
            if (rank > 14) continue;
            yield return new(Kind.Triple, rank, null, [rank, rank, rank]);
            for (var pair = 2; pair <= 16; pair++)
                if (pair != rank) yield return new(Kind.FullHouse, rank, null, [rank, rank, rank, pair, pair]);
            for (var count = 4; count <= 10; count++)
                yield return new(Kind.Bomb, rank, null, Enumerable.Repeat(rank, count).ToArray());
        }
        foreach (var (kind, width, copies) in new[] { (Kind.Straight, 5, 1), (Kind.ThreePairs, 3, 2), (Kind.Steel, 2, 3) })
            for (var start = 1; start + width - 1 <= 14; start++)
            {
                var ranks = Enumerable.Range(start, width).SelectMany(rank => Enumerable.Repeat(rank == 1 ? 14 : rank, copies)).ToArray();
                yield return new(kind, start + width - 1, null, ranks);
                if (kind == Kind.Straight)
                    foreach (var suit in new[] { Suit.Clubs, Suit.Diamonds, Suit.Spades, Suit.Hearts })
                        yield return new(Kind.StraightFlush, start + width - 1, suit, ranks);
            }
        yield return new(Kind.JokerBomb, 16, null, [15, 15, 16, 16]);
    }

    private sealed class Inventory
    {
        private readonly List<Card>?[] _ranks = new List<Card>?[17];
        private readonly Card[] _wilds;
        private readonly int _level;

        public Inventory(IReadOnlyList<Card> cards, int level)
        {
            _level = level;
            _wilds = cards.Where(card => card.IsWild(level)).OrderBy(card => card.Id).ToArray();
            foreach (var card in cards)
                if (!card.IsWild(level)) (_ranks[card.Rank] ??= []).Add(card);
        }

        public Play? Match(Pattern pattern, bool avoidFlush = false)
        {
            Span<Card> used = stackalloc Card[10];
            Span<int> missing = stackalloc int[2];
            var count = 0;
            var deficit = 0;
            Suit? firstSuit = null;
            foreach (var rank in pattern.Ranks)
            {
                var found = false;
                Card? available = null;
                if (_ranks[rank] is { } cards)
                    foreach (var card in cards)
                    {
                        if ((pattern.Suit is not null && pattern.Suit != card.Suit) || used[..count].Contains(card)) continue;
                        available ??= card;
                        if (avoidFlush && card.Suit == firstSuit) continue;
                        available = card;
                        break;
                    }
                if (available is { } chosen)
                {
                    used[count++] = chosen;
                    firstSuit ??= chosen.Suit;
                    found = true;
                }
                if (found) continue;
                if (rank >= 15 || deficit == _wilds.Length) return null;
                missing[deficit++] = rank;
            }
            if (avoidFlush && deficit == 0 && !HasMixedSuits(used[..count])) return null;

            var mapping = new List<string>(deficit);
            var mixedSuit = pattern.Kind == Kind.Straight && deficit > 0 && firstSuit == Suit.Hearts && !HasMixedSuits(used[..count]);
            for (var i = 0; i < deficit; i++)
            {
                used[count++] = _wilds[i];
                var assignedSuit = pattern.Suit ?? (mixedSuit && i == 0 ? Suit.Clubs : Suit.Hearts);
                var target = new Card(0, missing[i], assignedSuit);
                if (missing[i] != _level || assignedSuit != Suit.Hearts)
                    mapping.Add($"{_wilds[i].Label} 作 {(pattern.Suit is not null || assignedSuit != Suit.Hearts ? target.Label : target.RankText)}");
            }
            var run = pattern.Kind is Kind.Straight or Kind.ThreePairs or Kind.Steel or Kind.StraightFlush;
            var power = run ? pattern.Main : Power(pattern.Main, _level);
            var name = pattern.Kind switch
            {
                Kind.JokerBomb => "天王炸",
                Kind.Bomb => $"{count} 张炸弹 · {Card.RankName(pattern.Main)}",
                Kind.FullHouse => $"三带二 · {Card.RankName(pattern.Main)} 带 {Card.RankName(pattern.Ranks[^1])}",
                Kind.StraightFlush => $"同花顺 · {new Card(0, pattern.Main, pattern.Suit!.Value).Label} 高",
                _ when run => $"{KindName(pattern.Kind)} · {Card.RankName(pattern.Main)} 高",
                _ => $"{KindName(pattern.Kind)} · {Card.RankName(pattern.Main)}"
            };
            return new Play(pattern.Kind, power, pattern.Suit, used[..count].ToArray(), name, string.Join("，", mapping));
        }

        private static bool HasMixedSuits(ReadOnlySpan<Card> cards)
        {
            foreach (var card in cards)
                if (card.Suit != cards[0].Suit) return true;
            return false;
        }
    }
}
