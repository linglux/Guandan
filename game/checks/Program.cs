using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Guandan;
using Guandan.Models;
using Guandan.Services;
using Guandan.ViewModels;
using Guandan.Views;

internal static class Program
{
    private static int _id;

    [STAThread]
    private static int Main()
    {
        try
        {
            CheckCards();
            Console.WriteLine("通过：牌型、比牌和逢人配");
            CheckMatches();
            Console.WriteLine("通过：完整牌局、接风、贡还牌、升级及过 A");
            CheckPlanner();
            Console.WriteLine("通过：拆牌规划覆盖全部手牌且每组都是合法牌型");
            CheckAiLevels();
            if (Environment.GetEnvironmentVariable("GUANDAN_CHECK_AI_STRENGTH") is { Length: > 0 } strength)
                CheckStrength(int.TryParse(strength, out var deals) && deals > 1 ? deals : 40);
            CheckViews();
            Console.WriteLine("通过：WPF 页面加载、开局、手牌、退出取消和重开");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static Card C(int rank, Suit suit = Suit.Spades) => new(++_id, rank, suit);

    private static void Require(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
    }

    private static Play As(Kind kind, params Card[] cards) => CardRules.Interpret(cards, 2).First(play => play.Kind == kind);

    private static void CheckCards()
    {
        var deck = CardRules.DealDeck(new Random(2026));
        Require(deck.Length == 108 && deck.Select(card => card.Id).Distinct().Count() == 108, "两副牌必须有 108 张独立牌");
        Require(deck.GroupBy(card => (card.Rank, card.Suit)).All(group => group.Count() == 2), "每种牌恰好两张");
        var five = As(Kind.Bomb, C(8), C(8), C(8, Suit.Clubs), C(8, Suit.Diamonds), C(8, Suit.Hearts));
        var six = As(Kind.Bomb, C(3), C(3), C(3, Suit.Clubs), C(3, Suit.Diamonds), C(3, Suit.Hearts), C(3, Suit.Diamonds));
        var flush = As(Kind.StraightFlush, C(3), C(4), C(5), C(6), C(7));
        var kings = As(Kind.JokerBomb, C(15, Suit.Joker), C(15, Suit.Joker), C(16, Suit.Joker), C(16, Suit.Joker));
        Require(!CardRules.Beats(five, flush) && CardRules.Beats(flush, five) && CardRules.Beats(six, flush) && CardRules.Beats(kings, six), "炸弹大小顺序错误");
        Require(!CardRules.Beats(five, five), "同手不能互压");
        Require(CardRules.Power(2, 2) > CardRules.Power(14, 2) && CardRules.Power(15, 2) > CardRules.Power(2, 2), "级牌与王的顺序错误");
        var low = As(Kind.Straight, C(14), C(2), C(3, Suit.Diamonds), C(4), C(5));
        Require(low.Power == 5, "A2 起顺比较错误");
        var high = As(Kind.Straight, C(10), C(11), C(12, Suit.Diamonds), C(13), C(14));
        Require(high.Power == 14 && CardRules.Beats(high, low), "最高顺比较错误");
        Require(CardRules.Interpret([C(11), C(12), C(13), C(14), C(2)], 2).Count == 0, "顺子不可跨 A 接回 2");
        Require(CardRules.Interpret([C(3), C(4), C(5), C(6), C(7)], 2).All(play => play.Kind == Kind.StraightFlush), "自然同花顺不能作普通顺子");
        var wild = C(2, Suit.Hearts);
        var multiple = CardRules.Interpret([C(7), C(7, Suit.Diamonds), C(8), C(8, Suit.Diamonds), wild], 2);
        Require(multiple.Count == 2 && multiple.All(play => play.Kind == Kind.FullHouse && play.Mapping.Length > 0), "逢人配应有两种三带二解释");
        Require(CardRules.Interpret([wild, C(15, Suit.Joker)], 2).Count == 0, "逢人配不能充当王");
        Require(As(Kind.Single, wild).Power == CardRules.Power(2, 2), "逢人配单打应视为级牌");
        Require(CardRules.Interpret([wild, wild], 2).Count == 0, "同一张实体牌不能重复提交");
        var lowPairs = As(Kind.ThreePairs, C(14), C(14), C(2), C(2), C(3), C(3));
        var nextPairs = As(Kind.ThreePairs, C(2), C(2), C(3), C(3), C(4), C(4));
        Require(CardRules.Beats(nextPairs, lowPairs), "三连对低 A 比较错误");
        Require(As(Kind.Steel, C(7), C(7), C(7), C(8), C(8), C(8)).Power == 8, "钢板识别错误");
    }

    private static void CheckMatches()
    {
        var coverage = new HashSet<string>();
        var deals = 0;
        for (var seed = 0; seed < 48; seed++)
        {
            var game = new MatchSession(new Random(seed));
            Require(game.Levels.SequenceEqual([2, 2]) && game.Level == 2 && !game.Pass(), "首副开局与领出约束");
            VerifyHands(game);
            for (var i = 0; i < 18000 && game.Phase != Phase.MatchResult; i++)
            {
                var seat = game.Current;
                if (game.Phase == Phase.DealResult)
                {
                    var previous = game.Result!;
                    deals++;
                    coverage.Add($"升{previous.EarnedSteps}");
                    if (previous.Sweep) Require(game.Finished.Count == 2, "双上应立即结束");
                    if (previous.Before < 14 && previous.After == 14) coverage.Add("封顶A");
                    if (game.Level == 14 && game.LevelTeam != previous.WinningTeam) coverage.Add("对方A不能过");
                    if (game.Level == 14 && game.LevelTeam == previous.WinningTeam) coverage.Add("本队A未过");
                    Require(game.NextDeal(), "单副结算无法继续");
                    VerifyHands(game);
                    Require(game.Level == previous.After && game.LevelTeam == previous.WinningTeam, "当前级牌应来自上副胜方");
                    if (game.Resisted)
                    {
                        coverage.Add(previous.Sweep ? "双贡抗贡" : "单贡抗贡");
                        Require(game.Phase == Phase.Playing && game.Current == previous.FinishOrder[0] && game.Exchanges.Count == 0, "抗贡后应由头游领出");
                    }
                    continue;
                }
                if (game.Phase is Phase.Tribute or Phase.ReturnTribute)
                {
                    var phase = game.Phase;
                    var eligible = game.EligibleExchangeCards();
                    Require(eligible.Count > 0, "贡还牌不能无合法解");
                    if (phase == Phase.Tribute)
                    {
                        var max = game.Hand(seat).Where(card => !card.IsWild(game.Level)).Max(card => CardRules.Power(card.Rank, game.Level));
                        Require(eligible.All(card => !card.IsWild(game.Level) && CardRules.Power(card.Rank, game.Level) == max), "贡牌应为最大合法牌");
                    }
                    else
                    {
                        var exchange = game.Exchanges.First(exchange => exchange.Returned is null);
                        Require(eligible.All(card => card.Id != exchange.Gift.Id), "不能原样退回收贡牌");
                        Require(!game.SubmitExchange(exchange.Gift) && game.Current == seat, "非法还贡不应前进");
                    }
                    Require(game.SubmitExchange(eligible[0]), "合法贡还牌不应被拒绝");
                    if (phase == Phase.ReturnTribute && game.Phase == Phase.Playing)
                    {
                        VerifyHands(game);
                        var first = game.Exchanges[0];
                        Require(game.Current == first.Giver && game.Exchanges.All(exchange => exchange.Returned.HasValue), "贡还完成后领出者错误");
                        Require(game.Exchanges.All(exchange => game.Hand(exchange.Receiver).Contains(exchange.Gift)
                            && game.Hand(exchange.Giver).Contains(exchange.Returned!.Value)), "贡还必须真正转移实体牌");
                        coverage.Add(game.Exchanges.Count == 1 ? "单贡" : "双贡");
                        if (game.Exchanges.Count == 2 && first.Gift.Rank == game.Exchanges[1].Gift.Rank)
                        {
                            Require(first.Giver == Table.Next(first.Receiver), "双贡同点应由头游下家贡给头游");
                            coverage.Add("双贡同点");
                        }
                    }
                    continue;
                }
                var target = game.Target;
                var last = game.LastPlayer;
                var hand = game.Hand(seat).ToArray();
                var counts = Table.Seats.Select(s => game.Hand(s).Count).ToArray();
                var turn = new AiTurn(seat, hand, game.Level, target, last, counts);
                var play = AiPlayer.Choose(turn, CancellationToken.None) ?? AiPlayer.Fallback(turn);
                if (play is not null)
                {
                    Require(game.SubmitPlay(play), $"AI 出牌被拒绝：{game.Notice}，种子 {seed}");
                    Require(!game.Hand(seat).Any(card => play.Cards.Contains(card)), "已出实体牌仍留在手中");
                }
                else
                {
                    Require(game.Pass(), "跟牌应允许过牌");
                    if (game.Target is null)
                    {
                        Require(last.HasValue, "换圈前必须有跟牌目标");
                        var playedBy = last!.Value;
                        var expected = playedBy;
                        if (counts[(int)playedBy] == 0)
                        {
                            expected = Table.Partner(playedBy);
                            Require(counts[(int)expected] > 0, "两名队友均出完时本副应已结算");
                            coverage.Add("接风");
                        }
                        if (counts.Count(count => count == 0) == 2) coverage.Add("两家出完后换圈");
                        Require(game.Current == expected, "换圈后领出者错误");
                    }
                    else Require(game.Target.Name == target?.Name && game.LastPlayer == last, "圈内过牌不能修改跟牌目标");
                }
            }
            Require(game is { Phase: Phase.MatchResult, Result.OverA: true } && game.LevelTeam == game.Result.WinningTeam && game.Level == 14,
                $"完整比赛未在本队 A 结束：种子 {seed}");
            Require(!game.NextDeal(), "过 A 后不能进入下一副");
            deals++;
        }
        var required = new[] { "升1", "升2", "升3", "封顶A", "对方A不能过", "本队A未过", "双贡抗贡", "单贡抗贡", "单贡", "双贡", "双贡同点", "接风", "两家出完后换圈" };
        Require(required.All(coverage.Contains), $"未覆盖：{string.Join("、", required.Except(coverage))}");
        Console.WriteLine($"模拟 48 场，共 {deals} 副");
    }

    private static void CheckPlanner()
    {
        var random = new Random(77);
        for (var round = 0; round < 300; round++)
        {
            var level = 2 + round % 13;
            var hand = CardRules.DealDeck(random).Take(5 + round % 23).ToArray();
            var plan = HandPlanner.Plan(hand, level);
            var used = plan.Groups.SelectMany(group => group.Cards).Select(card => card.Id).ToArray();
            Require(used.Length == hand.Length && used.Distinct().Count() == hand.Length && hand.All(card => used.Contains(card.Id)),
                $"拆牌必须恰好覆盖每张手牌：第 {round} 手");
            foreach (var group in plan.Groups)
                Require(CardRules.Interpret(group.Cards, level).Any(play => play.Kind == group.Kind && play.Power == group.Power),
                    $"拆出的 {group.Kind}/{group.Power} 不是合法牌型：第 {round} 手");
        }
        var straight = HandPlanner.Plan([C(3), C(4, Suit.Hearts), C(5), C(6, Suit.Clubs), C(7), C(9), C(9, Suit.Clubs)], 2);
        Require(straight.Groups.Any(group => group.Kind == Kind.Straight && group.Power == 7), "零散 3–7 应组成顺子");
        var bomb = HandPlanner.Plan([C(8), C(8, Suit.Clubs), C(8, Suit.Diamonds), C(8, Suit.Hearts), C(3), C(12)], 2);
        Require(bomb.Groups.Any(group => group.Kind == Kind.Bomb && group.Cards.Length == 4), "四张同点应保留为炸弹");
    }

    private static void CheckAiLevels()
    {
        // 1. 决策输入只含自己的手牌与公开信息。
        var members = typeof(AiTurn).GetProperties().Select(property => property.Name).Order().ToArray();
        string[] allowed = ["Budget", "Exchanges", "Finished", "Hand", "History", "Level", "LevelTeam", "Levels", "Passes",
            "PreviousPlayer", "Remaining", "Seat", "Skill", "Target"];
        Require(members.SequenceEqual(allowed.Order()), $"AiTurn 只能包含自己的手牌与公开信息：{string.Join("、", members)}");
        var leak = new MatchSession(new Random(5));
        for (var i = 0; i < 9; i++)
        {
            var observed = AiPlayer.Observe(leak, AiLevel.Advanced);
            Require(observed.Hand.OrderBy(card => card.Id).SequenceEqual(leak.Hand(leak.Current).OrderBy(card => card.Id)), "AI 只能拿到自己的手牌");
            Require(observed.History.Where(record => record.Play is not null).SelectMany(record => record.Play!.Cards)
                .All(card => Table.Seats.All(seat => !leak.Hand(seat).Contains(card))), "历史中只能有已打出的牌");
            var move = AiPlayer.Choose(observed with { Skill = AiLevel.Intermediate }, CancellationToken.None);
            if (move is not null) leak.SubmitPlay(move); else leak.Pass();
        }
        var probe = AiPlayer.Observe(leak, AiLevel.Advanced, new AiBudget(60000, 60, 1, 11));
        var first = AiPlayer.Choose(probe, CancellationToken.None);
        var second = AiPlayer.Choose(probe, CancellationToken.None);
        Require(first?.Name == second?.Name && (first is null || first.Cards.SequenceEqual(second!.Cards)), "固定种子时高级 AI 决策必须可复现");
        Console.WriteLine("通过：AI 只读取自己的手牌与公开出牌、贡还牌和张数");

        // 2. 三档 AI 在完整比赛中始终合法，贡还牌也可正确提交。
        var fast = new AiBudget(25, 400, 2);
        foreach (var (team0, team1, matches, maxDeals) in new[]
        {
            (AiLevel.Intermediate, AiLevel.Basic, 6, 40),
            (AiLevel.Advanced, AiLevel.Intermediate, 1, 3)
        })
            for (var seed = 0; seed < matches; seed++)
            {
                var game = new MatchSession(new Random(1000 + seed));
                var deals = 0;
                for (var step = 0; step < 20000 && game.Phase != Phase.MatchResult && deals < maxDeals; step++)
                {
                    var skill = Table.Team(game.Current) == 0 ? team0 : team1;
                    switch (game.Phase)
                    {
                        case Phase.DealResult:
                            deals++;
                            Require(game.NextDeal(), "无法进入下一副");
                            break;
                        case Phase.Tribute or Phase.ReturnTribute:
                            var card = AiPlayer.ChooseExchange(game, skill);
                            Require(game.EligibleExchangeCards().Contains(card) && game.SubmitExchange(card), $"{skill} 贡还牌不合法");
                            break;
                        default:
                            var turn = AiPlayer.Observe(game, skill, fast);
                            var move = AiPlayer.Choose(turn, CancellationToken.None);
                            if (move is null && turn.Target is null) throw new InvalidOperationException($"{skill} 领出时没有出牌");
                            if (move is not null) Require(game.SubmitPlay(move), $"{skill} 出牌被拒绝：{move.Name}，{game.Notice}");
                            else Require(game.Pass(), $"{skill} 过牌被拒绝");
                            break;
                    }
                }
                Require(game.Phase == Phase.MatchResult || deals >= maxDeals, $"{team0} 对 {team1} 的比赛没有推进");
            }
        Console.WriteLine("通过：基础、中级、高级 AI 的出牌、过牌与贡还牌全部合法");

        // 3. 高级 AI 在默认预算下按时给出决策；中级 AI 远低于 UI 时限。
        var opening = new MatchSession(new Random(42));
        var clock = Stopwatch.StartNew();
        var lead = AiPlayer.Choose(AiPlayer.Observe(opening, AiLevel.Advanced), CancellationToken.None);
        var advancedMs = clock.ElapsedMilliseconds;
        Require(lead is not null && opening.SubmitPlay(lead), "高级 AI 开局领出不合法");
        Require(advancedMs <= AiBudget.Default.ThinkMilliseconds + 400, $"高级 AI 思考 {advancedMs}ms，超过约 1.5 秒上限");
        clock.Restart();
        var reply = AiPlayer.Choose(AiPlayer.Observe(opening, AiLevel.Intermediate), CancellationToken.None);
        var intermediateMs = clock.ElapsedMilliseconds;
        Require(reply is null || opening.SubmitPlay(reply), "中级 AI 跟牌不合法");
        Require(intermediateMs < AiPlayer.DecisionTimeout(AiLevel.Intermediate).TotalMilliseconds / 2, $"中级 AI 用时 {intermediateMs}ms 过长");
        using (var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(30)))
        {
            var cancelled = false;
            try { AiPlayer.Choose(AiPlayer.Observe(new MatchSession(new Random(42)), AiLevel.Advanced, new AiBudget(60000)), cancel.Token); }
            catch (OperationCanceledException) { cancelled = true; }
            Require(cancelled, "高级 AI 必须响应取消");
        }
        Console.WriteLine($"通过：高级 AI 开局思考 {advancedMs}ms（上限约 1.5 秒），中级 AI {intermediateMs}ms，且可随时取消");

        // 4. 难度设置：默认中级，持久化，非法内容回退。
        var path = Path.Combine(AppContext.BaseDirectory, "ai-skill-check.txt");
        File.WriteAllText(path, "Expert");
        Require(new AiSkillSettings(path).Level == AiLevel.Intermediate, "损坏的难度设置应回退为中级");
        File.WriteAllText(path, "2");
        Require(new AiSkillSettings(path).Level == AiLevel.Intermediate, "数字难度设置不应被解析");
        Require(new AiSkillSettings(path).SetLevel(AiLevel.Advanced) && new AiSkillSettings(path).Level == AiLevel.Advanced, "难度应可保存并重新读取");
        var shared = new AiSkillSettings(path);
        using var table = new GameViewModel(() => { }, () => { }, new Random(3), skill: shared);
        table.AiSkill = AiLevel.Basic;
        Require(table.DealSkill == AiLevel.Advanced && table.HasPendingSkill && shared.Level == AiLevel.Basic, "牌局中修改难度应从下一副生效");
        Console.WriteLine("通过：难度默认中级、可保存，牌局中修改从下一副生效");
    }

    private static DealResult PlayDeal(int seed, Func<Seat, AiLevel> skillOf, AiBudget budget)
    {
        var game = new MatchSession(new Random(seed));
        while (game.Phase == Phase.Playing)
        {
            var turn = AiPlayer.Observe(game, skillOf(game.Current), budget);
            var move = AiPlayer.Choose(turn, CancellationToken.None) ?? AiPlayer.Fallback(turn);
            if (move is null) Require(game.Pass(), "强度测试过牌失败");
            else Require(game.SubmitPlay(move), "强度测试出牌失败");
        }
        return game.Result!;
    }

    /// <summary>复式对比：同一副牌两队交换 AI 档位各打一次，抵消牌运。</summary>
    private static void CheckStrength(int deals)
    {
        var budget = new AiBudget(int.TryParse(Environment.GetEnvironmentVariable("GUANDAN_CHECK_AI_MS"), out var ms) ? ms : 150);
        foreach (var (strong, weak) in new[] { (AiLevel.Intermediate, AiLevel.Basic), (AiLevel.Advanced, AiLevel.Intermediate) })
        {
            var clock = Stopwatch.StartNew();
            int wins = 0, total = 0, score = 0;
            for (var seed = 0; seed < deals; seed++)
                for (var strongTeam = 0; strongTeam < 2; strongTeam++)
                {
                    var team = strongTeam;
                    var result = PlayDeal(5000 + seed, seat => Table.Team(seat) == team ? strong : weak, budget);
                    total++;
                    if (result.WinningTeam == team) { wins++; score += result.EarnedSteps; }
                    else score -= result.EarnedSteps;
                }
            Console.WriteLine($"强度：{strong} 对 {weak}，{total} 副复式，胜率 {100.0 * wins / total:F1}%，" +
                $"平均每副净升级 {(double)score / total:+0.00;-0.00}，用时 {clock.Elapsed.TotalSeconds:F0}s");
        }
    }

    private static void VerifyHands(MatchSession game)
    {
        Require(Table.Seats.All(seat => game.Hand(seat).Count == 27), "发牌与贡还两侧都应为 27 张");
        Require(Table.Seats.SelectMany(seat => game.Hand(seat)).Select(card => card.Id).Distinct().Count() == 108, "不应丢牌或复制牌");
    }

    private static void CheckViews()
    {
        var app = new App();
        app.InitializeComponent();
        CheckCardRendering();
        var window = new MainWindow();
        var root = (ContentControl)window.Content;
        var main = (MainViewModel)window.DataContext;
        Layout(root);
        Require(Find<Button>(root, button => Equals(button.Content, "开始游戏"))?.Command == main.StartCommand, "主菜单未绑定开始按钮");
        var menuSkill = Find<ListBox>(root, list => list.Name == "SkillPicker");
        Require(menuSkill is not null && menuSkill.Items.Count == 3 && Equals(menuSkill.SelectedValue, main.AiSkill)
            && menuSkill.Items.Cast<AiSkillOption>().Select(option => option.Name).SequenceEqual(["基础", "中级", "高级"]), "主菜单应提供三档 AI 智能");
        SavePreview(app, root, "menu-preview.png");
        main.StartCommand.Execute(null);
        Layout(root);
        var game = (GameViewModel)main.CurrentView;
        Require(Find<GameView>(root, _ => true) is not null && game.Hand.Count == 27 && game.Level == "2", "牌桌未初始化");
        Require(Find<HandPanel>(root, panel => panel.Children.Count == 27) is not null, "手牌面未生成");
        Require(Find<ComboBox>(root, box => box.Name == "SkillPicker") is { Items.Count: 3 } tableSkill && Equals(tableSkill.SelectedValue, game.AiSkill),
            "牌桌应提供 AI 智能档位");
        Require(Find<CardTile>(root, card => card.RankText == game.Hand[0].RankText && card.Symbol == game.Hand[0].Symbol) is not null, "手牌面绑定未生效");
        var tile = game.Hand.First();
        Require(Find<Button>(root, button => ReferenceEquals(button.CommandParameter, tile) && button.Command == game.SelectCardCommand) is not null, "手牌选择命令未绑定");
        if (Environment.GetEnvironmentVariable("GUANDAN_CHECK_UI_PREVIEW") == "1")
        {
            // 未显示的 Window 会按无限宽度重新测量内容，这里单独按窗口尺寸排版牌桌再截图。
            var standalone = new GameView { DataContext = game, FontFamily = window.FontFamily, FontSize = window.FontSize };
            standalone.SetResourceReference(Control.ForegroundProperty, "TextBrush");
            Layout(standalone);
            SavePreview(app, standalone, "table-preview.png");
        }
        game.HomeCommand.Execute(null);
        Require(game.IsLeaving, "退出确认没有出现");
        game.CancelLeaveCommand.Execute(null);
        Require(!game.IsLeaving && ReferenceEquals(game, main.CurrentView) && game.Hand.Count == 27, "取消退出改变了牌局");
        game.HomeCommand.Execute(null);
        game.ConfirmLeaveCommand.Execute(null);
        Require(ReferenceEquals(main, main.CurrentView), "确认后未返回菜单");
        main.StartCommand.Execute(null);
        var fresh = (GameViewModel)main.CurrentView;
        Require(!ReferenceEquals(game, fresh) && fresh.OurLevel == "2" && fresh.TheirLevel == "2" && !fresh.HasExchangeSummary, "重开未重置");
        main.Stop();

        var humanLead = Enumerable.Range(0, 48).First(seed => new MatchSession(new Random(seed)).Current == Seat.Player);
        using var play = new GameViewModel(() => { }, () => { }, new Random(humanLead));
        Require(!play.PassCommand.CanExecute(null) && !play.PlayCommand.CanExecute(null), "领出时不能过牌或提交空牌");
        foreach (var card in play.Hand.Where(item => !item.IsWild).GroupBy(item => item.Card.Rank).Select(group => group.First()).Take(2))
            play.SelectCardCommand.Execute(card);
        Require(!play.PlayCommand.CanExecute(null) && play.SelectionNote == "不是有效牌型", "异点两张不是有效牌型");
        play.PlayCommand.Execute(null);
        Require(play.Hand.Count == 27 && play.CanSelect, "非法出牌不能扣牌或轮转");
        play.ClearCommand.Execute(null);
        Require(play.Hand.All(card => !card.IsSelected), "清空未取消选牌");
        play.HintCommand.Execute(null);
        var selected = play.Hand.Count(card => card.IsSelected);
        Require(selected > 0 && play.Hand.Count == 27 && !play.HasPlayedCards, "提示只能选牌");
        play.PlayCommand.Execute(null);
        if (play.IsChoiceOpen) play.ChooseCommand.Execute(play.Choices[0]);
        Require(play.Hand.Count == 27 - selected && play.HasPlayedCards && !play.CanSelect, "合法出牌必须扣牌并轮转");
        play.Dispose();
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        try
        {
            var check = CheckAiPresentation();
            var frame = new DispatcherFrame();
            check.GetAwaiter().OnCompleted(() => frame.Continue = false);
            if (!check.IsCompleted) Dispatcher.PushFrame(frame);
            check.GetAwaiter().GetResult();
        }
        finally { SynchronizationContext.SetSynchronizationContext(previousContext); }
        app.Shutdown();
    }

    private static void SavePreview(Application app, FrameworkElement root, string name)
    {
        if (Environment.GetEnvironmentVariable("GUANDAN_CHECK_UI_PREVIEW") != "1") return;
        var canvas = new DrawingVisual();
        using (var drawing = canvas.RenderOpen())
        {
            var frame = new Rect(0, 0, 1200, 820);
            drawing.DrawRectangle((Brush)app.FindResource("WindowBrush"), null, frame);
            drawing.DrawRectangle(new VisualBrush(root) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null, frame);
        }
        var bitmap = new RenderTargetBitmap(1200, 820, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(canvas);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(AppContext.BaseDirectory, name));
        png.Save(file);
    }

    private static async Task CheckAiPresentation()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "ai-pause-check.txt");
        Require(new AiPaceSettings(path).SetSeconds(5) && new AiPaceSettings(path).Seconds == 5, "最大档 5 秒应可保存并重新读取");
        var pace = new AiPaceSettings(path);
        Require(!pace.SetSeconds(0.5) && !pace.SetSeconds(-1) && !pace.SetSeconds(6) && pace.Seconds == 5,
            "只允许 0–5 秒整数档，非法值不能覆盖当前设置");
        File.WriteAllText(path, "2.5");
        Require(new AiPaceSettings(path).Seconds == 1, "旧版半秒档位应恢复默认值");
        File.WriteAllText(path, "无效");
        Require(new AiPaceSettings(path).Seconds == 1, "损坏的设置应恢复默认");

