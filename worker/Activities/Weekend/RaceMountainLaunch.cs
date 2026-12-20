using OpenCvSharp;
using static Ninja3Worker.WeekendVision;

namespace Ninja3Worker;

// The opening board and the first high ring both need the current jump.
// Neither is a reason to jump while the runner is still on the lower step.
internal sealed class RaceMountainLaunch
{
    private long firstSeen, lastSeen, lastFrame, pickupAt;
    internal bool Active { get; private set; }
    private int pickupX;
    private bool dropped;
    internal bool WantsDrop { get; private set; }

    internal void DropSubmitted()
    {
        WantsDrop = false;
        dropped = true;
    }
    internal static bool Opening(int progress) => progress is >= 283 and <= 286;

    internal bool Read(Mat rgba, int progress, long at, bool visible)
    {
        WantsDrop = false;
        if (at <= lastFrame) return Active;
        long elapsed = at - lastFrame;
        lastFrame = at;
        bool opening = Opening(progress);
        if (!visible || !Valid(rgba) || !opening && (progress is < 735 or > 741 ||
            firstSeen != 0 && at - firstSeen >= Qpc.Milliseconds(1050)))
            return Active = false;

        var rows = rgba.AsRows<Vec4b>();
        // A real down arrow proves that the initial jump has happened. A
        // grounded slide, an obscured control or a landing releases the plan.
        if (Minimum(rows[604][190]) < 180 || Minimum(rows[654][190]) < 180 ||
            Minimum(rows[638][176]) < 180 || Minimum(rows[638][204]) < 180 ||
            Maximum(rows[612][174]) > 150 || Maximum(rows[612][206]) > 150)
            return Active = false;
        if (opening)
        {
            // Never renew the pause on a frozen arrow. Removing the marker
            // hands the next frame back to the normal riding check.
            bool following = pickupAt != 0;
            if (following && (!Active || at - pickupAt >= Qpc.Milliseconds(480)) ||
                RaceBoard.OpeningPickup(rgba, following) is not { } board)
                return Active = false;
            if (following)
            {
                if (RaceBoard.IsRiding(rgba, progress)) return Active = false;
                // Require motion across two fresh observations. The remaining
                // time to the board can be shorter than a full skating cycle.
                WantsDrop = !dropped && elapsed <= Qpc.Milliseconds(200) &&
                    board.X + 8 <= pickupX && RaceBoard.AboveOpeningBoard(rows, board);
                pickupX = board.X;
                return Active = true;
            }
            if (!TwoSteps(rows, board)) return Active = false;
            pickupX = board.X;
            pickupAt = at;
            return Active = true;
        }
        if (FirstRing(rgba, progress) is not null)
        {
            if (firstSeen == 0) firstSeen = at;
            lastSeen = at;
            return Active = true;
        }
        return Active = Active && at - lastSeen <= Qpc.Milliseconds(400);
    }

    internal void Reset()
    {
        firstSeen = lastSeen = lastFrame = pickupAt = 0;
        pickupX = 0;
        dropped = WantsDrop = Active = false;
    }

    // The arrow stands on the upper blue slab. The previous step is 160 px
    // lower. Both lips must have their own dark underside.
    private static bool TwoSteps(MatRowAccessor<Vec4b> rows, ScreenPoint board)
    {
        int x = board.X, y = board.Y + 16;
        int upper = 0, lower = 0;
        for (int i = x - 208; i <= x - 88; i += 16)
        {
            if (Deck(rows[y], rows[y + 16], i)) upper++;
            if (Deck(rows[y + 160], rows[y + 176], i - 256)) lower++;
        }
        return upper >= 4 && lower >= 5;
    }

    private static bool Valid(Mat rgba) => rgba.Width == FrameLoop.Width &&
        rgba.Height == FrameLoop.Height && rgba.Type() == MatType.CV_8UC4;

    internal static ScreenPoint? FirstRing(Mat rgba, int progress)
    {
        if (progress is < 735 or > 741 || !Valid(rgba)) return null;
        var rows = rgba.AsRows<Vec4b>();
        for (int y = 368; y <= 588; y += 4)
        {
            var top = rows[y];
            var bottom = rows[y + 16];
            for (int x = 572; x >= 224; x -= 4)
            {
                // The cyan lip ends about 18 px before the dark slab does.
                // Require a continuous deck behind it and clear space ahead.
                if (!Deck(top, bottom, x) || Deck(top, bottom, x + 16) ||
                    Deck(top, bottom, x + 36) || Deck(top, bottom, x + 56) ||
                    !Deck(top, bottom, x - 36) || !Deck(top, bottom, x - 64) ||
                    !(Deck(top, bottom, x - 84) || Deck(top, bottom, x - 104) ||
                      Deck(top, bottom, x - 136) || Deck(top, bottom, x - 196))) continue;

                // Both rims slope to the right. The later rings, the lower
                // axe platform and the rope do not share this displacement.
                int cx = x + 396, cy = y - 220;
                if (Rims(rows[cy - 24], cx - 12) && Rims(rows[cy], cx) &&
                    Rims(rows[cy + 24], cx + 12))
                    return new(cx, cy);
            }
        }
        return null;
    }

    private static bool Deck(ReadOnlySpan<Vec4b> top, ReadOnlySpan<Vec4b> bottom, int x)
    {
        var p = top[x];
        var q = bottom[x];
        return p.Item0 < 55 && p.Item1 >= 90 && p.Item2 >= 124 &&
            p.Item2 - p.Item1 is >= 21 and <= 57 && p.Item1 - p.Item0 >= 66 &&
            q.Item0 < 20 && q.Item1 < 48 && q.Item2 is >= 24 and <= 76 && q.Item2 - q.Item1 >= 13;
    }

    private static bool Rims(ReadOnlySpan<Vec4b> row, int x)
    {
        int ice = 0, ink = 0;
        for (int i = x - 48; i <= x; i += 4)
        {
            var p = row[i];
            if (p.Item2 > 183 && p.Item1 >= 104 && p.Item0 >= 82 &&
                p.Item2 - p.Item1 >= 15 && p.Item2 - p.Item0 >= 30 && p.Item1 - p.Item0 <= 72) ice++;
        }
        for (int i = x; i <= x + 44; i += 4)
        {
            var p = row[i];
            if (p.Item2 < 43 && p.Item1 < 30 && p.Item0 < 30) ink++;
        }
        return ice > 0 && ink > 0 && ice + ink >= 3;
    }
}
