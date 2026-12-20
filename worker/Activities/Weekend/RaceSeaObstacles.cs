using OpenCvSharp;
using static Ninja3Worker.WeekendVision;

namespace Ninja3Worker;

internal static class RaceSeaObstacles
{
    internal static bool HasRisingSpikes(Mat rgba, int progress)
    {
        bool surf = progress is >= 350 and <= 430;
        bool pier = progress is >= 450 and <= 515;
        if ((!surf && !pier) || rgba.Width != FrameLoop.Width ||
            rgba.Height != FrameLoop.Height || rgba.Type() != MatType.CV_8UC4)
            return false;

        // Rising poles and pier spikes have different heights. The camera can
        // also shift the final group of poles down to the pier's sampling band.
        var rows = rgba.AsRows<Vec4b>();
        if ((!surf || FirstPair(rows, 304) == 0) && FirstPair(rows, 382) == 0) return false;
        return HasSea(rows);
    }

    private static bool HasSea(MatRowAccessor<Vec4b> rows)
    {
        // The same progress can be bamboo or a cave launcher. Check the sea
        // on the approach and below the deck before suppressing any slides.
        int water = 0;
        for (int x = 320; x <= 1088; x += 24)
        {
            if (Water(rows[460][x])) water++;
            if (Water(rows[534][x])) water++;
            if (Water(rows[559][x])) water++;
        }
        return water >= 58;
    }

    private static bool Water(Vec4b p) =>
        p.Item0 < 65 && p.Item1 > 120 && p.Item2 > 164 && p.Item2 >= p.Item1 + 14;

    // The dark cores are about 12 pixels wide, with 113-134 pixels between
    // centres. Do not renew a jump for two poles already behind the runner.
    private static int FirstPair(MatRowAccessor<Vec4b> rows, int top, int end = 1094, int minimum = 500)
    {
        int previous = 0, width = 0;
        for (int x = 280; x <= end; x += 2)
        {
            if (x < end && Maximum(rows[top + 60][x]) <= 56)
            {
                int dark = 0;
                for (int y = top; y <= top + 100; y += 10)
                    if (Maximum(rows[y][x]) <= 56) dark++;
                if (dark >= 9)
                {
                    width++;
                    continue;
                }
            }
            if (width is >= 2 and <= 9)
            {
                int center = x - width - 1;
                // An intro banner can leave thin gaps in large black areas.
                // Require clear sides at two heights, allowing one occlusion.
                int left = (center & ~1) - 16, open = 0;
                if (Maximum(rows[top + 10][left]) > 95) open++;
                if (Maximum(rows[top + 10][left + 32]) > 95) open++;
                if (Maximum(rows[top + 60][left]) > 95) open++;
                if (Maximum(rows[top + 60][left + 32]) > 95) open++;
                if (open >= 3)
                {
                    if (center >= minimum && center - previous is >= 108 and <= 140) return previous;
                    previous = center;
                }
            }
            width = 0;
        }
        return 0;
    }

    // Negative means no continuous planks, zero means clear planks between rows.
    // Follow the leading spike, even as the entire group passes under the runner.
    internal static int PierEdge(Mat rgba, int progress, bool grounded, out bool jump)
    {
        jump = false;
        if (progress is < 450 or > 495 || rgba.Width != FrameLoop.Width ||
            rgba.Height != FrameLoop.Height || rgba.Type() != MatType.CV_8UC4) return -1;
        var rows = rgba.AsRows<Vec4b>();
        int beams = 0, below = 0;
        for (int x = 324; x <= 1080; x += 12)
        {
            var deck = rows[498][x];
            var beam = rows[516][x];
            if (Water(deck) && Water(beam)) return -1;
            if (deck.Item0 < 32 && deck.Item1 is >= 50 and <= 135 &&
                deck.Item2 is >= 65 and <= 157 && deck.Item2 - deck.Item1 is >= -6 and <= 34 &&
                beam.Item0 < 40 && beam.Item1 <= 90 && beam.Item2 <= 110) beams++;
            if (Water(rows[552][x])) below++;
        }
        if (beams < 44 || below < 36 || !HasSea(rows)) return -1;

        int edge = FirstPair(rows, 382, end: 1192, minimum: 376);
        jump = grounded && edge is >= 440 and <= 740 && OnPlanks(rows, edge) && ClearAbove(rows, edge);
        return edge;
    }

