using OpenCvSharp;

namespace Ninja3Worker;

// Only the local runner has a blue pointer above the distance bar. Its x position
// follows course progress even when a hit changes speed or the standings reorder.
internal enum SpringSection { None, Cave, BambooFirst, BambooLast }

internal static class RaceSprings
{
    // Ninjutsu can cover the entire approach once the runner lands below the kite.
    internal const int FirstBambooLanding = 677;

    internal static SpringSection Read(Mat rgba, SpringSection current = SpringSection.None) =>
        Section(rgba, ProgressX(rgba), current);

    internal static int ProgressX(Mat rgba)
    {
        var rows = rgba.AsRows<Vec4b>();
        var bar = rows[39];
        int run = 0;
        // A complete portrait and the first non-blue pixel are needed even
        // when the runner is next to the flag at x914.
        for (int x = 238; x < 950; x++)
        {
            if (Blue(bar[x]))
            {
                run++;
                continue;
            }
            if (run is >= 40 and <= 44)
            {
                int center = x - (run + 1) / 2;
                // Check the taper under the portrait, not just a horizontal blue patch.
                var tip = rows[51];
                if (Blue(tip[center]) && !Blue(tip[center - 12]) && !Blue(tip[center + 12]))
                    return center;
            }
            run = 0;
        }
        return 0;

        static bool Blue(Vec4b p) => p.Item0 is >= 41 and <= 53 && p.Item1 is >= 76 and <= 88 &&
            p.Item2 is >= 157 and <= 169;
    }

    private static readonly Rect Background = new(135, 124, 955, 301);

    internal static double CaveShare(Mat rgba) => WeekendVision.Share(rgba, Background, Cave, 12);

    internal static double BambooShare(Mat rgba) => WeekendVision.Share(rgba, Background, static p =>
        p.Item1 > 95 && p.Item1 > p.Item0 + 18 && p.Item1 > p.Item2 + 20, 12);

    // The second cave launcher sits above a step. Sliding down on its approach
    // can drive the runner into the vertical face. Once on top, Section takes
    // precedence so the runner walks onto the pad without another jump.
    internal static bool BeforeCaveStep(Mat rgba, int x) =>
        x is >= 422 and <= 427 && CaveShare(rgba) >= .5 ||
        x is >= 428 and <= 431 && ReadCaveStep(rgba) == CaveStep.Ahead;

    private enum CaveStep { Unknown, Ahead, Crest }

    // Find the upper deck's vertical face, with clear cave on its left and
    // a brown lip above the rock. The standings hide the far right lip.
    private static CaveStep ReadCaveStep(Mat rgba)
    {
        if (CaveShare(rgba) < .5) return CaveStep.Unknown;
        var rows = rgba.AsRows<Vec4b>();
        var middle = rows[362];
        for (int edge = 176; edge <= 1264; edge += 8)
        {
            if (!Rock(middle[edge + 8]) ||
                WeekendVision.Share(rgba, new(edge, 330, 16, 88), Rock, 8) < .80 ||
                WeekendVision.Share(rgba, new(edge - 42, 330, 32, 88), Cave, 8) < .53 ||
                edge < 1180 && WeekendVision.Share(rgba, new(edge + 12, 254, 24, 48),
                    static p => p.Item0 > 70 && p.Item0 > p.Item1 + 14 && p.Item1 > p.Item2 + 5, 8) < .45)
                continue;

            // A blocked runner can be pushed to the left of the usual foot
            // position. A visible body below the lip still needs the jump.
            int left = Math.Max(0, edge - 200);
            if (WeekendVision.Share(rgba, new(left, 345, edge - left, 127), CoolHighlight, 4) > .08)
                return CaveStep.Ahead;
            if (edge <= 420) return CaveStep.Crest;

            // A high takeoff leaves a dark jump streak above a clear lower
            // lane. Let this arc fall onto the deck before the shortest pad.
            if (edge <= 720 && WeekendVision.Share(rgba, new(95, 318, Math.Min(550, edge) - 95, 160),
                Cave, 6) >= .90)
            {
                if (WeekendVision.Share(rgba, new(290, 158, 210, 75),
                    static p => p.Item0 < 84 && p.Item1 < 66 && p.Item2 < 48, 3) >= .10)
                    return CaveStep.Crest;
                // A lit silhouette without the streak cannot establish the arc.
                if (WeekendVision.Share(rgba, new(290, 110, 255, 175), CoolHighlight, 3) >= .07)
                    return CaveStep.Unknown;
            }
            return CaveStep.Ahead;
        }
        // The left edge can leave the screen before the next progress tick.
        // Require the brown top and broad dark face together under the runner.
        return WeekendVision.Share(rgba, new(112, 414, 500, 62), Rock, 6) >= .90 &&
            WeekendVision.Share(rgba, new(112, 330, 500, 66), static p => p.Item0 > 70 &&
                p.Item0 > p.Item1 + 14 && p.Item1 > p.Item2 + 5 && p.Item1 < 98, 6) >= .45
            ? CaveStep.Crest : CaveStep.Unknown;
    }

