using OpenCvSharp;
using static Ninja3Worker.WeekendVision;

namespace Ninja3Worker;

internal enum SeaBoard { None, Pickup, Riding }

internal sealed class RaceSeaBoard
{
    private long mountedAt;

    internal void Reset() => mountedAt = 0;

    internal SeaBoard Read(Mat rgba, int progress, long at)
    {
        bool following = mountedAt != 0 && at > mountedAt && at - mountedAt <= Qpc.Milliseconds(700);
        var state = Detect(rgba, progress, following, out bool rider);
        if (rider) mountedAt = at;
        else if (!following || state == SeaBoard.Pickup || progress is < 408 or > 423) Reset();
        return state;
    }

    internal static SeaBoard Detect(Mat rgba, int progress, bool following, out bool rider)
    {
        rider = false;
        if (progress is < 405 or > 423 || rgba.Width != FrameLoop.Width ||
            rgba.Height != FrameLoop.Height || rgba.Type() != MatType.CV_8UC4)
            return SeaBoard.None;

        var rows = rgba.AsRows<Vec4b>();
        int water = 0;
        for (int y = 420; y <= 552; y += 24)
        for (int x = 312; x <= 1092; x += 24)
            if (Water(rows[y][x])) water++;
        if (water < 100) return SeaBoard.None;

        // The loose board floats at a fixed height. The white pickup arrow
        // must still be present and ahead of the runner before we descend.
        if (progress <= 412 && water >= 150)
        {
            for (int y = 464; y <= 512; y += 4)
            for (int x = 432; x <= 1064; x += 4)
                if (Deck(rows[y], x) && Arrow(rows, x, y))
                    return SeaBoard.Pickup;
        }

        if (progress < 408) return SeaBoard.None;
        // In flight both the rider and the board can leave the frame.
        // A board drifting away, with or without an arrow, is not a ride.
        for (int y = 160; y <= 532; y += 4)
        for (int x = 424; x <= 688; x += 4)
            if (Deck(rows[y], x) && !Arrow(rows, x, y) && Rider(rows, x, y))
            {
                rider = true;
                return SeaBoard.Riding;
            }

        // The rider is behind the top HUD for part of a jump. This can only
        // continue a confirmed ride and never refresh its timestamp.
        if (following)
        {
            for (int y = 80; y < 160; y += 4)
            for (int x = 520; x <= 688; x += 4)
                if (Deck(rows[y], x)) return SeaBoard.Riding;
        }
        return SeaBoard.None;
    }

    private static bool Deck(ReadOnlySpan<Vec4b> row, int x)
    {
        // Both red ends and the two white panels survive a flip.
        if (!Red(row[x - 112]) || !Red(row[x + 112])) return false;
        int left = 0, right = 0;
        for (int dx = 24; dx <= 68; dx += 4)
        {
            if (White(row[x - dx])) left++;
            if (White(row[x + dx])) right++;
        }
        return left >= 6 && right >= 6;
    }

    private static bool Arrow(MatRowAccessor<Vec4b> rows, int x, int y)
    {
        int white = 0, clear = 0, stem = 0, shoulder = 0;
        bool tip = false;
        for (int line = Math.Max(80, y - 108); line <= y - 24; line += 4)
        {
            var row = rows[line];
            if (Water(row[x - 64])) clear++;
            if (Water(row[x + 64])) clear++;
            int width = 0;
            for (int dx = -40; dx <= 24; dx += 4)
                if (White(row[x + dx])) width++;
            white += width;

            // The short stem opens into a wider head and narrows to a tip.
            if (shoulder == 0)
            {
                if (stem >= 2 && width >= 11) shoulder = line;
                else stem = width is >= 5 and <= 10 ? stem + 1 : 0;
            }
            else if (line - shoulder is >= 12 and <= 24 && width is >= 2 and <= 6)
                tip = true;
        }
        return tip && white >= 68 && clear >= 34;
    }

    private static bool Rider(MatRowAccessor<Vec4b> rows, int x, int y)
    {
        int shaded = 0, light = 0;
        for (int line = Math.Max(80, y - 128); line <= y - 36; line += 4)
        for (int dx = -64; dx <= 64; dx += 4)
        {
            var p = rows[line][x + dx];
            if (Maximum(p) - Minimum(p) > 43 || p.Item0 < 55) continue;
            if (p.Item0 < 176) shaded++;
            else light++;
        }
        return shaded >= 18 && light >= 10;
    }

    private static bool Water(Vec4b p) =>
        p.Item0 < 65 && p.Item1 > 120 && p.Item2 > 164 && p.Item2 >= p.Item1 + 14;
    private static bool Red(Vec4b p) =>
        p.Item0 >= 164 && p.Item1 is >= 38 and <= 120 && p.Item2 <= 115 &&
        p.Item0 >= p.Item1 + 80 && p.Item0 >= p.Item2 + 86;
    private static bool White(Vec4b p) => Minimum(p) >= 177 && Maximum(p) - Minimum(p) <= 50;
}
