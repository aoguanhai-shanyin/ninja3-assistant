using OpenCvSharp;
using static Ninja3Worker.WeekendVision;

namespace Ninja3Worker;

internal static class RaceSeaPierTraps
{
    internal static bool HasLowerLane(Mat rgba, int progress, bool following = false)
    {
        // The first two rows hang about 50 pixels above the planks. The
        // floating route at the same progress has a different floor.
        if (progress is < 437 or > 451 || rgba.Width != FrameLoop.Width ||
            rgba.Height != FrameLoop.Height || rgba.Type() != MatType.CV_8UC4) return false;

        var rows = rgba.AsRows<Vec4b>();
        // A palm can hide a skull. Only continue past it while this frame
        // still shows an intact pier and a clear path along the planks.
        if (!following && !HasLowSkull(rows)) return false;

        // Even a single rising spike at the far end overrides the low route.
        for (int x = 460; x <= 1152; x += 6)
            if (Maximum(rows[474][x]) <= 50 && Maximum(rows[456][x]) <= 50 &&
                Maximum(rows[432][x]) <= 50 && Maximum(rows[408][x]) <= 50) return false;

        int beams = 0, clear = 0, waterBelow = 0, missing = 0;
        for (int x = 324; x <= 1080; x += 12)
        {
            var deck = rows[498][x];
            var beam = rows[516][x];
            if (Water(deck) && Water(beam)) return false;
            if (x < 480) continue;
            bool plank = deck.Item0 < 32 && deck.Item1 is >= 50 and <= 135 &&
                deck.Item2 is >= 65 and <= 157 && deck.Item2 - deck.Item1 is >= -6 and <= 34;
            bool support = beam.Item0 < 40 && beam.Item1 <= 90 && beam.Item2 <= 110;
            if (plank && support) beams++;
            missing = plank || support ? 0 : missing + 1;
            if (missing >= 3) return false;
            if (Water(rows[456][x]) && Water(rows[474][x])) clear++;
            if (Water(rows[552][x])) waterBelow++;
        }
        return beams >= 33 && clear >= 24 && waterBelow >= 29;
    }

    private static bool HasLowSkull(MatRowAccessor<Vec4b> rows)
    {
        // Two dark eyes in a white face above a red charge. Ignore the
        // higher row, which the runner can pass without changing movement.
        for (int x = 423; x <= 1200; x += 2)
        {
            if (Maximum(rows[338][x]) >= 65 || !White(rows[346][x]) || !White(rows[354][x]) ||
                Maximum(rows[354][x - 8]) >= 65 || Maximum(rows[354][x + 8]) >= 65 ||
                !White(rows[364][x]) || Maximum(rows[378][x]) >= 65) continue;
            if (Red(rows[394][x + 2]) && (Red(rows[410][x + 2]) || Red(rows[410][x + 12]))) return true;
        }
        return false;

        static bool White(Vec4b p) => Minimum(p) > 138 && Maximum(p) - Minimum(p) < 50;
        static bool Red(Vec4b p) => p.Item0 >= 77 && p.Item1 <= 80 &&
            p.Item0 - p.Item1 > 43 && p.Item0 - p.Item2 > 44;
    }

    private static bool Water(Vec4b p) =>
        p.Item0 < 65 && p.Item1 > 120 && p.Item2 > 164 && p.Item2 >= p.Item1 + 14;
}
