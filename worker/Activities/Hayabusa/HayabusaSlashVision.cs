using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class HayabusaSlashVision : IDisposable
{
    private const int Top = 95;
    private readonly Mat half = new(), mask = new(240, 640, MatType.CV_8UC1);
    private readonly Mat royalMask = new(240, 640, MatType.CV_8UC1), oriented = new(), closed = new(),
        labels = new(), stats = new(), centers = new();
    private readonly Mat kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
    private readonly List<(Rect Box, int Direction)> ridges = [];
    private readonly List<HayabusaObject> supported = [];

    public unsafe void AddTo(List<HayabusaObject> attacks, Mat image, bool rgba)
    {
        using var band = new Mat(image, new Rect(0, Top, 1280, 480));
        Cv2.Resize(band, half, mask.Size(), interpolation: InterpolationFlags.Area);
        int channels = image.Channels(), red = rgba ? 0 : 2, blue = rgba ? 2 : 0;
        int height = half.Height, width = half.Width;
        Span<int> darkRows = stackalloc int[240];
        int blueCount = 0;
        for (int y = 0; y < height; y++)
        {
            byte* pixel = (byte*)half.Ptr(y), output = (byte*)mask.Ptr(y), fill = (byte*)royalMask.Ptr(y);
            int dark = 0;
            for (int x = 0; x < width; x++, pixel += channels)
            {
                int b = pixel[blue], g = pixel[1], r = pixel[red];
                output[x] = b >= 155 && g >= 113 && r >= 58 && b - r >= 27 && b - g >= 9 && g - r >= 5
                    ? (byte)255 : (byte)0;
                bool royal = b > 144 && b - g > 81 && b - r > 117 && r < 62;
                fill[x] = royal ? (byte)255 : (byte)0;
                if (royal) blueCount++;
                if (x is >= 65 and < 575 && 77 * r + 150 * g + 29 * b < 38 * 256) dark++;
            }
            darkRows[y] = dark;
        }
        Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        ridges.Clear();
        supported.Clear();
        foreach (var contour in contours)
        {
            Rect bounds = Cv2.BoundingRect(contour);
            int w = bounds.Width, h = bounds.Height;
            if (w is < 10 or > 87 || h is < 10 or > 87 || w < .45 * h || w > 2 * h || Math.Max(w, h) < 11)
                continue;
            var box = new Rect(2 * bounds.X, Top + 2 * bounds.Y, 2 * w, 2 * h);
            if (box.X + w <= 145 || box.Y + h is < 175 or > 535)
                continue;
            var moments = Cv2.Moments(contour);
            double area = moments.M00, denom = Math.Sqrt(moments.Mu20 * moments.Mu02);
            if (area < 8 || area < .05 * w * h || area > .68 * w * h || denom <= 0)
                continue;
            double slopeCorrelation = moments.Mu11 / denom;
            if (Math.Abs(slopeCorrelation) >= .91 && HasBlueFill(box))
                ridges.Add((box, Math.Sign(slopeCorrelation)));
        }

        // The fan consists of several parallel crescents. Keep the individual hitboxes
        // so that the upper and lower fans leave their actual escape gap.
        ridges.Sort(static (a, b) => CenterX(a.Box).CompareTo(CenterX(b.Box)));
        foreach (var (box, direction) in ridges)
        {
            int first = -1, last = -1, count = 0;
            foreach (var (peer, slope) in ridges)
            {
                int x = CenterX(peer);
                if (slope != direction || Math.Abs(x - CenterX(box)) > 238 ||
                    Math.Abs(CenterY(peer) - CenterY(box)) > 68 || last >= 0 && x - last < 21) continue;
                if (first < 0) first = x;
                last = x;
                count++;
            }
            if (count >= 3 && last - first >= 60)
                supported.Add(new("slash", new(box.X, box.Y, box.Right, box.Bottom, .5f)));
        }
        if (supported.Count >= 3)
            foreach (var blade in supported)
                if (!attacks.Any(existing => existing.Kind == "slash" && existing.Body.Overlap(blade.Body) > .45))
                    attacks.Add(blade);
        if (blueCount >= 170)
        {
            int rope = 49, best = 0;
            for (int y = 49; y < 224; y++)
            {
                int contrast = 2 * darkRows[y] - darkRows[y - 5] - darkRows[y + 5];
                if (contrast > best) (rope, best) = (y, contrast);
            }
            if (best >= 327 && darkRows[rope] >= 230)
            {
                AddFronts(rope, -1, red, blue, attacks);
                AddFronts(rope, 1, red, blue, attacks);
            }
        }

        bool HasBlueFill(Rect box)
        {
            int count = 0, bluePixels = 0;
            for (int y = box.Y; y < box.Bottom; y += 3)
            {
                byte* row = (byte*)image.Ptr(y);
                for (int x = box.X; x < box.Right; x += 3)
                {
                    byte* pixel = row + x * channels;
                    int b = pixel[blue], r = pixel[red];
                    if (b > 144 && b - pixel[1] > 81 && b - r > 117 && r < 62) bluePixels++;
                    count++;
                }
            }
            return bluePixels >= .029 * count;
        }
    }

    private static int CenterX(Rect box) => box.X + box.Width / 2;
    private static int CenterY(Rect box) => box.Y + box.Height / 2;

    // The early fan is a solid wedge before the three individual crescent highlights separate.
    // Read each side outward from the rope, preserving the gap between opposing fans.
    private unsafe void AddFronts(int rope, int side, int red, int blueChannel, List<HayabusaObject> attacks)
    {
        int near = rope + side * 4;
        int rows = Math.Min(69, side < 0 ? near + 1 : royalMask.Rows - near);
        using var region = new Mat(royalMask, new Rect(0, side < 0 ? near - rows + 1 : near, royalMask.Cols, rows));
        if (side < 0) Cv2.Flip(region, oriented, FlipMode.X);
        else region.CopyTo(oriented);
        Cv2.MorphologyEx(oriented, closed, MorphTypes.Close, kernel);
        int count = Cv2.ConnectedComponentsWithStats(closed, labels, stats, centers);
        for (int i = 1; i < count; i++)
        {
            int x = stats.At<int>(i, 0), y = stats.At<int>(i, 1), w = stats.At<int>(i, 2), h = stats.At<int>(i, 3);
            int area = stats.At<int>(i, 4);
            if (y > 4 || h < 19 || w is < 50 or > 336 || area < 850) continue;
            var left = CheckEdge(x, y, w, h, i, area, 1);
            var right = CheckEdge(x, y, w, h, i, area, -1);
            if (left.HasValue == right.HasValue) continue;
            var body = (left ?? right)!.Value;
            if (!attacks.Any(a => a.Kind == "slash" && a.Body.Overlap(body) > .45))
                attacks.Add(new("slash", body));
        }

        PlayerBody? CheckEdge(int x, int y, int w, int h, int label, int area, int direction)
        {
            Span<int> depths = stackalloc int[20], edges = stackalloc int[20], widths = stackalloc int[20];
            int n = 0;
            for (int depth = 7; depth < Math.Min(h, 46); depth += 2)
            {
                byte* row = (byte*)oriented.Ptr(y + depth) + x;
                int* group = (int*)labels.Ptr(y + depth) + x;
                int first = w, last = -1, colored = 0, all = 0;
                for (int j = 0; j < w; j++)
                {
                    if (row[j] == 0) continue;
                    all++;
                    if (group[j] != label) continue;
                    first = Math.Min(first, j);
                    last = j;
                    colored++;
                }
                if (colored < 4) continue;
                depths[n] = depth;
                edges[n] = direction == 1 ? first : last;
                widths[n++] = all;
            }
            if (n < 7) return null;
            Span<double> slopes = stackalloc double[190], residual = stackalloc double[20];
            int pairs = 0;
            for (int a = 0; a < n; a++)
                for (int b = a + 4; b < n; b++)
                    slopes[pairs++] = (edges[b] - edges[a]) / (double)(depths[b] - depths[a]);
            double slope = Median(slopes[..pairs]);
            if (slope * direction is < .27 or > 2.55 || slope * direction * (depths[n - 1] - depths[0]) < 7) return null;
            for (int j = 0; j < n; j++) residual[j] = edges[j] - slope * depths[j];
            double intercept = Median(residual[..n]);
            for (int j = 0; j < n; j++) residual[j] = Math.Abs(edges[j] - slope * depths[j] - intercept);
            if (Median(residual[..n]) > 4.5) return null;

            int blueRows = 0, darkRows = 0, wideRows = 0, litRows = 0, lightRows = 0, channels = half.Channels();
            for (int j = 0; j < n; j++)
            {
                int depth = y + depths[j];
                byte* row = (byte*)oriented.Ptr(depth) + x;
                byte* pixels = (byte*)half.Ptr(near + side * depth) + x * channels;
                int edge = (int)Math.Round(depths[j] * slope + intercept);
                bool lit = false, light = false;
                for (int c = Math.Max(-x, edge - 8); c <= Math.Min(639 - x, edge + 8); c++)
                {
                    byte* pix = pixels + c * channels;
                    int b = pix[blueChannel], g = pix[1], r = pix[red];
                    if (b < 180 || g < 118 || r < 75 || b - r < 23 || b - g < 6 || g - r < 4) continue;
                    lit = true;
                    light |= g >= 155 && r >= 110;
                }
                if (lit) litRows++;
                if (light) lightRows++;
                int available = 0, strong = 0, dark = 0;
                for (int offset = 3; offset < 27; offset++)
                {
                    int column = edge + direction * offset;
                    if ((uint)column >= (uint)w) continue;
                    available++;
                    if (row[column] != 0) strong++;
                    byte* pixel = pixels + column * channels;
                    if (pixel[blueChannel] < 94 && pixel[1] < 58 && pixel[red] < 48) dark++;
                }
                if (available < 10) continue;
                if (strong >= 7) blueRows++;
                if (dark != 0) darkRows++;
                if (widths[j] >= 18) wideRows++;
            }
            bool mature = area >= 3200 && w >= 95;
            if (blueRows < 7 || darkRows < 2 || wideRows < 7 ||
                !mature && (Math.Abs(slope) < .52 || litRows < 8 || lightRows < 5)) return null;
            int tip = x + Math.Clamp((int)Math.Round(intercept), 0, w - 1);
            int back = Math.Clamp(tip + direction * 22, x, x + w - 1);
            int top = near + side * y, bottom = top + side * Math.Min(h, 65);
            return new PlayerBody(2 * Math.Min(tip, back), Top + 2 * Math.Min(top, bottom),
                2 * Math.Max(tip, back), Top + 2 * Math.Max(top, bottom), .5f);
        }
    }

    private static double Median(Span<double> numbers)
    {
        numbers.Sort();
        return (numbers[(numbers.Length - 1) / 2] + numbers[numbers.Length / 2]) / 2;
    }

    public void Dispose()
    {
        kernel.Dispose();
        centers.Dispose();
        stats.Dispose();
        labels.Dispose();
        closed.Dispose();
        oriented.Dispose();
        royalMask.Dispose();
        half.Dispose();
        mask.Dispose();
    }
}
