using Guandan.Models;

namespace Guandan.Services;

public sealed class MatchSession
{
    private readonly Random _random;
    private readonly List<Card>[] _hands = [new(27), new(27), new(27), new(27)];
    private readonly int[] _levels = [2, 2];
    private readonly List<Seat> _finished = [];
    private readonly List<Exchange> _exchanges = [];
    private readonly List<(Seat Giver, Card Gift)> _gifts = [];
    private readonly List<PlayRecord> _history = [];
    private Seat[] _givers = [];
    private Seat[] _receivers = [];
    private int _passes;

    public MatchSession(Random? random = null)
    {
        _random = random ?? new Random();
        Levels = Array.AsReadOnly(_levels);
        Finished = _finished.AsReadOnly();
        Exchanges = _exchanges.AsReadOnly();
        History = _history.AsReadOnly();
        StartDeal(null);
    }

    public Phase Phase { get; private set; }
    public int DealNumber { get; private set; }
    public int Level { get; private set; }
    public int LevelTeam { get; private set; }
    public IReadOnlyList<int> Levels { get; }
    public Seat Current { get; private set; }
    public Seat? LastPlayer => Phase == Phase.Playing ? DisplayPlayer : null;
    public Play? Target => Phase == Phase.Playing ? DisplayPlay : null;
    public Play? DisplayPlay { get; private set; }
    public Seat? DisplayPlayer { get; private set; }
    public IReadOnlyList<Seat> Finished { get; }
    public DealResult? Result { get; private set; }
    public IReadOnlyList<Exchange> Exchanges { get; }
    /// <summary>本副所有公开出牌与过牌，按行动顺序排列。</summary>
    public IReadOnlyList<PlayRecord> History { get; }
    /// <summary>当前这一圈在最后一手牌之后已连续过牌的人数。</summary>
    public int Passes => _passes;
    public bool Resisted { get; private set; }
    public string Notice { get; private set; } = "";

    public IReadOnlyList<Card> Hand(Seat seat) => _hands[(int)seat].ToArray();

    public IReadOnlyList<Card> EligibleExchangeCards()
    {
        var hand = _hands[(int)Current];
        if (Phase == Phase.Tribute)
        {
            var eligible = hand.Where(card => !card.IsWild(Level));
            var highest = eligible.Max(ExchangePower);
            return eligible.Where(card => ExchangePower(card) == highest).ToArray();
        }
        if (Phase == Phase.ReturnTribute)
        {
            var eligible = hand.Where(card => card.Rank is >= 2 and <= 10 && !card.IsWild(Level)).ToArray();
            if (eligible.Length != 0) return eligible;
            var lowest = hand.Min(ExchangePower);
            return hand.Where(card => ExchangePower(card) == lowest).ToArray();
        }
        return [];
    }

    public bool SubmitExchange(Card card)
    {
        if (Phase is not (Phase.Tribute or Phase.ReturnTribute)) return Reject("当前不需要贡还牌。");
        if (!EligibleExchangeCards().Contains(card))
            return Reject(Phase == Phase.Tribute ? "请选择手中最大的非红桃级牌进贡。" : "请选择符合还贡规则的原手牌。");

        if (Phase == Phase.Tribute)
        {
            _gifts.Add((Current, card));
            if (_gifts.Count < _givers.Length)
            {
                Current = _givers[_gifts.Count];
                Notice = TributeNotice();
                return true;
            }

            var headNext = Table.Next(_receivers[0]);
            var ordered = _gifts.OrderByDescending(gift => ExchangePower(gift.Gift))
                .ThenByDescending(gift => gift.Giver == headNext);
            var index = 0;
            foreach (var gift in ordered)
                _exchanges.Add(new Exchange(gift.Giver, _receivers[index++], gift.Gift));
            Phase = Phase.ReturnTribute;
            Current = _receivers[0];
            Notice = ReturnNotice(_exchanges[0]);
            return true;
        }

        var returning = _exchanges.FindIndex(exchange => exchange.Returned is null);
        _exchanges[returning] = _exchanges[returning] with { Returned = card };
        if (returning + 1 < _exchanges.Count)
        {
            var next = _exchanges[returning + 1];
            Current = next.Receiver;
            Notice = ReturnNotice(next);
            return true;
        }

        // 先确定每一张还贡牌，再统一更换手牌；贡入的牌不能用于还贡。
        foreach (var exchange in _exchanges)
        {
            var giver = _hands[(int)exchange.Giver];
            var receiver = _hands[(int)exchange.Receiver];
            var returned = exchange.Returned!.Value;
            giver.Remove(exchange.Gift);
            receiver.Remove(returned);
            giver.Add(returned);
            receiver.Add(exchange.Gift);
        }
        StartPlaying(_exchanges[0].Giver, "贡还牌完成。");
        return true;
    }

