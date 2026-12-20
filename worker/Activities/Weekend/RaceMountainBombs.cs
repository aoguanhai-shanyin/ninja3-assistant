using OpenCvSharp;
using static Ninja3Worker.WeekendVision;

namespace Ninja3Worker;

internal enum MountainBombLane { None, Jump, Slide }

internal sealed class RaceMountainBombs
{
    private long lastSlide;
    private int lastProgress;

    internal void Reset() => lastSlide = 0;

    internal MountainBombLane Select(Mat rgba, int progress, long at, bool visible)
    {
        if (!visible || !OnSlope(rgba, progress))
        {
            Reset();
            return MountainBombLane.None;
        }
        var lane = ReadPair(rgba);
        // A flash can briefly cover a rim. Keep an existing slide only over
        // the same visible deck. A new ground row takes precedence immediately.
        if (lane == MountainBombLane.Slide)
        {
            lastSlide = at;
            lastProgress = progress;
        }
        else if (lane == MountainBombLane.None && lastSlide != 0 && at > lastSlide &&
            at - lastSlide <= Qpc.Milliseconds(120) && progress - lastProgress is 0 or 1)
            return MountainBombLane.Slide;
        else Reset();
        return lane;
    }

    private static bool OnSlope(Mat rgba, int progress) =>
        progress is >= 467 and <= 493 && rgba.Width == FrameLoop.Width &&
        rgba.Height == FrameLoop.Height && rgba.Type() == MatType.CV_8UC4 && HasSlope(rgba);

    // Red-rimmed charges hang in alternating groups over the same blue slope.
    // Either height can be visible at the same progress after a hit.
    private static MountainBombLane ReadPair(Mat rgba)
    {
        var rows = rgba.AsRows<Vec4b>();
        // The trailing charge of a pair must still be ahead of x312. Scan
        // left to right so an incoming group cannot interrupt a crossing.
        for (int x = 112; x <= 1044; x += 4)
        {
            int slope = x / 6;
            for (int y = (slope + 88) / 4 * 4 + 2; y <= slope + 420; y += 4)
            {
                int height = y - slope;
                if (height is > 264 and < 312) continue;
                var row = rows[y];
                if (Maximum(row[x]) >= 30 || !Rim(row[x - 30]) || !Rim(row[x + 30]) ||
                    !Rim(rows[y + 30][x]) || Maximum(rows[y - 13][x]) >= 40) continue;

                // Adjacent centers are 200 px apart, 33 px lower on the right.
                var next = rows[y + 33];
                if (Maximum(next[x + 200]) < 40 && Rim(next[x + 170]) && Rim(next[x + 230]) &&
                    (Rim(rows[y + 63][x + 200]) || Rim(rows[y + 60][x + 200]) ||
                        Rim(rows[y + 3][x + 200])))
                    return height >= 312 ? MountainBombLane.Jump : MountainBombLane.Slide;
            }
        }
        return MountainBombLane.None;
    }

    private static bool Rim(Vec4b p) =>
        p.Item0 > 53 && p.Item0 - p.Item1 > 39 && p.Item0 - p.Item2 > 38 && p.Item1 < 53;

    private static bool HasSlope(Mat rgba)
    {
        var rows = rgba.AsRows<Vec4b>();
        for (int offset = 414; offset <= 484; offset += 8)
        {
            int blue = 0, rock = 0;
            for (int x = 300; x < 1000; x += 24)
            {
                int y = offset + x / 6;
                var p = rows[y][x];
                if (p.Item0 < 50 && p.Item1 >= 88 && p.Item2 >= 124 &&
                    p.Item2 > p.Item1 + 12 && p.Item1 >= p.Item0 + 56) blue++;
                if (Maximum(rows[y + 52][x]) < 100) rock++;
            }
            if (blue >= 14 && rock >= 11) return true;
        }
        return false;
    }
}
