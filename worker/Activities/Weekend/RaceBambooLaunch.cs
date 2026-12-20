using OpenCvSharp;
using static Ninja3Worker.WeekendVision;

namespace Ninja3Worker;

internal enum BambooLaunch { None, Climb, Coast }

internal sealed class RaceBambooLaunch
{
    private long climbedAt, launchedAt, lastFrame;
    internal BambooLaunch Current { get; private set; }

    internal BambooLaunch Read(Mat rgba, int progress, long at, bool visible)
    {
        if (at <= lastFrame) return Current;
        lastFrame = at;
        if (!visible || progress is < 384 or > 397 || rgba.Width != FrameLoop.Width ||
            rgba.Height != FrameLoop.Height || rgba.Type() != MatType.CV_8UC4)
        {
            climbedAt = launchedAt = 0;
            return Current = BambooLaunch.None;
        }

        // Both weapons may obscure the next shelf. A dimmed backdrop can
        // carry the confirmed jump, but cannot start a new one.
        double bamboo = RaceSprings.BambooShare(rgba);
        if (bamboo < .40) return Current = BambooLaunch.None;
        var rows = rgba.AsRows<Vec4b>();
        bool airborne = DownArrow(rows);
        // The lower rope is also visible from above. Only the runner's own
        // high bar during the confirmed ascent may override that lower route.
        if (bamboo >= .60 && airborne && progress >= 391 && (AngledSpring(rows) ||
            progress >= 393 && climbedAt != 0 && at - climbedAt <= Qpc.Milliseconds(2200) &&
            RaceAvoidance.FindRaceHealthBar(rgba, includeUpper: true) is { Y: < 176 }))
        {
            launchedAt = at;
            return Current = BambooLaunch.Coast;
        }
        if (Current == BambooLaunch.Coast && airborne && at - launchedAt < Qpc.Milliseconds(400))
            return Current;

        // Start on the jade cliff, not the rope. Preserve the two jump edges
        // and cancel the dive while the runner crosses to the first shelf.
        if (bamboo >= .60 && progress <= 391 && FirstShelf(rows))
        {
            climbedAt = at;
            return Current = BambooLaunch.Climb;
        }
        return Current = Current == BambooLaunch.Climb && airborne && progress <= 393 &&
            at - climbedAt < Qpc.Milliseconds(1050) ? BambooLaunch.Climb : BambooLaunch.None;
    }

    internal void Reset()
    {
        climbedAt = launchedAt = lastFrame = 0;
        Current = BambooLaunch.None;
    }

    private static bool DownArrow(MatRowAccessor<Vec4b> rows) =>
        Minimum(rows[604][190]) >= 180 && Minimum(rows[654][190]) >= 180 &&
        Minimum(rows[638][176]) >= 180 && Minimum(rows[638][204]) >= 180 &&
        Maximum(rows[612][174]) <= 150 && Maximum(rows[612][206]) <= 150;

    // The short green lip is about 344 px ahead and 76 px above the cliff.
    // A clear gap and a dark rock base distinguish it from a long rope deck.
    private static bool FirstShelf(MatRowAccessor<Vec4b> rows)
    {
        for (int y = 300; y <= 480; y += 4)
        {
            var top = rows[y];
            var beam = rows[y + 12];
            for (int x = 480; x <= 1176; x += 8)
            {
                if (!Wood(top[x], beam[x]) && !Wood(top[x - 48], beam[x - 48])) continue;
                int lip = 0, ledge = 0, face = 0, gap = 0;
                for (int i = x - 72; i <= x + 72; i += 4)
                    if (Wood(top[i], beam[i])) lip++;
                if (lip < 13) continue;
                var floor = rows[y + 84];
                var baseRow = rows[y + 144];
                var opening = rows[y + 112];
                for (int i = x - 500; i <= x - 364; i += 4)
                {
                    if (i < 0) continue;
                    var p = floor[i];
                    if (p.Item0 < 58 && p.Item1 > 88 && p.Item2 > 73 && p.Item1 - p.Item0 > 60 &&
                        p.Item2 - p.Item0 > 48 && p.Item1 - p.Item2 is >= 0 and < 55) ledge++;
                    if (Dark(baseRow[i])) face++;
                }
                if (ledge < 22 || face < 17) continue;
                for (int i = x - 300; i <= x - 172; i += 4)
                {
                    var p = opening[i];
                    if (p.Item1 > 80 && p.Item1 - p.Item0 > 37 && p.Item1 - p.Item2 > 12) gap++;
                }
                if (gap >= 15) return true;
            }
        }
        return false;
    }

    private static bool Wood(Vec4b p, Vec4b beam) =>
        p.Item0 is > 27 and < 84 && p.Item1 is > 74 and < 140 && p.Item2 is > 26 and < 83 &&
        Math.Abs(p.Item0 - p.Item2) < 31 && p.Item1 - p.Item0 > 25 && p.Item1 - p.Item2 > 23 &&
        Dark(beam);

    private static bool Dark(Vec4b p) => p.Item0 < 44 && p.Item1 < 66 && p.Item2 < 69;

    // Only a blue rim, its ink shadow and the separate up-right arrow
    // can release movement. A lit weapon or a straight launcher is not enough.
    private static bool AngledSpring(MatRowAccessor<Vec4b> rows)
    {
        for (int y = 212; y <= 544; y += 4)
        {
            var centre = rows[y];
            for (int x = 352; x <= 1032; x += 4)
            {
                if (!Ice(centre[x - 20]) || Maximum(centre[x + 24]) > 48 ||
                    Maximum(rows[y + 28][x + 32]) > 48 || Maximum(rows[y - 28][x + 8]) > 48 ||
                    !Rim(rows[y - 28], x - 12) || !Rim(rows[y + 28], x + 12)) continue;
                int arrow = 0;
                for (int j = y - 48; j <= y - 20; j += 4)
                {
                    var row = rows[j];
                    for (int i = x + 40; i <= x + 88; i += 4)
                        if (Ice(row[i]) && ++arrow >= 8) return true;
                }
            }
        }
        return false;
    }

    private static bool Rim(ReadOnlySpan<Vec4b> row, int x)
    {
        int ice = 0, ink = 0;
        for (int i = 8; i <= 36; i += 4)
        {
            if (Ice(row[x - i])) ice++;
            if (Maximum(row[x + i]) < 48) ink++;
        }
        return ice >= 3 && ink >= 2;
    }

    private static bool Ice(Vec4b p) =>
        p.Item2 >= 173 && p.Item2 - p.Item0 > 25 && p.Item2 - p.Item1 > 13 &&
        p.Item1 > 102 && p.Item0 > 72;
}
