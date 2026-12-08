using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Threading;
using Guandan.Models;
using Guandan.Services;

namespace Guandan.ViewModels;

public sealed class CardTileModel(Card card, int level) : ObservableObject
{
    private bool _selected;
    private bool _revealed = true;
    public Card Card { get; } = card;
    public string RankText => Card.RankText;
    public string Symbol => Card.Symbol;
    public string Label => IsWild ? $"{Card.Label}，逢人配" : Card.Label;
    public bool IsRed => Card.IsRed;
    public bool IsWild => Card.IsWild(level);
    public bool IsJoker => Card.IsJoker;
    public bool IsSelected { get => _selected; set => SetProperty(ref _selected, value); }
    public bool IsRevealed { get => _revealed; set => SetProperty(ref _revealed, value); }
}

public sealed class SeatTileModel(Seat seat) : ObservableObject
{
    private int _remaining;
    private bool _isCurrent;
    private bool _emphasizeLow = true;
    private string _action = "";
    public string Name => Table.SeatName(seat);
    public string Badge => seat switch { Seat.Player => "你", Seat.Partner => "盟", Seat.Right => "右", _ => "左" };
    public string Team => seat is Seat.Player or Seat.Partner ? "己方" : "对手";
    public bool IsAi => seat != Seat.Player;
    public bool IsAlly => seat == Seat.Partner;
    public string Figure => seat.ToString();
    public int Remaining { get => _remaining; set { if (SetProperty(ref _remaining, value)) OnPropertyChanged(nameof(IsLow)); } }
    public bool EmphasizeLow
    {
        get => _emphasizeLow;
        set { if (SetProperty(ref _emphasizeLow, value)) OnPropertyChanged(nameof(IsLow)); }
    }
    public bool IsLow => EmphasizeLow && Remaining is > 0 and <= 10;
    public string Action { get => _action; set => SetProperty(ref _action, value); }
    public bool IsCurrent { get => _isCurrent; set => SetProperty(ref _isCurrent, value); }
}

public sealed class GameViewModel : ObservableObject, IDisposable
{
    private readonly MatchSession _session;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SeatTileModel[] _seats = Table.Seats.Select(seat => new SeatTileModel(seat)).ToArray();
    private readonly Action _goHome;
    private readonly Action _restart;
    private readonly AiPaceSettings _pace;
    private readonly AiSkillSettings _skill;
    private AiLevel _dealSkill;
    private string _skillWarning = "";
    private bool _disposed;
    private bool _leaving;
    private bool _aiRunning;
    private Seat? _presentingSeat;
    private bool _pausedThink;
    private string _paceWarning = "";

    public Func<Seat, CancellationToken, Task>? PlayAiAnimation { get; set; }
    public IReadOnlyList<double> AiPauseChoices => AiPaceSettings.Choices;
    public double AiPauseSeconds
    {
        get => _pace.Seconds;
        set
        {
            if (value == _pace.Seconds || !AiPaceSettings.Choices.Contains(value)) return;
            _paceWarning = _pace.SetSeconds(value) ? "" : "当前停顿已生效，但未能保存设置。";
            OnPropertyChanged(nameof(AiPauseSeconds));
            OnPropertyChanged(nameof(AiPauseTooltip));
        }
    }
    public string AiPauseTooltip => _paceWarning.Length != 0 ? _paceWarning
        : "两位 AI 之间的停顿是下一家的思考时间，过牌也会先思考。轮到你时，出牌动画结束即可操作。";
    public IReadOnlyList<AiSkillOption> AiSkillChoices => AiSkillOption.All;
    /// <summary>三家 AI 共用的智能档位；牌局中修改从下一副开始生效。</summary>
    public AiLevel AiSkill
    {
        get => _skill.Level;
        set
        {
            if (value == _skill.Level) return;
            _skillWarning = _skill.SetLevel(value) ? "" : "设置已在本场生效，但未能保存。";
            OnPropertyChanged(nameof(AiSkill));
            OnPropertyChanged(nameof(HasPendingSkill));
            OnPropertyChanged(nameof(AiSkillTooltip));
        }
    }
    public AiLevel DealSkill => _dealSkill;
    public bool HasPendingSkill => _skill.Level != _dealSkill;
    public string AiSkillTooltip => _skillWarning.Length != 0 ? _skillWarning : HasPendingSkill
        ? $"本副仍为{AiSkillOption.Of(_dealSkill).Name}，下一副起改为{AiSkillOption.Of(_skill.Level).Name}。"
        : $"{AiSkillOption.Of(_dealSkill).Description}更改从下一副开始生效。";
    private int _lastDeal;
    private int _revealedCards = 27;
    private bool _isDealing;
    private bool _hinting;
    private Play? _lastDisplay;
    private IReadOnlyList<Play> _valid = [];
    private string _selectionNote = "";

