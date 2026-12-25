using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class WorkshopCourse : IDisposable
{
    private readonly Mat gray = new(), edges = new(), white = new();

    internal static bool RelayVisible(Mat rgba) => WeekendVision.Share(rgba, new(500, 45, 278, 50),
        static p => p.Item1 > 205 && p.Item1 - p.Item0 > 21 && p.Item1 - p.Item2 > 95, step: 2) > .11;

    // A restart can land here without an active workshop policy. Check both buttons
    // and the result title and comment bar before navigating away.
    internal static ScreenPoint? SettlementBack(Mat rgba) =>
        WeekendVision.Share(rgba, new(685, 554, 40, 40),
            static p => p.Item2 >= 165 && p.Item1 >= 105 && p.Item1 - p.Item0 >= 50, step: 2) > .85 &&
        WeekendVision.Share(rgba, new(998, 552, 40, 38),
            static p => p.Item0 >= 220 && p.Item1 >= 150 && p.Item1 - p.Item2 >= 70, step: 2) > .85 &&
        WeekendVision.Share(rgba, new(747, 100, 347, 97),
            static p => WeekendVision.Minimum(p) >= 205, step: 3) > .19 &&
        WeekendVision.Share(rgba, new(1038, 26, 156, 34),
            static p => WeekendVision.Maximum(p) < 80, step: 2) > .58 &&
        WeekendVision.Share(rgba, new(1038, 26, 156, 34),
            static p => WeekendVision.Minimum(p) > 205, step: 2) > .11 ? new(769, 574) : null;

    internal ScreenPoint? FreeRelay(Mat rgba) => FreeRelay(rgba, [445, 646, 850]);

    internal ScreenPoint? FreeRelay(Mat rgba, ReadOnlySpan<int> slots)
    {
        foreach (int x in slots)
        {
            bool jade = WeekendVision.Share(rgba, new(x - 38, 442, 24, 25),
                static p => p.Item1 > 162 && p.Item1 - p.Item0 > 75 && p.Item1 > p.Item2 + 15, step: 2) > .16;
            if (jade && AbyssVision.IsFreeRelay(rgba, x, white)) return new(x, 351);
        }
        return null;
    }

    internal bool HasCourseControls(Mat rgba)
    {
        static bool Lit(Vec4b p) => WeekendVision.Minimum(p) > 217;
        return WeekendVision.Share(rgba, new(1062, 581, 70, 79), Lit, step: 2) > .14 &&
            WeekendVision.Share(rgba, new(163, 601, 57, 56), Lit, step: 2) > .12 &&
            WeekendVision.Share(rgba, new(1056, 10, 160, 35), Lit, step: 2) > .08 &&
            !RelayVisible(rgba);
    }

    // Confirm a supported ledge to the left of a sustained break. A texture change,
    // a thin seam in the floor, or a frame with no supporting floor is not a pit.
    internal int? Gap(Mat rgba)
    {
        Cv2.CvtColor(rgba, gray, ColorConversionCodes.RGBA2GRAY);
        Cv2.Blur(gray, edges, new(13, 9));
        int floor = 0, strongest = 20;
        for (int y = 395; y <= 641; y += 4)
        {
            int connected = 0, strength = 0;
            for (int x = 385; x <= 475; x += 18)
            {
                int contrast = Contrast(x, y);
                if (contrast > 28) { connected++; strength += contrast; }
            }
            if (connected < 4) continue;
            int score = strength / connected - Math.Abs(493 - y) / 5;
            if (score <= strongest) continue;
            floor = y;
            strongest = score;
        }
        if (floor == 0) return null;
        int support = 0, missing = 0, gap = 0;
        for (int x = 425; x <= 748; x += 12)
        {
            int contrast = Math.Max(Math.Max(Contrast(x, floor - 12), Contrast(x, floor + 12)), Contrast(x, floor));
            if (contrast >= Math.Max(22, strongest / 3))
            {
                if (missing >= 5 && support >= 4 && gap is >= 463 and <= 670) return gap;
                support = missing <= 2 ? support + 1 : 1;
                missing = 0;
            }
            else if (support >= 4)
            {
                if (missing++ == 0) gap = x;
                if (missing >= 6 && gap is >= 463 and <= 670) return gap;
            }
            else support = 0;
        }
        return null;

        int Contrast(int x, int y) => edges.At<byte>(y - 10, x) - edges.At<byte>(y + 16, x);
    }

    public void Dispose()
    {
        gray.Dispose();
        edges.Dispose();
        white.Dispose();
    }
}
