using OpenCvSharp;

namespace Ninja3Worker;

internal static class XumiCombat
{
    private const int Rays = 48;
    private static readonly Point[,] Skill = Ring(55, 60, 34, 54);
    private static readonly Point[,] Formation = Ring(635, 618, 42, 50);

    public static ScreenPoint? ReadyFormation(Mat rgba)
    {
        int bright = 0;
        for (int ray = 0; ray < Rays; ray++)
            for (int row = 0; row < Formation.GetLength(0); row++)
            {
                var point = Formation[row, ray];
                if (WeekendVision.Minimum(rgba.At<Vec4b>(point.Y, point.X)) < 205) continue;
                bright++;
                break;
            }
        return bright >= Rays * .85 ? new(635, 618) : null;
    }

    public static ScreenPoint? ReadyNinjutsu(Mat rgba, Mat gray)
    {
        using var glyph = new Mat(gray, new Rect(28, 39, 56, 46));
        Cv2.MeanStdDev(glyph, out _, out Scalar deviation);
        if (deviation.Val0 < 35)
            return null;
        int dark = 0, contrast = 0, edges = 0, leftContrast = 0, leftEdges = 0, gold = 0, pink = 0;
        Span<int> light = stackalloc int[11];
        for (int ray = 0; ray < Rays; ray++)
        {
            bool edge = false;
            for (int i = 0; i < light.Length; i++)
            {
                var p = Skill[i, ray];
                light[i] = gray.At<byte>(p.Y, p.X);
                if (i > 0 && Math.Abs(light[i] - light[i-1]) >= 55) edge = true;
            }
            if (light[2] < 45) dark++;
            bool strong = Median(light[4], light[5], light[6]) - light[2] >= 20;
            if (strong) contrast++;
            if (edge) edges++;
            if (ray is < 12 or > 36) continue;
            if (strong) leftContrast++;
            if (edge) leftEdges++;
            var a = Color(4, ray); var b = Color(5, ray); var c = Color(6, ray);
            int r = Median(a.Item0, b.Item0, c.Item0);
            int g = Median(a.Item1, b.Item1, c.Item1);
            int blue = Median(a.Item2, b.Item2, c.Item2);
            if (ray >= 24 && r >= 170 && g >= 100 && blue < 100 && r-g >= 20 && g-blue >= 30) gold++;
            if (ray < 24 && r >= 175 && r-g >= 35 && r-blue >= 35 && g >= 65 && blue >= 45) pink++;
        }
        return dark >= Rays * .52 && (contrast >= Rays * .58 && edges >= Rays * .72 ||
            leftContrast >= 20 && leftEdges >= 20 && gold >= 11 && pink >= 10) ? new(55, 60) : null;

        Vec4b Color(int radius, int ray)
        {
            var p = Skill[radius, ray];
            return rgba.At<Vec4b>(p.Y, p.X);
        }
    }

    private static int Median(int a, int b, int c) => a + b + c - Math.Min(a, Math.Min(b, c)) - Math.Max(a, Math.Max(b, c));

    private static Point[,] Ring(int x, int y, int first, int last)
    {
        var points = new Point[(last - first) / 2 + 1, Rays];
        for (int r = first; r <= last; r += 2)
            for (int n = 0; n < Rays; n++)
            {
                double angle = Math.Tau * n / Rays;
                points[(r - first) / 2, n] = new((int)Math.Round(x + r * Math.Cos(angle)),
                    (int)Math.Round(y + r * Math.Sin(angle)));
            }
        return points;
    }
}
