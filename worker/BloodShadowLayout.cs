using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Ninja3Worker;

internal sealed class BloodShadowLayout
{
    private readonly List<(ScreenPoint First, ScreenPoint Second)> known = [];
    private readonly string? file;
    private readonly Action<string>? status;

    public IReadOnlyList<(ScreenPoint First, ScreenPoint Second)> Known => known;

    public BloodShadowLayout() { }

    private BloodShadowLayout(string file, Action<string>? status)
    {
        this.file = file;
        this.status = status;
        try
        {
            if (!File.Exists(file)) return;
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                var parts = line.Split(',');
                if (parts.Length == 4 &&
                    int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int x1) &&
                    int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int y1) &&
                    int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out int x2) &&
                    int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out int y2))
                    Add(new(x1, y1), new(x2, y2));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { status?.Invoke($"读取血影分招位置失败，将从画面识别。{error.Message}"); }
    }

    public static BloodShadowLayout ForInstance(string folder, int index, string? directory = null, Action<string>? status = null)
    {
        directory ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Ninja3Assistant", "ninjutsu");
        string key = FormattableString.Invariant($"{Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)).ToLowerInvariant()}\n{index}");
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        return new(Path.Combine(directory, hash + ".blood-shadow.csv"), status);
    }

    public static BloodShadowLayout ForWorker(Action<string>? status = null)
    {
        // The installed activity ABI predates per-instance skill layouts. The Worker already receives both arguments.
        string[] args = Environment.GetCommandLineArgs();
        int folder = Array.IndexOf(args, "--folder"), index = Array.IndexOf(args, "--index");
        return folder >= 0 && folder + 1 < args.Length && index >= 0 && index + 1 < args.Length &&
            int.TryParse(args[index + 1], out int value) && value >= 0
            ? ForInstance(args[folder + 1], value, status: status) : new();
    }

    public void Remember(ScreenPoint first, ScreenPoint second)
    {
        if (!Add(first, second) || file is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            // Multiple accounts can share an emulator. Append pairs so one layout never replaces another.
            File.AppendAllText(file, FormattableString.Invariant($"\n{first.X},{first.Y},{second.X},{second.Y}\n"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { status?.Invoke($"血影分招位置仅在本次运行中保存。{error.Message}"); }
    }

    private bool Add(ScreenPoint first, ScreenPoint second)
    {
        if (!OnScreen(first) || !OnScreen(second) || first == second || known.Contains((first, second))) return false;
        known.Add((first, second));
        return true;

        static bool OnScreen(ScreenPoint p) => p.X is >= 0 and < FrameLoop.Width && p.Y is >= 0 and < FrameLoop.Height;
    }
}
