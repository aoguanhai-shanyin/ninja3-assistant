using OpenCvSharp;
using static Ninja3Worker.WeekendVision;

namespace Ninja3Worker;

internal static class RaceSeaObstacles
{
    internal static bool HasRisingSpikes(Mat rgba, int progress)
    {
        bool surf = progress is >= 350 and <= 430;
        bool pier = progress is >= 450 and <= 515;
        bool late = progress is >= 729 and <= 784;
        if ((!surf && !pier && !late) || rgba.Width != FrameLoop.Width ||
            rgba.Height != FrameLoop.Height || rgba.Type() != MatType.CV_8UC4)
            return false;

        // Rising poles and pier spikes have different heights. The camera can
        // also shift the final group of poles down to the pier's sampling band.
        var rows = rgba.AsRows<Vec4b>();
        if (late) return HasLateRow(rows);
        if ((!surf || FirstPair(rows, 304) == 0) && FirstPair(rows, 382) == 0) return false;
        return HasSea(rows);
    }

    // After the last puffer school the camera moves the tips from the
    // horizon to the controls. The long row below the paired rings has
    // much narrower spacing than the earlier pier. Match both silver edges,
    // the dark shafts and water on both sides at the same height.
    private static bool HasLateRow(MatRowAccessor<Vec4b> rows)
    {
        int water = 0;
        for (int x = 440; x <= 1200; x += 24)
        {
            if (Water(rows[416][x])) water++;
            if (Water(rows[488][x])) water++;
            if (Water(rows[560][x])) water++;
        }
        if (water < 36) return false;

        for (int y = 368; y <= 656; y += 24)
        {
            var tips = rows[y];
            var sides = rows[y + 24];
            var bases = rows[y + 48];
            int previous = 0;
            for (int x = 440; x <= 1200; x += 4)
            {
                if (Maximum(tips[x]) > 54 || Minimum(tips[x - 8]) < 158 ||
                    Maximum(bases[x - 4]) > 60 ||
                    !Water(sides[x - 24]) || !Water(sides[x + 24])) continue;
                if (x >= 596 && x - previous is >= 48 and <= 116) return true;
                previous = x;
            }
        }
        return false;
    }

    // After the fourth row an ice attack can clear every post. A real
    // upper ring still needs the current jump, even with no row to track.
    internal static bool HasPierLaunch(Mat rgba, int progress)
    {
        if (progress is < 463 or > 471 || rgba.Width != FrameLoop.Width ||
            rgba.Height != FrameLoop.Height || rgba.Type() != MatType.CV_8UC4)
            return false;

        if (progress <= 467 && IceOverPier(rgba.AsRows<Vec4b>())) return true;
        if (PierEdge(rgba, progress, false, out _) != 0)
            return false;

        // The top of this ring is off-screen. A dark rim and a luminous lip
        // reappear above and below the red HUD icons, 30–54 px to the right.
        var rows = rgba.AsRows<Vec4b>();
        for (int x = 580; x <= 950; x += 2)
        {
            if (Ink(rows[0], x - 4, x + 4) < 3 || Ink(rows[4], x, x + 10) < 3 ||
                Glow(rows[0], x - 34, x - 6) < 2 || Glow(rows[4], x - 30, x - 2) < 2)
                continue;
            int aligned = 0;
            for (int y = 48; y <= 56; y += 4)
                if (Ink(rows[y], x + 30, x + 54) >= 2 &&
                    Glow(rows[y], x + 6, x + 36) >= 2 && ++aligned >= 2) return true;
        }
        return false;

        static int Ink(ReadOnlySpan<Vec4b> row, int start, int end)
        {
            int count = 0;
            for (int x = start; x <= end; x += 2)
                if (Maximum(row[x]) <= 56) count++;
            return count;
        }

        static int Glow(ReadOnlySpan<Vec4b> row, int start, int end)
        {
            int count = 0;
            for (int x = start; x <= end; x += 2)
            {
                var p = row[x];
                if (p.Item0 >= 104 && p.Item2 >= 182 &&
                    p.Item1 - p.Item0 <= 64 && p.Item2 - p.Item0 >= 20) count++;
            }
            return count;
        }
    }

