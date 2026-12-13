using OpenCvSharp;

namespace Ninja3Worker;

internal static class WarmSnowUnlabelledPortal
{
    private static readonly (double X, double Y)[] Rays = Enumerable.Range(0, 24)
        .Select(i => (Math.Cos(i * Math.Tau / 24), Math.Sin(i * Math.Tau / 24))).ToArray();

    internal static ScreenPoint? Read(Mat rgba)
    {
        int width = rgba.Width;
        if (width != FrameLoop.Width || rgba.Height != FrameLoop.Height || rgba.Type() != MatType.CV_8UC4) return null;
        ScreenPoint? best = null;
        double strength = 0;
        for (int y = 392; y < 450; y += 7)
        for (int x = 85; x < 1268; x += 7)
        {
            if (!Interior(rgba.At<Vec4b>(y,x))) continue;
            int dark = 0, inner = 0;
            for (int row = y - 37; row < y + 40; row += 16)
            for (int col = Math.Max(x - 44, 0); col < Math.Min(x + 45, width); col += 16)
            {
                inner++;
                if (Interior(rgba.At<Vec4b>(row,col))) dark++;
            }
            if (dark < .88 * inner) continue;
            int visible = 0, hit = 0, strong = 0;
            foreach (var (dx,dy) in Rays)
            {
                if (x + 118 * dx < 0 || x + 118 * dx >= width) continue;
                visible++;
                bool lit = false, saturated = false;
                for (int d = 108; d < 144; d += 3)
                {
                    int col = (int)(x + d * dx), row = (int)(y + d * dy);
                    if ((uint)col >= width) continue;
                    var p = rgba.At<Vec4b>(row,col);
                    lit |= p.Item0 >= 100 && p.Item1 >= 192 && p.Item2 >= 222 && p.Item1 - p.Item0 >= 14;
                    saturated |= p.Item0 >= 82 && p.Item1 >= 155 && p.Item2 >= 208 &&
                        p.Item1 - p.Item0 >= 42 && p.Item2 - p.Item0 >= 65;
                }
                if (lit) hit++;
                if (saturated) strong++;
            }
            if (visible < 14 || hit < Math.Max(13,.69 * visible) || strong < 6) continue;
            double score = (double)hit / visible + strong / 240.0 - Math.Abs(y - 423) / 1000.0;
            if (score <= strength) continue;
            strength = score;
            best = new(Math.Clamp(x, 42, 1246), y);
        }
        return best;

        static bool Interior(Vec4b p) => p.Item0 < 113 && p.Item2 < 155 && p.Item2 - p.Item0 is > 15 and < 83;
    }
}
