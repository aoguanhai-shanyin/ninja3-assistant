using OpenCvSharp;

namespace Ninja3Worker;

internal enum AbyssCoinObstacle { None, Wall, Pit }

internal sealed class AbyssCoinRoute : IDisposable
{
    private static readonly Rect LookAhead = new(320, 240, 345, 265);
    private static readonly Rect Terrain = new(232, 300, 720, 285);
    private readonly Mat gray = new();
    private readonly Mat integral = new();
    private readonly Mat mask = new();
    private readonly Mat closed = new();
    private readonly Mat kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new(3, 3));
    private readonly Mat labels = new();
    private readonly Mat stats = new();
    private readonly Mat centers = new();
    private readonly List<ScreenPoint> coins = [];

    public AbyssCoinObstacle FindObstacle(Mat rgba)
    {
        using var terrain = new Mat(rgba, Terrain);
        Cv2.CvtColor(terrain, gray, ColorConversionCodes.RGBA2GRAY);
        Cv2.Integral(gray, integral, MatType.CV_32S);
        var sums = integral.AsRows<int>();
        // The stone surface is a bright horizontal band with a dark underside.
        Span<int> heights = stackalloc int[28];
        heights.Clear();
        Span<int> near = stackalloc int[6];
        int supported = 0;
        for (int i = 0; i < heights.Length; i++)
        {
            int x = 4 + i * 24;
            double best = 27;
            for (int y = 22; y <= 220; y += 4)
            {
                double top = Mean(sums, x, y, 16);
                if (top <= 39) continue;
                double lower = Mean(sums, x, y + 43, 19);
                if (lower < 25 && top >= Mean(sums, x, y - 12, 9) - 8 && top - lower >= best)
                {
                    best = top - lower;
                    heights[i] = y;
                }
            }
            if (i < near.Length && heights[i] > 0)
                near[supported++] = heights[i];
        }
        if (supported < 3) return AbyssCoinObstacle.None;
        near[..supported].Sort();
        int floor = near[supported / 2], stable = 0;
        for (int i = 0; i < supported; i++)
            if (Math.Abs(near[i] - floor) <= 24)
                stable++;
        if (stable < 3) return AbyssCoinObstacle.None;

        for (int i = 6; i <= 19; i++)
            if (Raised(heights[i]) && Raised(heights[i + 1]) && Raised(heights[i + 2]))
                return AbyssCoinObstacle.Wall;
        for (int i = 6; i <= 15; i++)
        {
            if (!Level(heights[i - 1]) || !Level(heights[i - 2]) ||
                heights[i] != 0 || heights[i + 1] != 0 || heights[i + 2] != 0)
                continue;
            // Require a landing surface beyond the gap so effects and dark scenery are not pits.
            for (int j = i + 3; j <= i + 9; j++)
                if (Level(heights[j]) && Level(heights[j + 1]))
                    return AbyssCoinObstacle.Pit;
        }
        return AbyssCoinObstacle.None;

        bool Raised(int height) => height != 0 && floor - height is >= 70 and <= 190;
        bool Level(int height) => height != 0 && Math.Abs(height - floor) <= 24;
        static double Mean(MatRowAccessor<int> sums, int x, int y, int height)
        {
            var top = sums[y];
            var bottom = sums[y + height];
            return (bottom[x + 24] - top[x + 24] - bottom[x] + top[x]) / (24d * height);
        }
    }

    public bool HasJumpArc(Mat rgba)
    {
        using var track = new Mat(rgba, LookAhead);
        Cv2.InRange(track, new Scalar(175, 125, 0, 0), new Scalar(255, 255, 155, 255), mask);
        Cv2.MorphologyEx(mask, closed, MorphTypes.Close, kernel);
        // A rising arc needs three distinct components of at least 65 pixels each.
        const int minArea = 65;
        if (Cv2.CountNonZero(closed) < 3 * minArea) return false;
        int components = Cv2.ConnectedComponentsWithStats(closed, labels, stats, centers);
        coins.Clear();
        var blobs = stats.AsRows<int>();
        var positions = centers.AsRows<double>();
        for (int i = 1; i < components; i++)
        {
            var blob = blobs[i];
            if (blob[2] is >= 5 and <= 37 && blob[3] is >= 17 and <= 38 && blob[4] >= minArea)
            {
                var center = positions[i];
                coins.Add(new(LookAhead.X + (int)center[0], LookAhead.Y + (int)center[1]));
            }
        }
        // The safe airborne route begins with a rising gold arc. Flat rows do not request a jump.
        foreach (var first in coins)
            if (first.X is >= 345 and <= 470 && first.Y is >= 300 and <= 410)
                foreach (var second in coins)
                    if (Rises(first, second))
                        foreach (var third in coins)
                            if (Rises(second, third))
                                return true;
        return false;

        static bool Rises(ScreenPoint from, ScreenPoint to) =>
            to.X - from.X is >= 23 and <= 60 && from.Y - to.Y is >= 10 and <= 52;
    }

    public void Dispose()
    {
        mask.Dispose();
        gray.Dispose();
        integral.Dispose();
        closed.Dispose();
        kernel.Dispose();
        labels.Dispose();
        stats.Dispose();
        centers.Dispose();
    }
}
