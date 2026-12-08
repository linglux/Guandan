using System.Windows.Input;
using Guandan.Services;

namespace Guandan.ViewModels;

public sealed class MainViewModel : ObservableObject
{
    private readonly AiPaceSettings _pace = AiPaceSettings.LoadUserSettings();
    private readonly AiSkillSettings _skill;
    private GameViewModel? _game;
    public object CurrentView => (object?)_game ?? this;
    public bool HasUnfinishedMatch => _game is { IsMatchOver: false };
    public ICommand StartCommand { get; }
    public IReadOnlyList<AiSkillOption> AiSkillChoices => AiSkillOption.All;
    public AiLevel AiSkill
    {
        get => _skill.Level;
        set
        {
            if (value == _skill.Level) return;
            _skill.SetLevel(value);
            OnPropertyChanged(nameof(AiSkill));
            OnPropertyChanged(nameof(AiSkillDescription));
        }
    }
    public string AiSkillDescription => AiSkillOption.Of(_skill.Level).Description;

    public MainViewModel() : this(AiSkillSettings.LoadUserSettings()) { }

    public MainViewModel(AiSkillSettings skill)
    {
        _skill = skill;
        StartCommand = new RelayCommand(Start);
    }

    public void Stop() => _game?.Dispose();

    private void Start()
    {
        Stop();
        _game = new GameViewModel(GoHome, Start, pace: _pace, skill: _skill);
        OnPropertyChanged(nameof(CurrentView));
        _game.Begin();
    }

    private void GoHome()
    {
        Stop();
        _game = null;
        OnPropertyChanged(nameof(CurrentView));
        OnPropertyChanged(nameof(AiSkill));
        OnPropertyChanged(nameof(AiSkillDescription));
    }
}