    private static bool CoolHighlight(Vec4b p) => p.Item2 > 95 && p.Item2 + 15 >= p.Item0 && p.Item1 > 85;
    private static bool Rock(Vec4b p) => p.Item0 < 85 && p.Item1 < 58 && p.Item2 < 48;
    private static bool Cave(Vec4b p) => p.Item0 > 62 && p.Item0 > p.Item1 + 8 && p.Item1 > p.Item2 + 14;

    internal static SpringSection Section(Mat rgba, int x, SpringSection current, bool confirmed = false)
    {
        // The earlier cave has a horizontal gate over a pit. Missing it drops
        // the runner onto an angled launcher immediately in front of a wall.
        // The later cave has a raised step before its own three launchers.
        if (x is >= 384 and <= 401 && (confirmed || CaveShare(rgba) >= .60))
            return SpringSection.Cave;

        // The progress marker can lead or lag the step. A visible face may
        // override the usual entry until the launcher has taken control.
        if (x is >= 425 and <= 431 && (current != SpringSection.Cave || x == 425))
        {
            var step = ReadCaveStep(rgba);
            if (step == CaveStep.Crest || step == CaveStep.Ahead && current == SpringSection.Cave)
                return SpringSection.Cave;
            if (step == CaveStep.Ahead) return SpringSection.None;
        }

        if (x is >= 426 and <= 446 &&
            (x >= 428 || current == SpringSection.Cave ||
                WeekendVision.Share(rgba, new Rect(320, 414, 86, 64), Rock, 4) >= .60) &&
            (confirmed && x >= 428 || CaveShare(rgba) >= .26))
            return SpringSection.Cave;

        // The wall can cover the whole camera. Sustain a known section for
        // those frames only. Clear ground at x402 must restore skating.
        if (current == SpringSection.Cave && x is >= 384 and <= 405 or >= 426 and <= 446 &&
            WeekendVision.Share(rgba, Background, static p =>
                p.Item0 < 18 && p.Item1 < 18 && p.Item2 < 18, 12) >= .60)
            return SpringSection.Cave;

        // After the first wall, the camera pans down to the lower runway.
        // One more jump here overshoots the second pad. An upper platform
        // or open air at the same progress still needs ordinary movement.
        if (x is >= 715 and <= 717 && RaceBambooLane.BambooRunway(rgba, landing: true))
            return SpringSection.BambooLast;

        // Missing the kite leaves a ground launcher in front of an earlier wall.
        // A pit jump skips the pad. As the camera climbs, the deck disappears.
        // Only an existing walk may follow that arc to the next kite.
        if (x is >= FirstBambooLanding and <= 692 && WeekendVision.HasJumpGlyph(rgba) &&
            (current == SpringSection.BambooFirst ? BambooShare(rgba) >= .30 :
                x <= 690 && RaceBambooLane.BambooRunway(rgba)))
            return SpringSection.BambooFirst;

        // Controls can return from automatic flight as early as x694.
        // A dash on that first live frame carries the runner over the x705 pad.
        if (x is >= 693 and <= 710 or >= 718 and <= 729 && (confirmed || BambooShare(rgba) >= .30))
            return x < 718 ? SpringSection.BambooFirst : SpringSection.BambooLast;

        // Slowed runners can still be on the ground at the normal exit marker.
        // Keep walking only while the same wall is ahead, never across the gap
        // between the two launchers or on the clear platform above the wall.
        bool atWall = current switch
        {
            SpringSection.BambooFirst => x is >= 702 and <= 713,
            SpringSection.BambooLast => x is >= 718 and <= 732,
            _ => false
        };
        if (atWall && WeekendVision.Share(rgba, new Rect(485, 180, 675, 285), static p =>
            p.Item0 < 18 && p.Item1 < 18 && p.Item2 < 18, 12) >= .15)
            return current;
        return SpringSection.None;
    }
}

// Lightning can hide the cave on the approach. Ninjutsu can turn the entire
// bamboo forest gray. Carry only the map identity through a short effect, never
// a position or an input. Each decision still needs the live distance pointer.
internal sealed class RaceSpringApproach
{
    private SpringSection candidate, confirmed;
    private long lastStrong, validUntil;
    internal int Progress { get; private set; }

    internal SpringSection Read(Mat rgba, SpringSection current, bool obscured, long at = 0)
    {
        if (at == 0) at = Qpc.Now;
        int x = Progress = RaceSprings.ProgressX(rgba);
        var map = x switch
        {
            >= 374 and <= 405 or >= 414 and <= 446 => SpringSection.Cave,
            >= RaceSprings.FirstBambooLanding and <= 732 => SpringSection.BambooFirst,
            _ => SpringSection.None
        };
        if (map == SpringSection.None) return SpringSection.None;
        if (!obscured && (map == SpringSection.Cave ? RaceSprings.CaveShare(rgba) :
            RaceSprings.BambooShare(rgba)) >= .60)
        {
            if (candidate == map && at > lastStrong && at - lastStrong <= Qpc.Milliseconds(500))
            {
                confirmed = map;
                validUntil = at + Qpc.Milliseconds(8000);
            }
            candidate = map;
            lastStrong = at;
        }
        bool known = confirmed == map && at <= validUntil;
        if (obscured && !known) return SpringSection.None;
        return RaceSprings.Section(rgba, x, current, known);
    }

    internal void Reset()
    {
        candidate = confirmed = SpringSection.None;
        lastStrong = validUntil = 0;
        Progress = 0;
    }
}
