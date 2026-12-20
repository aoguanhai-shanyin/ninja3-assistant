using OpenCvSharp;

namespace Ninja3Worker;

internal static class RaceBambooLane
{
    // Both rows in the opening descent move vertically. The first bombs can
    // already be at the runner on their first visible frame. Use the live bar
    // and the green slope over its dark base to inhibit diving before contact.
    internal static bool HasOpeningSlope(Mat rgba, int progress) =>
        progress is >= 291 and <= 305 && rgba.Width == FrameLoop.Width &&
        rgba.Height == FrameLoop.Height && rgba.Type() == MatType.CV_8UC4 &&
        RaceSprings.BambooShare(rgba) >= .70 &&
        WeekendVision.Share(rgba, new Rect(704, 512, 136, 108), static p =>
            p.Item1 > 88 && p.Item1 > p.Item0 + 55 && Math.Abs(p.Item1 - p.Item2) < 48, 8) >= .20 &&
        WeekendVision.Share(rgba, new Rect(704, 620, 136, 64), static p =>
            p.Item0 < 50 && p.Item1 < 90 && p.Item2 < 90 && p.Item2 > p.Item0 + 6, 8) >= .55;

    internal static bool HasLowerLane(Mat rgba, int progress, bool following = false)
    {
        // The same rope later carries spikes on its own surface. Never infer
        // this earlier fork from the rope alone or a missing distance pointer.
        // A short platform and a gap separate the two lower ropes. Only the
        // first one can be close enough to the controls to hide the next fish.
        bool early = progress is >= 393 and <= 413;
        if ((!early && progress is < 416 or > 438) || rgba.Width != FrameLoop.Width ||
            rgba.Height != FrameLoop.Height || rgba.Type() != MatType.CV_8UC4 ||
            RaceSprings.BambooShare(rgba) < .60) return false;

        var rows = rgba.AsRows<Vec4b>();
        for (int y = 352; y <= 688; y += 4)
        {
            if (!ContinuousRope(rows, y)) continue;
            // The pickups running along the rope arrive before the spiked
            // upper platform. Either side of the rope can carry the next row.
            // Pickups disappear under the runner. Once the fork is identified,
            // only the intact rope in this frame can keep the runner below.
            if (following || PickupPair(rows[y - 40], early) ||
                y + 44 < rgba.Height && PickupPair(rows[y + 44], early) ||
                SpikePair(rows, y - 176, upper: true)) return true;
        }
        return false;
    }

    internal static bool HasRopeSpikes(Mat rgba, int progress)
    {
        // After the fork there is no lower tier. Two rows of widely spaced
        // spikes grow out of the rope that was safe to follow at the fork.
        if (progress is < 446 or > 482 || rgba.Width != FrameLoop.Width ||
            rgba.Height != FrameLoop.Height || rgba.Type() != MatType.CV_8UC4 ||
            RaceSprings.BambooShare(rgba) < .60) return false;

        var rows = rgba.AsRows<Vec4b>();
        for (int y = 352; y <= 692; y += 4)
            if (ContinuousRope(rows, y) && SpikePair(rows, y - 16, upper: false)) return true;
        return false;
    }

    private static bool ContinuousRope(MatRowAccessor<Vec4b> rows, int y)
    {
        var line = rows[y];
        var above = rows[y - 20];
        var below = rows[y + 20];
        int dark = 0, gap = 0, thick = 0;
        for (int x = 304; x <= 1088; x += 8)
        {
            if (WeekendVision.Maximum(line[x]) <= 32)
            {
                gap = 0;
                dark++;
            }
            // The runner can hide about 72 px near x380. Never relax the
            // gap limit in front of the runner, even on a previously safe rope.
            else if (++gap >= 5 && (x >= 464 || gap >= 13)) return false;
            if ((WeekendVision.Maximum(above[x]) <= 32 || WeekendVision.Maximum(below[x]) <= 32) &&
                ++thick > 28) return false;
        }
        return dark >= 79;
    }

    private static bool PickupPair(ReadOnlySpan<Vec4b> row, bool early)
    {
        int width = 0, last = 0;
        for (int x = 260; x <= 1164; x += 2)
        {
            var p = row[x];
            if (x < 1164 && p.Item0 >= 205 && p.Item1 is >= 108 and <= 232 &&
                p.Item0 - p.Item2 >= 108 && p.Item1 - p.Item2 >= 50)
            {
                width++;
                continue;
            }
            if (width is >= 5 and <= 17)
            {
                int center = x - width - 1;
                if (center >= (early ? 440 : 470) && center - last is >= 146 and <= 199) return true;
                last = center;
            }
            width = 0;
        }
        return false;
    }

    private static bool SpikePair(MatRowAccessor<Vec4b> rows, int footY, bool upper) =>
        upper
            ? RaceSpikeRows.HasPair(rows, footY, gapOffset: 59, end: 1064, minPitch: 146, maxPitch: 199)
            : RaceSpikeRows.HasPair(rows, footY, gapOffset: 40, end: 1248, minPitch: 207, maxPitch: 257);
}

internal static class RaceSpikeRows
{
    internal static bool HasMountainSpikes(Mat rgba, int progress)
    {
        // Three rows on the opening slope. Each row has three tall spikes
        // about 150 px apart. The next ledge can appear as early as x342.
        if (progress is < 325 or > 343 || rgba.Width != FrameLoop.Width ||
            rgba.Height != FrameLoop.Height || rgba.Type() != MatType.CV_8UC4) return false;

        if (WeekendVision.Share(rgba, new Rect(135, 124, 955, 301), static p =>
            p.Item2 > 108 && p.Item2 > p.Item1 + 19 && p.Item1 > p.Item0 + 24, 12) < .68) return false;

        var rows = rgba.AsRows<Vec4b>();
        for (int footY = 500; footY <= 548; footY += 16)
            if (HasPair(rows, footY, gapOffset: 59, end: 1248, minPitch: 142, maxPitch: 157)) return true;
        return false;
    }

    internal static bool HasPair(MatRowAccessor<Vec4b> rows, int footY, int gapOffset, int end,
        int minPitch, int maxPitch)
    {
        // Each tip needs a dark vertical core and a clear sample below the base.
        var foot = rows[footY];
        var gap = rows[footY + gapOffset];
        int width = 0, last = 0;
        for (int x = 272; x <= end; x++)
        {
            int dark = 0;
            if (x < end && WeekendVision.Maximum(foot[x]) <= 32 && WeekendVision.Maximum(gap[x]) > 32)
            {
                for (int line = footY - 105; line < footY + 7; line += 10)
                    if (WeekendVision.Maximum(rows[line][x]) <= 32) dark++;
            }
            if (dark >= 9)
            {
                width++;
                continue;
            }
            if (width is >= 3 and <= 17)
            {
                int center = x - (width + 2) / 2;
                int pitch = center - last;
                if (center >= 470 && pitch >= minPitch && pitch <= maxPitch)
                    return true;
                last = center;
            }
            width = 0;
        }
        return false;
    }
}
