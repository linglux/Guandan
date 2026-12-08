using System.IO;

namespace Guandan.Services;

public sealed record AiSkillOption(AiLevel Level, string Name, string Description)
{
    public static IReadOnlyList<AiSkillOption> All { get; } = Array.AsReadOnly(new AiSkillOption[]
    {
        new(AiLevel.Basic, "基础", "按最小可出的牌压牌，适合熟悉规则。"),
        new(AiLevel.Intermediate, "中级", "会拆牌规划、保留炸弹，并与队友配合。"),
        new(AiLevel.Advanced, "高级", "记牌并推演全局，按队伍胜率决策；每步最多思考约 1.5 秒。")
    });

    public static AiSkillOption Of(AiLevel level) => All.First(option => option.Level == level);

    public override string ToString() => Name;
}

/// <summary>三家 AI 共用的智能档位，保存在 %LOCALAPPDATA%\Guandan\ai-skill.txt。</summary>
public sealed class AiSkillSettings
{
    public const AiLevel DefaultLevel = AiLevel.Intermediate;

    private readonly string? _path;
    public AiLevel Level { get; private set; } = DefaultLevel;

    public AiSkillSettings(string? path = null)
    {
        _path = path;
        if (_path is null) return;
        try
        {
            var text = File.ReadAllText(_path).Trim();
            if (!int.TryParse(text, out _) && Enum.TryParse<AiLevel>(text, out var value) && Enum.IsDefined(value)) Level = value;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    public static AiSkillSettings LoadUserSettings() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Guandan", "ai-skill.txt"));

    public bool SetLevel(AiLevel value)
    {
        if (!Enum.IsDefined(value)) return false;
        Level = value;
        if (_path is null) return true;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, value.ToString());
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