    public SeatTileModel Player => _seats[(int)Seat.Player];
    public SeatTileModel Right => _seats[(int)Seat.Right];
    public SeatTileModel Partner => _seats[(int)Seat.Partner];
    public SeatTileModel Left => _seats[(int)Seat.Left];
    public ObservableCollection<CardTileModel> Hand { get; } = [];
    public ObservableCollection<CardTileModel> PlayedCards { get; } = [];
    public ObservableCollection<Play> Choices { get; } = [];
    public ObservableCollection<string> Activity { get; } = [];
    public bool IsPlaying => _session.Phase == Phase.Playing;
    public bool IsExchange => _session.Phase is Phase.Tribute or Phase.ReturnTribute;
    public bool IsResult => _presentingSeat is null && _session.Phase is Phase.DealResult or Phase.MatchResult;
    public bool IsMatchOver => IsResult && _session.Phase == Phase.MatchResult;
    public bool CanNextDeal => IsResult && _session.Phase == Phase.DealResult;
    public bool IsLeaving => _leaving;
    public bool IsDealing => _isDealing;
    public bool IsChoiceOpen => Choices.Count > 0;
    public bool CanSelect => HumanTurn && !IsChoiceOpen && !_leaving && !_hinting;
    public bool IsPlayerTurn => HumanTurn;
    public bool HasPlayedCards => _lastDisplay is not null;
    public bool HasExchangeSummary => _session.Resisted || _session.Exchanges.Count > 0;
    public string ExchangeSummary => _session.Resisted ? "本副抗贡 · 应进贡的一方持有两张大王" : string.Join("  ｜  ",
        _session.Exchanges.Select(exchange =>
            $"{Table.SeatName(exchange.Giver)} → {Table.SeatName(exchange.Receiver)}：贡 {exchange.Gift.Label} / {(exchange.Returned is { } card ? $"还 {card.Label}" : "待还牌")}"));
    public string DealLabel => $"第 {_session.DealNumber:00} 副";
    public string Level => Card.RankName(_session.Level);
    public string OurLevel => IsMatchOver && _session.Result?.WinningTeam == 0 ? "过 A" : Card.RankName(_session.Levels[0]);
    public string TheirLevel => IsMatchOver && _session.Result?.WinningTeam == 1 ? "过 A" : Card.RankName(_session.Levels[1]);
    public string StageTitle => _session.Phase switch
    {
        Phase.Tribute => "进贡", Phase.ReturnTribute => "还贡", Phase.DealResult => "本副已结束", Phase.MatchResult => "整场已结束",
        _ when _session.Target is null => "自由领出", _ => "跟牌中"
    };
    public string Notice => _isDealing ? "正在发牌，请稍候。" : _presentingSeat is not null ? "" :
        IsPlaying && _session.DisplayPlayer is { } player && player != Seat.Player &&
        _session.Notice.StartsWith($"{Table.SeatName(player)}打出", StringComparison.Ordinal)
            ? $"轮到{Table.SeatName(_session.Current)}。" : _session.Notice;
    public string CurrentLabel => _isDealing ? "发牌中" : _presentingSeat is { } seat ? Table.SeatName(seat) :
        !_leaving && HumanTurn ? "轮到你" : !IsResult ? $"{Table.SeatName(_session.Current)}行动中" : "已结算";
    public string BoardTitle => _isDealing ? "发牌" : _lastDisplay is null ? StageTitle : "";
    public string BoardDetail => _isDealing ? $"已发出 {_revealedCards} / 27 张" : _lastDisplay is { } play ? play.Mapping : Notice;
    public string SelectionHeading => $"已选 {Hand.Count(card => card.IsSelected)} 张";
    public string SelectionNote => _selectionNote;
    public string ExchangeButtonText => _session.Phase == Phase.Tribute ? "确认进贡" : "确认还牌";
    public string ResultTitle => _session.Result is { } result
        ? result.OverA ? $"{Table.TeamName(result.WinningTeam)}过 A" : $"{Table.TeamName(result.WinningTeam)}赢下本副"
        : "";
    public string ResultDetails => _session.Result is { } result
        ? $"{(result.OverA ? "整场胜利" : $"名次对应 +{result.EarnedSteps} 级")} · {Card.RankName(result.Before)} → {(result.OverA ? "过 A" : Card.RankName(result.After))}   |   我方 {OurLevel} / 对手 {TheirLevel} · {DealLabel}"
        : "";
    public string ResultPlaces => _session.Result is { } result
        ? string.Join("  /  ", result.FinishOrder.Select((seat, i) => $"{(result.Sweep && i >= 2 ? "双下" : new[] { "头游", "二游", "三游", "末游" }[i])} · {Table.SeatName(seat)}"))
        : "";

