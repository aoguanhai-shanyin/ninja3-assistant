using OpenCvSharp;

namespace Ninja3Worker;

internal enum BambooKite { None, ReserveSkills, Walk }

internal sealed class RaceBambooKite
{
    private long reservedAt, sightedAt, lastFrame;
    internal BambooKite Current { get; private set; }

    internal BambooKite Read(Mat rgba, int progress, long at, bool visible)
    {
        if (at <= lastFrame) return Current;
        lastFrame = at;
        if (!visible || progress is < 660 or > 674 || rgba.Width != FrameLoop.Width ||
            rgba.Height != FrameLoop.Height || rgba.Type() != MatType.CV_8UC4 ||
            RaceSprings.BambooShare(rgba) < .68)
            return Current = BambooKite.None;

        var rows = rgba.AsRows<Vec4b>();
        // The kite can arrive as early as x663. Its cross and ledge confirm
        // the last step even when an effect hid the approach.
        if (sightedAt != 0)
            return Current = Current == BambooKite.Walk && at - sightedAt < Qpc.Milliseconds(1050)
                ? BambooKite.Walk : BambooKite.None;
        if (AtLedge(rows))
        {
            sightedAt = at;
            return Current = BambooKite.Walk;
        }

        // The forward weapon can start before the kite enters the screen.
        // The last row of fish and the red pickup allow a brief skill hold.
        if (reservedAt != 0)
        {
            if (Current == BambooKite.None || at - reservedAt >= Qpc.Milliseconds(2600))
                return Current = BambooKite.None;
            // A double jump after the last fish carries the runner above the
            // sail. Walk only with a continuous deck ahead after the red pickup.
            return Current = OnRunway(rows, finishing: true) ? BambooKite.Walk : BambooKite.ReserveSkills;
        }
        // On the faster approach the pickup crosses the screen at x661.
        // The fish row and the runway still have to be present together.
        if (progress > 671 || !OnRunway(rows)) return Current = BambooKite.None;
        reservedAt = at;
        return Current = BambooKite.ReserveSkills;
    }

    internal void Reset()
    {
        reservedAt = sightedAt = lastFrame = 0;
        Current = BambooKite.None;
    }

    private static bool OnRunway(MatRowAccessor<Vec4b> rows, bool finishing = false)
    {
        int first = 0, last = 0, fish = 0, floor = 0, ahead = 0;
        var row = rows[480];
        var deck = rows[512];
        for (int x = 480; x < 1140; x += 4)
        {
            if (Jade(deck[x]))
            {
                floor++;
                if (x is >= 872 and < 1056) ahead++;
            }
            var p = row[x];
            if (p.Item0 < 205 || p.Item1 is < 108 or > 232 ||
                p.Item0 - p.Item2 < 108 || p.Item1 - p.Item2 < 50) continue;
            if (fish++ == 0) first = x;
            last = x;
        }
        if (finishing) return floor >= 100 && ahead >= 25 && last <= 800;
        if (floor < 70 || fish < 8 || last - first < 140) return false;
        int red = 0;
        for (int y = 430; y < 454; y += 4)
        {
            var line = rows[y];
            for (int x = 328; x < 1140; x += 4)
            {
                var p = line[x];
                if (p.Item0 > 155 && p.Item0 - p.Item1 > 125 && p.Item0 - p.Item2 > 125 &&
                    ++red >= 8) return true;
            }
        }
        return false;
    }

    private static bool AtLedge(MatRowAccessor<Vec4b> rows)
    {
        for (int y = 240; y <= 448; y += 4)
        {
            var row = rows[y];
            for (int x = 600; x <= 1192; x += 4)
            {
                if (!Rib(row[x]) || !Paper(row[x - 36]) || !Paper(row[x + 36]) ||
                    !Paper(rows[y - 30][x]) || !Paper(rows[y + 30][x])) continue;
                int ribs = 0;
                if (Rib(rows[y - 28][x + 24])) ribs++;
                if (Rib(rows[y + 28][x - 24])) ribs++;
                if (Rib(rows[y - 16][x - 32])) ribs++;
                if (Rib(rows[y + 16][x + 32])) ribs++;
                // The approaching kite is ahead of the teal ledge. A mounted
                // kite or a loose one over open air cannot start a second hold.
                if (ribs >= 3 && Jade(rows[y + 168][x - 180]) &&
                    WeekendVision.Maximum(rows[y + 216][x - 180]) < 80) return true;
            }
        }
        return false;
    }

    private static bool Jade(Vec4b p) => p.Item0 < 50 && p.Item1 >= 110 && p.Item2 >= 80 &&
        p.Item2 > p.Item0 + 60 && p.Item1 - p.Item2 is >= 5 and <= 50;

    private static bool Rib(Vec4b p) => p.Item0 is >= 74 and <= 145 && p.Item1 is >= 45 and <= 118 &&
        p.Item2 is >= 33 and <= 90 && p.Item0 - p.Item1 is >= 4 and <= 35 &&
        p.Item1 - p.Item2 is >= 4 and <= 35;

    private static bool Paper(Vec4b p) => p.Item0 > 162 && p.Item0 - p.Item1 is > 4 and < 43 &&
        p.Item1 - p.Item2 is >= 5 and < 53;
}