    public bool SubmitPlay(Play play)
    {
        if (Phase != Phase.Playing) return Reject("当前不是出牌阶段。");
        var hand = _hands[(int)Current];
        if (play?.Cards is not { Length: > 0 and <= 10 } cards || cards.Any(card => !hand.Contains(card)))
            return Reject("请选择当前行动者手中的有效牌组。");

        var interpreted = CardRules.Interpret(cards, Level).FirstOrDefault(candidate =>
            candidate.Kind == play.Kind && candidate.Power == play.Power && candidate.FlushSuit == play.FlushSuit &&
            (candidate.Kind != Kind.FullHouse || candidate.Name == play.Name));
        if (interpreted is null) return Reject("不是有效牌型，请重新选牌或确认逢人配的牌型。");
        if (!CardRules.Beats(interpreted, DisplayPlay)) return Reject("压不过上一手。");

        var player = Current;
        foreach (var card in interpreted.Cards) hand.Remove(card);
        _history.Add(new PlayRecord(player, interpreted));
        DisplayPlay = interpreted;
        DisplayPlayer = player;
        _passes = 0;
        var action = $"{Table.SeatName(player)}打出{interpreted.Name}。";
        if (hand.Count == 0)
        {
            _finished.Add(player);
            var rank = _finished.Count switch { 1 => "头游", 2 => "二游", _ => "三游" };
            action += $"{Table.SeatName(player)}出完，为{rank}。";
            var sweep = _finished.Count == 2 && Table.Team(_finished[0]) == Table.Team(_finished[1]);
            if (sweep || _finished.Count == 3)
            {
                EndDeal(sweep, action);
                return true;
            }
        }
        Current = NextActive(player);
        Notice = action + $"轮到{Table.SeatName(Current)}。";
        return true;
    }

    public bool Pass()
    {
        if (Phase != Phase.Playing || LastPlayer is not { } last) return Reject("领出时不能过牌。");
        var action = $"{Table.SeatName(Current)}过牌。";
        _history.Add(new PlayRecord(Current, null));
        var lastStillActive = _hands[(int)last].Count != 0;
        var requiredPasses = Table.Seats.Count - _finished.Count - (lastStillActive ? 1 : 0);
        if (++_passes < requiredPasses)
        {
            Current = NextActive(Current);
            Notice = action + $"轮到{Table.SeatName(Current)}。";
            return true;
        }

        if (lastStillActive)
        {
            StartPlaying(last, action + "换圈。");
            return true;
        }
        var partner = Table.Partner(last);
        if (_hands[(int)partner].Count != 0)
            StartPlaying(partner, action + $"换圈，{Table.SeatName(partner)}接风。");
        else
            StartPlaying(NextActive(last), action + "换圈，出完者的对家也已出完。");
        return true;
    }

    public bool NextDeal()
    {
        if (Phase != Phase.DealResult || Result is not { } previous) return Reject("当前不能开始下一副。");
        StartDeal(previous);
        return true;
    }

