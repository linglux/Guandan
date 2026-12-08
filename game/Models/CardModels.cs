namespace Guandan.Models;

public enum Suit { Clubs, Diamonds, Spades, Hearts, Joker }
public enum Seat { Player, Right, Partner, Left }
public enum Phase { Tribute, ReturnTribute, Playing, DealResult, MatchResult }
public enum Kind { Single, Pair, Triple, FullHouse, Straight, ThreePairs, Steel, Bomb, StraightFlush, JokerBomb }

public readonly record struct Card(int Id, int Rank, Suit Suit)
{
    public bool IsWild(int level) => Rank == level && Suit == Suit.Hearts;
    public bool IsJoker => Rank >= 15;
    public bool IsRed => Suit is Suit.Diamonds or Suit.Hearts || Rank == 16;
    public string RankText => RankName(Rank);
    public string Symbol => Suit switch
    {
        Suit.Clubs => "♣", Suit.Diamonds => "♦", Suit.Spades => "♠", Suit.Hearts => "♥", _ => "★"
    };
    public string Label => IsJoker ? RankText : Symbol + RankText;
    public static string RankName(int rank) => rank switch
    {
        1 or 14 => "A", 11 => "J", 12 => "Q", 13 => "K", 15 => "小王", 16 => "大王", _ => rank.ToString()
    };
}

public sealed record Play(Kind Kind, int Power, Suit? FlushSuit, Card[] Cards, string Name, string Mapping);

public sealed record Exchange(Seat Giver, Seat Receiver, Card Gift, Card? Returned = null);

/// <summary>本副公开行动记录；Play 为 null 表示过牌。</summary>
public sealed record PlayRecord(Seat Seat, Play? Play);

public sealed record DealResult(int WinningTeam, int EarnedSteps, int Before, int After, bool OverA,
    bool Sweep, IReadOnlyList<Seat> FinishOrder);

public static class Table
{
    public static readonly IReadOnlyList<Seat> Seats = Array.AsReadOnly(Enum.GetValues<Seat>());
    public static Seat Next(Seat seat) => (Seat)(((int)seat + 1) % 4);
    public static Seat Partner(Seat seat) => (Seat)(((int)seat + 2) % 4);
    public static int Team(Seat seat) => (int)seat % 2;
    public static string TeamName(int team) => team == 0 ? "我方" : "对手方";
    public static string SeatName(Seat seat) => seat switch
    {
        Seat.Player => "你", Seat.Partner => "对家 AI", Seat.Right => "右家 AI", _ => "左家 AI"
    };
}