    public ICommand SelectCardCommand { get; }
    public ICommand ClearCommand { get; }
    public ICommand PlayCommand { get; }
    public ICommand ChooseCommand { get; }
    public ICommand CancelChoiceCommand { get; }
    public ICommand PassCommand { get; }
    public ICommand HintCommand { get; }
    public ICommand ExchangeCommand { get; }
    public ICommand NextCommand { get; }
    public ICommand RestartCommand { get; }
    public ICommand HomeCommand { get; }
    public ICommand CancelLeaveCommand { get; }
    public ICommand ConfirmLeaveCommand { get; }

    private bool HumanTurn => !_disposed && !_isDealing && _presentingSeat is null && (IsPlaying || IsExchange) && _session.Current == Seat.Player;
    private bool IsAiTurn => !_disposed && !_leaving && _presentingSeat is null && (IsPlaying || IsExchange) && _session.Current != Seat.Player;

    public GameViewModel(Action goHome, Action restart, Random? random = null, AiPaceSettings? pace = null, AiSkillSettings? skill = null)
    {
        _session = new MatchSession(random);
        _goHome = goHome;
        _restart = restart;
        _pace = pace ?? new AiPaceSettings();
        _skill = skill ?? new AiSkillSettings();
        _dealSkill = _skill.Level;
        SelectCardCommand = new RelayCommand(arg => Toggle((CardTileModel)arg!), arg => CanSelect && arg is CardTileModel card
            && (!IsExchange || _session.EligibleExchangeCards().Contains(card.Card)));
        ClearCommand = new RelayCommand(() => Clear(), () => CanSelect && Hand.Any(card => card.IsSelected));
        PlayCommand = new RelayCommand(PlaySelected, () => CanSelect && IsPlaying && _valid.Count > 0);
        ChooseCommand = new RelayCommand(arg => Submit((Play)arg!), arg => HumanTurn && !_leaving && arg is Play choice && Choices.Contains(choice));
        CancelChoiceCommand = new RelayCommand(() => { Choices.Clear(); Notify(); }, () => IsChoiceOpen && !_leaving);
        PassCommand = new RelayCommand(Pass, () => CanSelect && IsPlaying && _session.Target is not null);
        HintCommand = new RelayCommand(Hint, () => CanSelect && IsPlaying);
        ExchangeCommand = new RelayCommand(Exchange, () => CanSelect && IsExchange && Hand.Any(card => card.IsSelected));
        NextCommand = new RelayCommand(Next, () => !_leaving && CanNextDeal);
        RestartCommand = new RelayCommand(_restart, () => !_leaving && IsMatchOver);
        HomeCommand = new RelayCommand(RequestHome, () => !_leaving);
        CancelLeaveCommand = new RelayCommand(CancelLeave, () => _leaving);
        ConfirmLeaveCommand = new RelayCommand(_goHome, () => _leaving);
        Refresh();
    }

