using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class RaceBoard
{
    private long mountedAt;

    internal void Reset() => mountedAt = 0;

    internal bool Active(Mat rgba, int progress, long at)
    {
        if (IsRiding(rgba, progress))
        {
            mountedAt = at;
            return true;
        }
        // A wheel may briefly be all that is left on screen. It cannot
        // start a ride or renew the timestamp of the last visible rider.
        return mountedAt != 0 && at > mountedAt && at - mountedAt <= Qpc.Milliseconds(700) &&
            IsAirborne(rgba, progress);
    }

    internal static bool IsRiding(Mat rgba, int progress)
    {
        // The two raised platforms at the start of the mountain course also
        // carry boards. A pickup, a loose deck or a missing marker is not a ride.
        bool opening = progress is >= 282 and <= 324;
        // Bamboo has another set of boards on the last downhill slope.
        // A side-on rider covers fewer pixels there. Pale hair also gives
        // four or five solid white samples, fewer than a pickup arrow.
        bool bamboo = progress is >= 752 and <= 785;
        if ((!opening && !bamboo && progress is < 565 or > 621) || !IsFrame(rgba)) return false;

        var rows = rgba.AsRows<Vec4b>();
        for (int y = 124; y < 644; y += 4)
        {
            var row = rows[y];
            int first = 0, last = 0, gold = 0;
            for (int x = 240; x <= 820; x += 4)
            {
                // The star, wheels and straps can interrupt the stripe during a flip.
                if (x < 820 && Gold(row[x]))
                {
                    if (gold++ == 0) first = x;
                    last = x;
                    continue;
                }
                if (gold == 0 || x < 820 && x - last <= 48) continue;
                int center = (first + last) / 2;
                if (gold >= 20 && last - first is >= 88 and <= 230 && center is >= 355 and <= 695 &&
                    HasBlackEnds(rows, first, last, y) &&
                    HasRider(rows, center, y, bamboo ? 2 : opening ? 3 : 4) &&
                    !HasArrow(rows, center, y, bamboo ? 8 : 4) && !HasReleaseRing(rows, center, y))
                    return bamboo ? RaceSprings.BambooShare(rgba) >= .60 : OnMountain(rgba);
                gold = 0;
            }
        }
        return false;
    }

    // Continuation only. At the last crest the rider can be above the screen
    // and the standings cover the right wheel. This cannot establish a new ride.
    internal static bool IsAirborne(Mat rgba, int progress)
    {
        if (progress is < 611 or > 614 || !IsFrame(rgba)) return false;
        var rows = rgba.AsRows<Vec4b>();
        for (int y = 72; y <= 140; y += 2)
        {
            var row = rows[y];
            for (int x = 460; x <= 552; x += 2)
            {
                // Dark hub and tyre with the gold rim on both sides.
                if (WeekendVision.Maximum(row[x]) > 48 || WeekendVision.Maximum(rows[y + 10][x]) > 48 ||
                    !Gold(row[x - 6]) || !Gold(row[x + 6]) || !(Gold(rows[y - 6][x]) || Gold(rows[y + 6][x])))
                    continue;

                int deck = 0, wing = 0;
                for (int line = y - 20; line <= y - 8 && deck < 20; line += 2)
                {
                    var stripe = rows[line];
                    deck = 0;
                    for (int dx = 0; dx <= 104; dx += 4)
                        if (Gold(stripe[x + dx])) deck++;
                }
                if (deck < 20) continue;
                for (int line = y - 28; line <= y - 10 && wing < 10; line += 2)
                {
                    var tip = rows[line];
                    wing = 0;
                    for (int dx = 12; dx <= 60; dx += 2)
                        if (WeekendVision.Maximum(tip[x - dx]) <= 48) wing++;
                }
                if (wing >= 10) return OnMountain(rgba);
            }
        }
        return false;
    }

    private static bool IsFrame(Mat rgba) => rgba.Width == FrameLoop.Width &&
        rgba.Height == FrameLoop.Height && rgba.Type() == MatType.CV_8UC4;

    private static bool Gold(Vec4b p) => p.Item0 >= 238 &&
        p.Item1 is >= 180 and <= 228 && p.Item2 is >= 30 and <= 124;

    // A stationary pickup has a much narrower stripe than a flipping ride.
    // Check the runner's lane above it, not a figure on the step below.
    internal static ScreenPoint? OpeningPickup(Mat rgba, bool following = false)
    {
        if (!IsFrame(rgba) || !OnMountain(rgba)) return null;
        var rows = rgba.AsRows<Vec4b>();
        for (int y = 224; y <= (following ? 620 : 420); y += 4)
        {
            var row = rows[y];
            for (int x = following ? 420 : 560; x <= 928; x += 4)
            {
                if (!Gold(row[x - 60]) || !Gold(row[x + 60])) continue;
                // The skill buttons can hide the centre and tips on descent.
                // Both exposed sides and the white arrow must still be there.
                if (HasArrow(rows, x, y, 8) && (following ||
                    Gold(row[x - 32]) && Gold(row[x + 32]) &&
                    HasBlackEnds(rows, x - 76, x + 76, y) &&
                    HasRider(rows, 480, Math.Min(320, y + 36), 2)))
                    return new(x, y);
            }
        }
        return null;
    }

    private static bool OnMountain(Mat rgba) =>
        WeekendVision.Share(rgba, new(135, 124, 955, 301), static p =>
            p.Item2 > 108 && p.Item2 > p.Item1 + 19 && p.Item1 > p.Item0 + 24, 12) >= .55;

    // Both black tips remain visible when the underside turns toward the camera.
    private static bool HasBlackEnds(MatRowAccessor<Vec4b> rows, int left, int right, int y)
    {
        for (int line = y - 21; line <= y + 21; line += 3)
        {
            var row = rows[line];
            int a = 0, b = 0;
            for (int dx = -13; dx <= 44; dx += 3)
            {
                if (WeekendVision.Maximum(row[left - dx]) <= 48) a++;
                if (WeekendVision.Maximum(row[right + dx]) <= 48) b++;
            }
            if (a >= 4 && b >= 4) return true;
        }
        return false;
    }

    // A loose board can pass above the runner or just across the runner's feet.
    // Require both light and shaded parts of a figure above the middle of the deck.
    // At the start the rider can be seen edge-on or only partly below the HUD.
    private static bool HasRider(MatRowAccessor<Vec4b> rows, int x, int y, int step)
    {
        int shaded = 0, light = 0;
        for (int line = Math.Max(0, y - 212); line < y - 40; line += step)
        {
            var row = rows[line];
            for (int col = x - 48; col <= x + 48; col += step)
            {
                var p = row[col];
                if (!RiderPixel(p)) continue;
                if (p.Item0 < 152) shaded++;
                else light++;
            }
        }
        return shaded >= 55 && light >= 30 && shaded + light >= 110;
    }

    private static bool RiderPixel(Vec4b p) =>
        p.Item0 is >= 83 and <= 223 && p.Item2 >= 45 &&
        Math.Abs(p.Item0 - p.Item1) <= 40 && Math.Abs(p.Item1 - p.Item2) <= 44;

    // In the opening jump a low arc already intersects the board. Only a
    // high runner still approaching the centre needs a downward input.
    internal static bool AboveOpeningBoard(MatRowAccessor<Vec4b> rows, ScreenPoint board)
    {
        if (board.X is < 540 or > 740 || board.Y is < 288 or > 464) return false;
        int shaded = 0, light = 0, sumX = 0, sumY = 0;
        for (int y = 92; y <= 318; y += 2)
        {
            var row = rows[y];
            for (int x = 462; x <= 548; x += 2)
            {
                var p = row[x];
                if (!RiderPixel(p)) continue;
                if (p.Item0 < 152) shaded++;
                else light++;
                sumX += x;
                sumY += y;
            }
        }
        int size = shaded + light;
        return shaded >= 55 && light >= 30 && size >= 110 &&
            sumX <= (board.X - 40) * size && sumY <= (board.Y - 72) * size;
    }

    private static bool HasArrow(MatRowAccessor<Vec4b> rows, int x, int y, int required)
    {
        // Look for the solid white center of the pickup arrow above this board only.
        int solid = 0;
        for (int line = y - 92; line <= y - 20; line += 4)
        for (int col = x - 36; col <= x + 36; col += 4)
            if (WhiteRow(rows[line], col) && WhiteRow(rows[line - 4], col) &&
                WhiteRow(rows[line + 4], col) && ++solid >= required) return true;
        return false;

        static bool WhiteRow(ReadOnlySpan<Vec4b> row, int x) =>
            White(row[x]) && White(row[x - 4]) && White(row[x + 4]);

        static bool White(Vec4b pixel) => WeekendVision.Minimum(pixel) > 175 &&
            WeekendVision.Maximum(pixel) - WeekendVision.Minimum(pixel) < 20;
    }

    // The rider and the deck are still aligned at the start of the white burst.
    private static bool HasReleaseRing(MatRowAccessor<Vec4b> rows, int x, int y)
    {
        int pairs = 0;
        for (int line = Math.Max(120, y - 225); line < y - 22; line += 8)
        {
            var row = rows[line];
            bool left = false, right = false;
            for (int dx = 124; dx <= 268; dx += 8)
            {
                left |= WeekendVision.Minimum(row[x - dx]) >= 210;
                right |= WeekendVision.Minimum(row[x + dx]) >= 210;
            }
            if (left && right && ++pairs >= 8) return true;
        }
        return false;
    }
}