        var beforePlayer = Enumerable.Range(0, 48).First(value => new MatchSession(new Random(value)).Current == Seat.Left);
        var beforeAi = Enumerable.Range(0, 48).First(value => new MatchSession(new Random(value)).Current == Seat.Right);
        await CheckFlightAndWait(beforePlayer, Seat.Left, 5, 0);
        await CheckFlightAndWait(beforeAi, Seat.Right, 1, 1);
        await CheckFlightAndWait(beforeAi, Seat.Right, 0, 0);
        await CheckAiPassBadge();
        Console.WriteLine("通过：WPF 卡牌飞行动画、AI 过牌徽标、仅 AI 之间停顿、玩家回合立即解锁和设置持久化");
    }

    private static async Task CheckAiPassBadge()
    {
        var skill = AiSkillSettings.DefaultLevel;
        var seed = Enumerable.Range(0, 1000).First(value =>
        {
            var session = new MatchSession(new Random(value));
            if (session.Current != Seat.Right) return false;
            var lead = AiPlayer.Choose(AiPlayer.Observe(session, skill), CancellationToken.None);
            if (lead is null || !session.SubmitPlay(lead) || session.Current != Seat.Partner) return false;
            if (AiPlayer.Choose(AiPlayer.Observe(session, skill), CancellationToken.None) is not null || !session.Pass()) return false;
            return session.Current == Seat.Left && AiPlayer.Choose(AiPlayer.Observe(session, skill), CancellationToken.None) is null;
        });

        using var model = new GameViewModel(() => { }, () => { }, new Random(seed)) { AiPauseSeconds = 0 };
        var view = new GameView { DataContext = model };
        Layout(view);
        var left = (ContentControl)view.FindName("LeftSeat");
        static bool IsPassBadge(TextBlock text) => text.Text == "过牌" && text.Parent is Border { Visibility: Visibility.Visible };
        Require(Find<TextBlock>(left, IsPassBadge) is null, "未过牌的座位不能显示过牌徽标");
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        model.PropertyChanged += (_, _) => { if (model.CanSelect) ready.TrySetResult(); };
        model.Begin();
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(4));
        Layout(view);
        var badge = Find<TextBlock>(left, IsPassBadge);
        Require(badge is not null && System.Windows.Automation.AutomationProperties.GetName(badge) == $"{model.Left.Name}过牌",
            "左家 AI 过牌后必须在对应座位显示独立徽标");
        Require(model.HasPlayedCards && model.Left.Remaining == 27 && model.CanSelect, "过牌提示不能清除上一手牌、扣牌或阻止玩家操作");
    }

    private static async Task CheckFlightAndWait(int seed, Seat seat, double seconds, double expectedWait)
    {
        using var model = new GameViewModel(() => { }, () => { }, new Random(seed));
        var source = SeatTile(seat);
        var nextSeat = Table.Next(seat);
        var next = SeatTile(nextSeat);
        SeatTileModel SeatTile(Seat position) => position switch
        {
            Seat.Player => model.Player, Seat.Left => model.Left, Seat.Right => model.Right, _ => model.Partner
        };
        var view = new GameView { DataContext = model };
        Layout(view);
        var choice = (ComboBox)view.FindName("PacePicker");
        Require(choice is not null && choice.Items.Cast<double>().SequenceEqual(new double[] { 0, 1, 2, 3, 4, 5 }),
            "牌桌只应提供 0–5 秒整数档位");
        choice!.SelectedItem = seconds;
        Require(model.AiPauseSeconds == seconds, "改动停顿没有绑定到牌局设置");
        var animate = model.PlayAiAnimation!;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watch = new Stopwatch();
        var acted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Stopwatch? thinking = null;
        model.PropertyChanged += (_, _) =>
        {
            if (!watch.IsRunning) return;
            if (thinking is null && next.IsCurrent && !source.IsCurrent)
                thinking = Stopwatch.StartNew();
            else if (thinking is not null && !next.IsCurrent)
                acted.TrySetResult();
            if (next.IsCurrent && (nextSeat != Seat.Player || model.CanSelect))
                ready.TrySetResult();
        };
        model.PlayAiAnimation = async (actingSeat, token) =>
        {
            if (actingSeat != seat)
            {
                acted.TrySetResult();
                await animate(actingSeat, token);
                return;
            }
            try
            {
                Require(!source.IsCurrent && !next.IsCurrent, "出完牌后应回到待机，停顿开始前下一位还不能思考");
                Require(model.HasPlayedCards && !model.CanSelect && !model.HintCommand.CanExecute(null), "动画期间不能抢先行动");
                var strip = (ItemsControl)view.FindName("PlayedCardStrip");
                var animation = animate(actingSeat, token);
                Require(strip.RenderTransform is TransformGroup group && group.Children[1] is TranslateTransform,
                    "桌面只更新了牌面，没有启动移动动画");
                started.TrySetResult();
                await animation;
                Require(strip.RenderTransform.Value.IsIdentity, "卡牌未落到桌心");
                watch.Start();
                finished.TrySetResult();
            }
            catch (Exception error)
            {
                started.TrySetException(error);
                finished.TrySetException(error);
                acted.TrySetException(error);
            }
        };
        model.Begin();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(4));
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(4));
        if (expectedWait > 0)
        {
            await acted.Task.WaitAsync(TimeSpan.FromSeconds(expectedWait + 3));
            Require(thinking is not null && !source.IsCurrent, "停顿一开始，下一位 AI 就应该进入思考");
            var thought = thinking ?? throw new InvalidOperationException("下一位 AI 没有进入思考");
            Require(thought.Elapsed.TotalSeconds >= expectedWait - 0.045, "下一位 AI 亮出行动早于思考停顿");
        }
        else
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Require(watch.ElapsedMilliseconds < 200, "轮到玩家或设置为 0 秒时不应增加停顿");
        }
    }

    private static void CheckCardRendering()
    {
        var hand = new HandPanel();
        for (var index = 0; index < 27; index++)
            hand.Children.Add(new CardTile { IsInHand = true, RankText = "10", Symbol = "♥", IsRed = true, IsWild = index == 0 });
        var size = new Size(932, 123);
        hand.Measure(size);
        hand.Arrange(new Rect(size));
        hand.UpdateLayout();
        var first = (CardTile)hand.Children[0];
        var second = (CardTile)hand.Children[1];
        var rank = (TextBlock)first.FindName("RankIndex");
        var suit = (System.Windows.Shapes.Path)first.FindName("SuitIndex");
        var wild = (Border)first.FindName("WildBadge");
        var overlap = second.TranslatePoint(new Point(), hand).X - first.TranslatePoint(new Point(), hand).X;
        Require(rank.Text == "10" && rank.FontSize >= 18 && TextOptions.GetTextFormattingMode(rank) == TextFormattingMode.Display,
            "双位数点数要用原生清晰排版");
        Require(rank.TranslatePoint(new Point(rank.ActualWidth, 0), first).X <= overlap && wild.TranslatePoint(new Point(wild.ActualWidth, 0), first).X <= overlap,
            "27 张手牌在窄窗口叠放时不能遮住双位数或配牌标记");
        Require(suit.Data is not null && wild.Visibility == Visibility.Visible && Find<Viewbox>(first, _ => true) is null,
            "花色应为矢量且牌面不能整体缩放");

        foreach (var dpi in new[] { 96, 144 })
        {
            var px = dpi / 96.0;
            var width = (int)Math.Ceiling(size.Width * px);
            var height = (int)Math.Ceiling(size.Height * px);
            var bitmap = new RenderTargetBitmap(width, height, dpi, dpi, PixelFormats.Pbgra32);
            bitmap.Render(hand);
            var pixels = new byte[width * height * 4];
            bitmap.CopyPixels(pixels, width * 4, 0);
            var darkRed = 0;
            var edgeTones = new HashSet<int>();
            for (var y = (int)(22 * px); y < 52 * px; y++)
                for (var x = (int)(6 * px); x < 29 * px; x++)
                {
                    var i = (y * width + x) * 4;
                    if (pixels[i + 3] != 255 || pixels[i + 2] < pixels[i + 1] + 25) continue;
                    darkRed++;
                    edgeTones.Add(pixels[i + 1]);
                }
            Require(darkRed > 80 && edgeTones.Count >= 5, $"{dpi} DPI 实际渲染缺少红色角标或平滑边缘");
        }
        Console.WriteLine("通过：27 张紧密叠牌可读性、矢量花色及 96/144 DPI 离屏渲染");
    }

    private static void Layout(FrameworkElement element)
    {
        element.Measure(new Size(1200, 820));
        element.Arrange(new Rect(0, 0, 1200, 820));
        element.UpdateLayout();
    }

    private static T? Find<T>(DependencyObject root, Func<T, bool> where) where T : DependencyObject
    {
        if (root is T item && where(item)) return item;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (Find(VisualTreeHelper.GetChild(root, i), where) is { } child) return child;
        return null;
    }
}