    public void Begin() => _ = DealThenPlayAsync();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private void Toggle(CardTileModel card)
    {
        var selected = !card.IsSelected;
        if (IsExchange) foreach (var item in Hand) item.IsSelected = false;
        card.IsSelected = selected;
        Evaluate();
    }

    private void Clear(bool notify = true)
    {
        foreach (var item in Hand) item.IsSelected = false;
        Choices.Clear();
        if (notify) Evaluate();
    }

    private void Evaluate(string? suggestion = null)
    {
        var selected = Hand.Where(card => card.IsSelected).Select(card => card.Card).ToArray();
        _valid = [];
        if (_isDealing) _selectionNote = "正在发牌。";
        else if (!HumanTurn) _selectionNote = "等待其他座位行动。";
        else if (IsExchange) _selectionNote = selected.Length == 0 ? "只可选规则允许的牌。" : $"将交出 {selected[0].Label}";
        else if (selected.Length == 0) _selectionNote = _session.Target is null ? "请选择任意合法牌型领出。" : "请选择能压过上一手的牌，或过牌。";
        else
        {
            var interpretations = CardRules.Interpret(selected, _session.Level);
            _valid = interpretations.Where(play => CardRules.Beats(play, _session.Target)).ToArray();
            _selectionNote = _valid.Count switch
            {
                1 => _valid[0].Name, > 1 => $"有 {_valid.Count} 种合法出法",
                _ when interpretations.Count == 0 => "不是有效牌型", _ => "压不过上一手"
            };
        }
        if (suggestion is not null) _selectionNote = suggestion;
        Notify();
    }

    private void PlaySelected()
    {
        if (_valid.Count == 1) Submit(_valid[0]);
        else if (_valid.Count > 1)
        {
            foreach (var play in _valid) Choices.Add(play);
            Notify();
        }
    }

    private void Submit(Play play)
    {
        if (!_session.SubmitPlay(play)) { Evaluate("当前无法提交这组牌，请重新选牌。"); return; }
        TrackPlay(Seat.Player, play);
        CompleteTurn();
    }

    private void Pass()
    {
        if (!_session.Pass()) return;
        Track(Seat.Player, "过牌");
        CompleteTurn();
    }

    /// <summary>提示与牌桌中级 AI 使用同一套决策，只选牌或建议过牌，不自动提交。</summary>
    private void Hint()
    {
        if (_hinting || _disposed || !CanSelect || !IsPlaying) return;
        var input = AiPlayer.Observe(_session, AiLevel.Intermediate);
        _hinting = true;
        _selectionNote = "提示思考中…";
        Notify();
        Play? move = null;
        var apply = false;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            deadline.CancelAfter(AiPlayer.DecisionTimeout(AiLevel.Intermediate));
            var token = deadline.Token;
            var task = Task.Run(() => AiPlayer.Choose(input, token));
            var frame = new DispatcherFrame();
            task.ContinueWith(
                _ => _dispatcher.BeginInvoke(() => frame.Continue = false),
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
            if (!task.IsCompleted) Dispatcher.PushFrame(frame);
            try { move = task.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) when (!_lifetime.IsCancellationRequested)
            {
                move = AiPlayer.Fallback(input);
            }
            catch (OperationCanceledException) { return; }
            apply = !_disposed && HumanTurn && IsPlaying;
        }
        finally { _hinting = false; }
        if (!apply) { Notify(); return; }
        if (move is null && input.Target is null) move = AiPlayer.Fallback(input);
        ShowHint(move);
    }

