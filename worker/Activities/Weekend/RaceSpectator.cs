using OpenCvSharp;
using static Ninja3Worker.WeekendVision;

namespace Ninja3Worker;

internal static class RaceSpectator
{
    internal static bool IsPlayback(WeekendPhase phase) => phase is
        WeekendPhase.Race or WeekendPhase.Respawn or WeekendPhase.Relay or WeekendPhase.Ready or WeekendPhase.Unknown;

    // Called only from the multiplayer elimination summary. A player's card
    // follows their distance horizontally. The row order is not the ranking.
    internal static bool TryLeader(Mat rgba, out ScreenPoint target)
    {
        target = default;
        if (rgba.Width != FrameLoop.Width || rgba.Height != FrameLoop.Height ||
            rgba.Type() != MatType.CV_8UC4)
            return false;

        var rows = rgba.AsRows<Vec4b>();
        if (!Eliminated(rows)) return false;

        ReadOnlySpan<int> lines = [273, 349, 424, 500, 576];
        foreach (int y in lines)
        {
            var row = rows[y];
            int run = 0;
            for (int i = 245; i <= 1240; i++)
            {
                if (Minimum(row[i]) > 194)
                {
                    run++;
                    continue;
                }

                // A white right-pointing triangle narrows above and below
                // the centre. Disabled grey cards have no orange flanks.
                int x = i - run + 8;
                if (run is >= 17 and <= 28 && x > target.X &&
                    Orange(row[x - 34]) && Orange(row[x + 32]) &&
                    Rim(row[x - 20]) && Rim(row[x + 20]) &&
                    Minimum(rows[y - 8][x - 5]) > 194 && Rim(rows[y - 8][x + 7]) &&
                    Minimum(rows[y + 8][x - 5]) > 194 && Rim(rows[y + 8][x + 7]))
                    target = new(x, y);
                run = 0;
            }
        }
        return target != default;
    }

    private static bool Eliminated(MatRowAccessor<Vec4b> rows)
    {
        // Wait for the flag, progress bar and expanded yellow Back button.
        if (Minimum(rows[146][1139]) < 195 || !Orange(rows[160][268]) ||
            !Gold(rows[665][581]) || !Gold(rows[665][697]))
            return false;
        int bar = 0;
        for (int x = 304; x <= 1104; x += 50)
            if (Orange(rows[160][x]) || Minimum(rows[160][x]) > 194) bar++;
        if (bar < 16) return false;

        // The top card belongs to us. Its lower edge must be grey on black.
        int grey = 0, black = 0;
        for (int x = 5; x < 1280; x += 10)
        {
            var p = rows[65][x];
            if (Minimum(p) >= 105 && Maximum(p) <= 150) grey++;
            if (Maximum(p) < 32) black++;
        }
        return grey is >= 27 and <= 31 && black >= 94;
    }

    private static bool Gold(Vec4b p) => p.Item0 >= 185 && p.Item1 >= 151 &&
        p.Item2 is >= 42 and <= 116 && p.Item0 > p.Item1 + 9;
    private static bool Orange(Vec4b p) => p.Item0 > 195 && p.Item1 is >= 95 and <= 157 &&
        p.Item2 < 73 && p.Item0 > p.Item1 + 70;
    private static bool Rim(Vec4b p) => p.Item0 is >= 90 and <= 168 && p.Item1 is >= 22 and <= 82 &&
        p.Item2 < 65 && p.Item0 > p.Item1 + 50;
}
