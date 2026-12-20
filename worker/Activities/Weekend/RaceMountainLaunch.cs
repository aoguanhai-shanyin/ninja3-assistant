using OpenCvSharp;
using static Ninja3Worker.WeekendVision;

namespace Ninja3Worker;

// The first high ring is above the axe. All three recorded approaches already
// have the down arrow when the ring is visible. Keep that jump, never add one.
internal sealed class RaceMountainLaunch
{
    private long firstSeen, lastSeen, lastFrame;
    internal bool Active { get; private set; }

    internal bool Read(Mat rgba, int progress, long at, bool visible)
    {
        if (at <= lastFrame) return Active;
        lastFrame = at;
        if (progress is < 735 or > 741 || !visible || !Valid(rgba) ||
            firstSeen != 0 && at - firstSeen >= Qpc.Milliseconds(1050))
            return Active = false;

        var rows = rgba.AsRows<Vec4b>();
        // A real down arrow proves that the initial jump has happened. A
        // grounded slide, an obscured control or a landing releases the plan.
        if (Minimum(rows[604][190]) < 180 || Minimum(rows[654][190]) < 180 ||
            Minimum(rows[638][176]) < 180 || Minimum(rows[638][204]) < 180 ||
            Maximum(rows[612][174]) > 150 || Maximum(rows[612][206]) > 150)
            return Active = false;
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
        firstSeen = lastSeen = lastFrame = 0;
        Active = false;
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