    private void ShowHint(Play? suggestion)
    {
        if (suggestion is null)
        {
            foreach (var item in Hand) item.IsSelected = false;
            var beaten = CardRules.LegalPlays(_session.Hand(Seat.Player), _session.Level, _session.Target).Any();
            Evaluate(beaten ? "提示：建议过牌，确认后才会过牌。" : "无牌可压");
            return;
        }
        var ids = suggestion.Cards.Select(card => card.Id).ToHashSet();
        foreach (var item in Hand) item.IsSelected = ids.Contains(item.Card.Id);
        Evaluate($"提示：{suggestion.Name}，确认后才会出牌。");
    }

    private void Exchange()
    {
        var phase = _session.Phase;
        var card = Hand.First(item => item.IsSelected).Card;
        if (!_session.SubmitExchange(card)) return;
        Track(Seat.Player, phase == Phase.Tribute ? "已进贡" : "已还贡");
        CompleteTurn();
    }

    private void Next()
    {
        if (_session.NextDeal()) CompleteTurn();
    }

    private void RequestHome()
    {
        if (IsMatchOver) { _goHome(); return; }
        _leaving = true;
        Notify();
    }

    private void CancelLeave()
    {
        _leaving = false;
        Notify();
        PumpAi();
    }

    private void CompleteTurn()
    {
        Clear(false);
        var newDeal = _session.DealNumber != _lastDeal;
        Refresh();
        if (newDeal) _ = DealThenPlayAsync();
        else PumpAi();
    }

