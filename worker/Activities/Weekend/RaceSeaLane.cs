using OpenCvSharp;
using static Ninja3Worker.WeekendVision;

namespace Ninja3Worker;

internal static class RaceSeaLane
{
    internal static bool HasLowerLane(Mat rgba, int progress)
    {
        if (rgba.Width != FrameLoop.Width || rgba.Height != FrameLoop.Height || rgba.Type() != MatType.CV_8UC4)
            return false;

        // The pointer can be covered by an effect. Unknown progress
        // still needs all the visual evidence, never just a blue background.
        bool school = progress is >= 0 and <= 320 or >= 556 and <= 578 or >= 683 and <= 728;
        bool pier = progress is 0 or >= 620 and <= 682;
        return school && OpenSurf(rgba, progress) || pier && UnderSpikes(rgba);
    }

    private static bool OpenSurf(Mat rgba, int progress)
    {
        var rows = rgba.AsRows<Vec4b>();
        int water = 0;
        for (int x = 558; x <= 1098; x += 18)
        {
            int column = 0;
            for (int y = 390; y <= 552; y += 18)
                if (Water(rows[y][x])) column++;
            if (column < 7) return false;
            water += column;
        }
        if (water < 290) return false;

        // Demand separate red eyes with round grey bodies overhead. A diving
        // puffer near the runner vetoes the whole school, even on clear water.
        int left = int.MaxValue, right = 0;
        for (int y = 132; y <= 492; y += 6)
        {
            var row = rows[y];
            // A low fish can overlap the runner before its eye crosses x450.
            // Only count upper fish ahead. Ignore a diver already behind us.
            for (int x = y < 324 ? 450 : 360; x <= 1038; x += 6)
            {
                var eye = row[x];
                if (eye.Item0 < 160 || eye.Item1 >= 70 || eye.Item2 >= 80 ||
                    !Grey(rows[y + 18][x + 12]) || !Grey(rows[y + 30][x - 12]) ||
                    !Grey(rows[y + 30][x + 24]) || !Grey(rows[y + 48][x + 6])) continue;
                if (y >= 324) return false;
                left = Math.Min(x, left);
                right = Math.Max(x, right);
            }
        }
        if (right - left < 126) return false;

        // The runner's wake confirms the low route at all three schools.
        int foam = 0;
        for (int y = 420; y <= 564; y += 6)
        for (int x = 240; x <= 444; x += 6)
        {
            var p = rows[y][x];
            if (p.Item0 >= 110 && p.Item1 >= 194 && p.Item2 >= 210 && p.Item2 >= p.Item0 + 10 &&
                ++foam >= 14) return true;
        }

        // A camera drop can hide the wake behind the buttons at the opening.
        // Require a long, thin white crest bounded by water between the slide
        // and weapon buttons. Never infer a route from open blue sea alone.
        if (progress > 320) return false;
        for (int y = 600; y <= 702; y += 6)
        {
            int run = 0;
            for (int x = 246; x <= 330; x += 6)
            {
                var p = rows[y][x];
                bool crest = p.Item0 >= 148 && p.Item1 >= 210 && p.Item2 >= 210 &&
                    Water(rows[y - 12][x]) && Water(rows[y + 12][x]);
                run = crest ? run + 1 : 0;
                if (run >= 12) return true;
            }
        }
        return false;

        static bool Grey(Vec4b p) => Maximum(p) is >= 28 and <= 139 && Maximum(p) - Minimum(p) < 24;
    }

    private static bool UnderSpikes(Mat rgba)
    {
        var rows = rgba.AsRows<Vec4b>();
        // The hanging post has a broad black core from the sky down to the
        // sea. Spikes rising from the deck never cover these upper samples.
        int width = 0, post = 0;
        for (int x = 516; x <= 1080; x += 6)
        {
            int y = 144;
            for (; y <= 396; y += 42)
            {
                var p = rows[y][x];
                if (Maximum(p) >= 67 || Maximum(p) - Minimum(p) >= 20) break;
            }
            width = y > 396 ? width + 1 : 0;
            if (width < 4) continue;
            post = x - 6;
            break;
        }
        if (post == 0) return false;

        // The same camera shift moves both the post and the pier. Only slide
        // when there is clearance above a continuous plank and supporting beam.
        for (int floor = 474; floor <= 576; floor += 6)
        {
            if (Maximum(rows[floor - 66][post]) >= 67 || !Water(rows[floor - 30][post]) ||
                !Water(rows[floor - 12][post])) continue;
            int beams = 0, open = 0, missing = 0, blocked = 0;
            for (int x = 480; x <= 1080; x += 24)
            {
                var deck = rows[floor + 12][x];
                var beam = rows[floor + 30][x];
                if (Water(deck) && Water(beam)) break;
                bool plank = deck.Item0 < 32 && deck.Item1 is >= 50 and <= 135 &&
                    deck.Item2 is >= 65 and <= 157 && deck.Item2 - deck.Item1 is >= -6 and <= 34;
                bool support = beam.Item0 < 40 && beam.Item1 <= 90 && beam.Item2 <= 110;
                if (plank && support) beams++;
                missing = plank || support ? 0 : missing + 1;
                if (missing >= 2) break;
                bool clear = Water(rows[floor - 30][x]) && Water(rows[floor - 12][x]);
                if (clear) open++;
                blocked = clear || x < 552 ? 0 : blocked + 1;
                if (blocked >= 2) break;
                if (x == 1080 && beams >= 18 && open >= 20) return true;
            }
        }
        return false;
    }

    private static bool Water(Vec4b p) => p.Item0 < 65 && p.Item1 > 120 && p.Item2 > 164 && p.Item2 >= p.Item1 + 14;
}