    // The slide glyph can remain lit throughout an airborne skill. Look for
    // character detail AND contact with the planks, excluding the spike itself.
    private static bool OnPlanks(MatRowAccessor<Vec4b> rows, int edge)
    {
        int detail = 0, columns = 0, feet = 0;
        int end = Math.Min(edge - 28, 535);
        for (int x = 279; x < end; x += 4)
        {
            int before = detail;
            for (int y = 425; y <= 477; y += 4)
            {
                var p = rows[y][x];
                bool character = p.Item0 > 68 && p.Item2 < p.Item0 + 100 && p.Item1 < p.Item0 + 80;
                if (character) detail++;
                if (y >= 457 && (character || Maximum(p) < 65)) feet++;
            }
            if (detail > before) columns++;
        }
        return detail >= 20 && columns >= 8 && feet >= 25;
    }

    private static bool ClearAbove(MatRowAccessor<Vec4b> rows, int edge)
    {
        // A red charge above the three posts can be on the lower arc.
        // Bombs beyond the last post belong to the following stretch.
        int end = Math.Min(edge + 249, 920);
        for (int x = 438; x < end; x += 6)
        {
            int red = 0;
            for (int y = 138; y <= 378; y += 6)
            {
                var p = rows[y][x];
                if (p.Item0 >= 77 && p.Item1 <= 80 && p.Item0 - p.Item1 > 43 &&
                    p.Item0 - p.Item2 > 44 && ++red >= 4) return false;
            }
        }
        return true;
    }
}

// Preserve a single two-tap jump over each row. Repeating the skating cycle
// through the gap spends the next jump early and lands on the following row.
internal sealed class RacePierApproach
{
    private long lastRead, lastSeen, launched;
    private int lastEdge, takeoff;
    internal bool Active => lastSeen != 0;
    internal bool WantsJump { get; private set; }

    internal bool Read(Mat rgba, int progress, long at, bool visible, bool grounded)
    {
        WantsJump = false;
        if (at <= lastRead) return Active;
        lastRead = at;
        if (!visible || progress == 0)
        {
            if (Active && at - lastSeen <= Qpc.Milliseconds(300)) return true;
            ClearRow();
            return false;
        }

        int edge = RaceSeaObstacles.PierEdge(rgba, progress, grounded, out bool jump);
        if (edge < 0 || Active && at - lastSeen > Qpc.Milliseconds(2400))
        {
            ClearRow();
            if (edge <= 0) return false;
        }
        if (edge == 0) return Active;
        if (!Active && edge < 440) return false;

        // On a new row the front edge comes back in from the right. At low
        // capture rates the first sighting may already be inside the jump zone.
        if (launched != 0 && at - launched >= Qpc.Milliseconds(520) &&
            (edge >= lastEdge + 220 || progress >= takeoff + 2 && at - lastSeen >= Qpc.Milliseconds(400)))
            launched = 0;
        lastSeen = at;
        lastEdge = edge;
        WantsJump = launched == 0 && jump;
        return true;
    }

    internal void Submitted(int progress, long at)
    {
        launched = at;
        takeoff = progress;
        WantsJump = false;
    }

    internal void Reset()
    {
        lastRead = 0;
        ClearRow();
    }

    // Forget the hazard without allowing a delayed observation of the
    // previous deck to rearm it. A new race explicitly resets the clock.
    private void ClearRow()
    {
        lastSeen = launched = 0;
        lastEdge = takeoff = 0;
        WantsJump = false;
    }
}