    /// <summary>按发牌顺序逐张亮出四家张数和自己的手牌，结束后才允许行动。</summary>
    private async Task DealThenPlayAsync()
    {
        if (_disposed || _isDealing) return;
        _isDealing = true;
        _revealedCards = 0;
        ApplyDealProgress();
        Notify();
        try
        {
            for (var count = 1; count <= 27; count++)
            {
                await Task.Delay(40, _lifetime.Token);
                _revealedCards = count;
                ApplyDealProgress();
                Notify();
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
        _isDealing = false;
        _revealedCards = 27;
        ApplyDealProgress();
        Refresh();
        if (!_disposed && !_leaving) PumpAi();
    }

    private void ApplyDealProgress()
    {
        for (var i = 0; i < Hand.Count; i++)
            Hand[i].IsRevealed = !_isDealing || i < _revealedCards;
        foreach (var seat in Table.Seats)
        {
            var tile = _seats[(int)seat];
            tile.EmphasizeLow = !_isDealing;
            tile.Remaining = _isDealing ? _revealedCards : _session.Hand(seat).Count;
            if (_isDealing) tile.IsCurrent = false;
        }
    }

    private void Refresh()
    {
        if (_lastDeal != _session.DealNumber)
        {
            _lastDeal = _session.DealNumber;
            _dealSkill = _skill.Level;
            Activity.Clear();
            Activity.Add($"{DealLabel} · 已发牌");
            foreach (var seat in _seats) seat.Action = "";
        }
        foreach (var seat in Table.Seats)
        {
            var tile = _seats[(int)seat];
            tile.EmphasizeLow = !_isDealing;
            tile.Remaining = _isDealing ? _revealedCards : _session.Hand(seat).Count;
            tile.IsCurrent = !_isDealing && !IsResult && _presentingSeat is null && seat == _session.Current;
            if (_session.Finished.Contains(seat)) tile.Action = "已出完";
        }
        var cards = _session.Hand(Seat.Player).OrderByDescending(card => CardRules.Power(card.Rank, _session.Level))
            .ThenByDescending(card => card.Suit).ThenBy(card => card.Id).ToArray();
        if (!Hand.Select(tile => tile.Card).SequenceEqual(cards))
        {
            Hand.Clear();
            foreach (var card in cards) Hand.Add(new CardTileModel(card, _session.Level));
        }
        var display = _session.DisplayPlay;
        if (display?.Name != _lastDisplay?.Name || (display is not null && !display.Cards.SequenceEqual(_lastDisplay!.Cards)))
        {
            PlayedCards.Clear();
            if (display is not null)
                foreach (var card in display.Cards) PlayedCards.Add(new CardTileModel(card, _session.Level));
        }
        _lastDisplay = display;
        Evaluate();
    }

    private void Track(Seat seat, string action)
    {
        _seats[(int)seat].Action = action;
        Activity.Insert(0, $"{Table.SeatName(seat)} · {action}");
        if (Activity.Count > 4) Activity.RemoveAt(Activity.Count - 1);
    }

    private void TrackPlay(Seat seat, Play play) => Track(seat, play.Name);

    private void Notify()
    {
        RaiseAll();
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>出牌动画期间不保持思考姿态；动画结束后的停顿是下一位 AI 的思考。</summary>
    private async Task PresentAiPlayAsync(Seat seat, CancellationToken token)
    {
        _presentingSeat = seat;
        try
        {
            Refresh();
            if (PlayAiAnimation is { } animate) await animate(seat, token);
        }
        finally { _presentingSeat = null; }
        Refresh();
        await ThinkPause(token);
    }

    /// <summary>配置的 AI 停顿。调用时下一位 AI 已经处于思考高亮，等待结束后才亮出牌或过牌。</summary>
    private async Task ThinkPause(CancellationToken token)
    {
        _pausedThink = false;
        if (AiPauseSeconds <= 0 || _session.Phase != Phase.Playing || !IsAiTurn) return;
        await Task.Delay(TimeSpan.FromSeconds(AiPauseSeconds), token);
        _pausedThink = true;
    }

    private void PumpAi()
    {
        if (_isDealing || !IsAiTurn || _aiRunning) return;
        _aiRunning = true;
        _ = _dispatcher.InvokeAsync(RunAiAsync);
    }

    private async void RunAiAsync()
    {
        if (_disposed) { _aiRunning = false; return; }
        var lifetime = _lifetime.Token;
        try
        {
            await Task.Delay(240, lifetime);
            while (IsAiTurn)
            {
                var thought = _pausedThink;
                _pausedThink = false;
                var seat = _session.Current;
                if (IsExchange)
                {
                    var phase = _session.Phase;
                    var card = AiPlayer.ChooseExchange(_session, _dealSkill);
                    if (!_session.SubmitExchange(card)) break;
                    Track(seat, phase == Phase.Tribute ? "已进贡" : "已还贡");
                }
                else
                {
                    var input = AiPlayer.Observe(_session, _dealSkill);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                    deadline.CancelAfter(AiPlayer.DecisionTimeout(_dealSkill));
                    Play? move;
                    var decisionToken = deadline.Token;
                    try
                    {
                        move = await Task.Run(() => AiPlayer.Choose(input, decisionToken), decisionToken).WaitAsync(decisionToken);
                    }
                    catch (OperationCanceledException) when (!lifetime.IsCancellationRequested)
                    {
                        move = AiPlayer.Fallback(input);
                    }
                    if (lifetime.IsCancellationRequested || !IsAiTurn) break;
                    if ((move is not null && _session.SubmitPlay(move)) ||
                        (input.Target is null && AiPlayer.Fallback(input) is { } fallback && _session.SubmitPlay(fallback)))
                    {
                        _seats[(int)seat].Action = "";
                        await PresentAiPlayAsync(seat, lifetime);
                    }
                    else if (input.Target is not null)
                    {
                        if (!thought)
                            await Task.Delay(AiPauseSeconds > 0 ? TimeSpan.FromSeconds(AiPauseSeconds) : TimeSpan.FromMilliseconds(240), lifetime);
                        if (lifetime.IsCancellationRequested || !IsAiTurn || !_session.Pass()) break;
                        Track(seat, "过牌");
                        Refresh();
                        await ThinkPause(lifetime);
                        continue;
                    }
                    else break;
                }
                Refresh();
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally { _aiRunning = false; }
    }
}
