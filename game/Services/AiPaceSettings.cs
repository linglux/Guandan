using System.Globalization;
using System.IO;

namespace Guandan.Services;

public sealed class AiPaceSettings
{
    public const double DefaultSeconds = 1;
    public static IReadOnlyList<double> Choices { get; } = Array.AsReadOnly(Enumerable.Range(0, 6).Select(value => (double)value).ToArray());

    private readonly string? _path;
    public double Seconds { get; private set; } = DefaultSeconds;

    public AiPaceSettings(string? path = null)
    {
        _path = path;
        if (_path is null) return;
        try
        {
            if (double.TryParse(File.ReadAllText(_path), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                && Choices.Contains(value)) Seconds = value;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    public static AiPaceSettings LoadUserSettings() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Guandan", "ai-pause.txt"));

    public bool SetSeconds(double value)
    {
        if (!Choices.Contains(value)) return false;
        Seconds = value;
        if (_path is null) return true;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, value.ToString(CultureInfo.InvariantCulture));
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