    // In the fourth row the ice burst destroys the posts and hides the
    // upper ring. Preserve the rising pair before the dive, while the
    // near half of the same pier and the clear jump arc are still visible.
    private static bool IceOverPier(MatRowAccessor<Vec4b> rows)
    {
        int violet = 0, white = 0;
        for (int band = 246; band <= 462; band += 108)
        {
            int before = violet + white;
            for (int y = band; y < band + 108; y += 18)
            {
                var row = rows[y];
                for (int x = 792; x <= 1140; x += 18)
                {
                    var p = row[x];
                    if (p.Item2 >= 210 && p.Item0 >= 110 && p.Item1 <= p.Item0 + 40 &&
                        p.Item2 >= p.Item0 + 35) violet++;
                    else if (p.Item2 >= 230 && p.Item0 >= 198 && p.Item1 >= 210) white++;
                }
            }
            if (violet + white - before < 8) return false;
        }
        if (violet < 40 || white < 12) return false;

        // Follow the camera during takeoff. A rope has no matching
        // crossbeam. A break underfoot cancels even during a full flash.
        for (int y = 434; y <= 562; y += 8)
        {
            int beams = 0, above = 0, below = 0;
            for (int x = 144; x <= 1080; x += 12)
            {
                var deck = rows[y][x];
                var beam = rows[y + 18][x];
                if (Water(deck) && Water(beam))
                {
                    beams = 0;
                    break;
                }
                if (x > 720) continue;
                if (IsPierBeam(deck, beam)) beams++;
                if (Water(rows[y - 38][x])) above++;
                if (Water(rows[y + 54][x])) below++;
            }
            if (beams >= 25 && above >= 18 && below >= 18 && above + below >= 48)
                return FirstPair(rows, 382, end: 1192, minimum: 376) == 0 &&
                    (y == 498 || FirstPair(rows, y - 116, end: 1192, minimum: 376) == 0) &&
                    ClearAbove(rows, 740);
        }
        return false;
    }

    private static bool IsPierBeam(Vec4b deck, Vec4b beam) =>
        deck.Item0 < 32 && deck.Item1 is >= 50 and <= 135 &&
        deck.Item2 is >= 65 and <= 157 && deck.Item2 - deck.Item1 is >= -6 and <= 34 &&
        beam.Item0 < 40 && beam.Item1 <= 90 && beam.Item2 <= 110;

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
            if (IsPierBeam(deck, beam)) beams++;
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
    private bool preparedFirstRow;
    internal bool Active => lastSeen != 0;
    internal bool WantsJump { get; private set; }

    internal bool Read(Mat rgba, int progress, long at, bool visible, bool grounded,
        Func<bool>? confirmLanding = null)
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

        // A skill can hide the previous row. The first clear frame may be
        // the only usable one. Match the slide glyph only when the actual
        // planks, the leading pair, the feet and the upper arc all agree.
        int edge = RaceSeaObstacles.PierEdge(rgba, progress, grounded || confirmLanding is not null,
            out bool jump);
        if (edge < 0 || Active && at - lastSeen > Qpc.Milliseconds(2400))
        {
            ClearRow();
            if (edge <= 0) return false;
        }
        if (edge == 0)
        {
            // The bomb slide ends at x451. At x452–454 the next row may
            // still have only one post on screen. Do not spend the next
            // jump on clear planks before its leading pair arrives.
            if (!Active && !preparedFirstRow && progress is >= 452 and <= 454)
            {
                preparedFirstRow = true;
                lastSeen = at;
            }
            return Active;
        }
        if (!Active && edge < 440) return false;

        // On a new row the front edge comes back in from the right. At low
        // capture rates the first sighting may already be inside the jump zone.
        if (launched != 0 && at - launched >= Qpc.Milliseconds(520) &&
            (edge >= lastEdge + 220 || progress >= takeoff + 2 && at - lastSeen >= Qpc.Milliseconds(400)))
            launched = 0;
        lastSeen = at;
        lastEdge = edge;
        WantsJump = launched == 0 && jump && (grounded || confirmLanding?.Invoke() == true);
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
        preparedFirstRow = false;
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