    private void StartDeal(DealResult? previous)
    {
        DealNumber++;
        Level = previous?.After ?? 2;
        LevelTeam = previous?.WinningTeam ?? -1;
        Result = null;
        Resisted = false;
        DisplayPlay = null;
        DisplayPlayer = null;
        _passes = 0;
        _finished.Clear();
        _exchanges.Clear();
        _gifts.Clear();
        _history.Clear();
        _givers = [];
        _receivers = [];
        foreach (var hand in _hands) hand.Clear();
        var deck = CardRules.DealDeck(_random);
        for (var i = 0; i < deck.Length; i++) _hands[i % _hands.Length].Add(deck[i]);

        if (previous is null)
        {
            StartPlaying(Table.Seats[_random.Next(Table.Seats.Count)], "首副打 2。");
            return;
        }

        var head = previous.FinishOrder[0];
        _givers = previous.Sweep ? previous.FinishOrder.Skip(2).ToArray() : [previous.FinishOrder[^1]];
        _receivers = previous.Sweep ? [head, previous.FinishOrder[1]] : [head];
        if (_givers.Sum(seat => _hands[(int)seat].Count(card => card.Rank == 16)) == 2)
        {
            Resisted = true;
            var reason = previous.Sweep ? "两位下游合计持有两张大王" : "上副末游持有两张大王";
            StartPlaying(head, $"抗贡：{reason}，本副免贡免还。");
            return;
        }
        Phase = Phase.Tribute;
        Current = _givers[0];
        Notice = TributeNotice();
    }

    private void StartPlaying(Seat leader, string notice)
    {
        Phase = Phase.Playing;
        Current = leader;
        DisplayPlay = null;
        DisplayPlayer = null;
        _passes = 0;
        Notice = notice + $"由{Table.SeatName(leader)}领出。";
    }

    private void EndDeal(bool sweep, string action)
    {
        // 双下时，末两席只用于列出需进贡的座位，不区分三游和末游。
        var finishOrder = _finished.Concat(Table.Seats.Where(seat => !_finished.Contains(seat))).ToArray();
        var first = finishOrder[0];
        var team = Table.Team(first);
        var steps = finishOrder.Length - Array.IndexOf(finishOrder, Table.Partner(first));
        var before = _levels[team];
        var after = Math.Min(14, before + steps);
        var overA = LevelTeam == team && Level == 14 && steps >= 2;
        _levels[team] = after;
        Result = new DealResult(team, steps, before, after, overA, sweep, Array.AsReadOnly(finishOrder));
        Phase = overA ? Phase.MatchResult : Phase.DealResult;
        var teamName = Table.TeamName(team);
        var winner = sweep ? $"{teamName}双上。" : $"{teamName}赢得本副。";
        Notice = action + winner + (overA ? "成功过 A，赢得整场。" : $"本副获得 {steps} 级，现为 {Card.RankName(after)} 级。");
    }

    private Seat NextActive(Seat after)
    {
        var next = after;
        do { next = Table.Next(next); } while (_hands[(int)next].Count == 0);
        return next;
    }

    private int ExchangePower(Card card) => CardRules.Power(card.Rank, Level);

    private string TributeNotice() => _givers.Length == 1
        ? $"轮到{Table.SeatName(Current)}向{Table.SeatName(_receivers[0])}进贡；还贡后由{Table.SeatName(Current)}领出。"
        : $"轮到{Table.SeatName(Current)}进贡；双贡配对后确定收贡者，由向头游进贡者领出。";

    private string ReturnNotice(Exchange exchange) =>
        $"轮到{Table.SeatName(exchange.Receiver)}向{Table.SeatName(exchange.Giver)}还贡；交换完成后由{Table.SeatName(_exchanges[0].Giver)}领出。";

    private bool Reject(string notice)
    {
        Notice = notice;
        return false;
    }
}
