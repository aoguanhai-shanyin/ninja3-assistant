using OpenCvSharp;

namespace Ninja3Worker;

// Read only the small, fixed-font rank tags (0/3, 2/2, etc.) on the verified
// Snow talent panel. This is not screen-wide OCR and never drives combat.
internal static class WarmSnowTalentRanks
{
    internal readonly record struct Node(int Column, ScreenPoint Point, int Rank, int MaxRank);
    internal static readonly int[][] X = [[76, 199, 321], [959, 1081, 1204], [516, 639, 762]];
    private static readonly byte[][] Glyphs =
    [
        [0x38,0xfc,0xce,0xc6,0x86,0x87,0x87,0x87,0x87,0xc6,0xc6,0xee,0x7c,0x10],
        [0x7f,0x7f,0x70,0xf0,0xf0,0xf0,0xf0,0xf0,0xf0,0xf0,0xf0,0xf0,0x70,0x60],
        [0x18,0x7e,0x77,0xe3,0xe1,0x60,0x70,0x30,0x18,0x1c,0x0e,0x0f,0xff,0xff],
        [0x18,0x7e,0xe7,0xc3,0xc0,0x60,0x78,0x70,0xc0,0xc0,0xc3,0xc3,0xff,0x3c],
        [0x80,0xc0,0xc0,0x70,0x70,0x30,0x38,0x08,0x0c,0x0c,0x07,0x07,0x03,0x03],
    ];

    internal static Node[] Read(Mat rgba)
    {
        const int y0 = 72;
        var result = new List<Node>();
        for (int column = 0; column < X.Length; column++)
        foreach (int x in X[column])
        {
            using var region = new Mat(rgba, new Rect(x + 7, y0, 39, 463));
            using var mask = new Mat();
            Cv2.InRange(region, new Scalar(201,201,201,0), Scalar.All(255), mask);
            using var labels = new Mat();
            using var stats = new Mat();
            using var centroids = new Mat();
            int count = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centroids);
            var glyphs = new List<Rect>();
            for (int i = 1; i < count; i++)
            {
                var r = new Rect(stats.At<int>(i,0), stats.At<int>(i,1), stats.At<int>(i,2), stats.At<int>(i,3));
                if (r.Width is >= 3 and <= 12 && r.Height is >= 11 and <= 16 && stats.At<int>(i,4) >= 17)
                    glyphs.Add(r);
            }
            foreach (var slash in glyphs)
            {
                if (Classify(mask, slash) != 4) continue;
                var left = glyphs.Where(g => Math.Abs(g.Y-slash.Y)<=2 && slash.X-g.Right is >= 0 and <= 4).ToArray();
                var right = glyphs.Where(g => Math.Abs(g.Y-slash.Y)<=2 && g.X-slash.Right is >= 0 and <= 4).ToArray();
                if (left.Length != 1 || right.Length != 1) continue;
                int n = Classify(mask, left[0]), max = Classify(mask, right[0]);
                int y = y0 + slash.Y - 29;
                if (y >= 72 && y <= 501 && max is >= 1 and <= 3 && n >= 0 && n <= max)
                    result.Add(new Node(column, new ScreenPoint(x,y), n,max));
            }
        }
        return result.ToArray();
    }

    private static int Classify(Mat mask, Rect rect)
    {
        using var glyph = new Mat(mask, rect);
        Span<int> distance = stackalloc int[Glyphs.Length];
        for (int y = 0; y < 14; y++)
        {
            int bits = 0;
            for (int x = 0; x < 8; x++)
                if (glyph.At<byte>(y * rect.Height / 14, x * rect.Width / 8) > 0) bits |= 1 << x;
            for (int g = 0; g < Glyphs.Length; g++)
                distance[g] += System.Numerics.BitOperations.PopCount((uint)(bits ^ Glyphs[g][y]));
        }
        int best = -1, low = int.MaxValue, runnerUp = int.MaxValue;
        for (int g = 0; g < distance.Length; g++)
        {
            int d = distance[g];
            if (d < low) { runnerUp = low; low = d; best = g; }
            else if (d < runnerUp) runnerUp = d;
        }
        return low <= 32 && runnerUp-low >= 5 ? best : -1;
    }
}
