using OpenCvSharp;

namespace Ninja3Worker;

// Only the local runner has a blue pointer above the distance bar. Its x position
// follows course progress even when a hit changes speed or the standings reorder.
internal enum SpringSection { None, Cave, BambooFirst, BambooLast }

internal static class RaceSprings
{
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

    internal static double CaveShare(Mat rgba) => WeekendVision.Share(rgba, Background, static p =>
        p.Item0 > 62 && p.Item0 > p.Item1 + 8 && p.Item1 > p.Item2 + 14, 12);

    internal static double BambooShare(Mat rgba) => WeekendVision.Share(rgba, Background, static p =>
        p.Item1 > 95 && p.Item1 > p.Item0 + 18 && p.Item1 > p.Item2 + 20, 12);

    // The second cave launcher sits above a step. Sliding down on its approach
    // can drive the runner into the vertical face. Once on top, Section takes
    // precedence so the runner walks onto the pad without another jump.
    internal static bool BeforeCaveStep(Mat rgba, int x) =>
        x is >= 422 and <= 427 && CaveShare(rgba) >= .5;

    internal static SpringSection Section(Mat rgba, int x, SpringSection current, bool confirmed = false)
    {
        // The earlier cave has a horizontal gate over a pit. Missing it drops
        // the runner onto an angled launcher immediately in front of a wall.
        // The later cave has a raised step before its own three launchers.
        if (x is >= 384 and <= 401 && (confirmed || CaveShare(rgba) >= .60))
            return SpringSection.Cave;

        // The step can still be ahead at x427. Stop at its crest as soon as
        // the dark face extends under the runner, before a second skating jump.
        if (x is >= 426 and <= 446 &&
            (x >= 428 || WeekendVision.Share(rgba, new Rect(320, 414, 86, 64), static p =>
                p.Item0 < 85 && p.Item1 < 58 && p.Item2 < 48, 4) >= .60) &&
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
        if (x is >= 681 and <= 692 && WeekendVision.HasJumpGlyph(rgba) &&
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
            >= 681 and <= 732 => SpringSection.BambooFirst,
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
