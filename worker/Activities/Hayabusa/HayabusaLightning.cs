using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class HayabusaLightning : IDisposable
{
    private readonly Mat quarter = new(), half = new(), blue = new(), blurred = new(), signature = new(), scores = new();
    private readonly Mat[] stance = [], feet = [];
    private readonly List<(int Left, int Right)> halos = [];

    public HayabusaLightning(string assets)
    {
        try
        {
            stance = ReadPair("hayabusa-charge-stance.png");
            feet = ReadPair("hayabusa-charge-feet.png");
        }
        catch
        {
            Dispose();
            throw;
        }

        Mat[] ReadPair(string name)
        {
            var original = Cv2.ImRead(Path.Combine(assets, name), ImreadModes.Grayscale);
            if (original.Empty())
            {
                original.Dispose();
                throw new InvalidDataException($"缺少隼白雷冲识别资源 {name}。");
            }
            return [original, original.Flip(FlipMode.Y)];
        }
    }

    public unsafe HayabusaObject? Read(Mat image, bool rgba)
    {
        Cv2.Resize(image, quarter, new Size(320, 180), interpolation: InterpolationFlags.Area);
        int red = rgba ? 0 : 2, blueChannel = rgba ? 2 : 0, channels = image.Channels();
        Span<int> darkRow = stackalloc int[146];
        for (int y = 42; y < 145; y++)
        {
            byte* p = (byte*)quarter.Ptr(y) + 25 * channels;
            int count = 0;
            for (int x = 25; x < 293; x++, p += channels)
                if (77 * p[red] + 150 * p[1] + 29 * p[blueChannel] < 45 * 256) count++;
            darkRow[y] = count;
        }
        int rope = 46, bestContrast = 0;
        for (int y = 46; y <= 140; y++)
        {
            int contrast = 2 * darkRow[y] - darkRow[y - 4] - darkRow[y + 4];
            if (contrast > bestContrast) (rope, bestContrast) = (y, contrast);
        }
        if (darkRow[rope] < .58 * 268 || bestContrast < .27 * 2 * 268) return null;

        Span<int> above = stackalloc int[321], below = stackalloc int[321];
        Span<int> sparks = stackalloc int[321], shadow = stackalloc int[321];
        above.Clear(); below.Clear(); sparks.Clear(); shadow.Clear();
        for (int dy = -35; dy < 10; dy++)
        {
            byte* p = (byte*)quarter.Ptr(rope + dy);
            for (int x = 1; x <= 320; x++, p += channels)
            {
                int b = p[blueChannel], g = p[1], r = p[red];
                if (b >= 205 && b - r >= 95 && b - g >= 55 && g >= 83 && r >= 38 && g - r < 76)
                {
                    if (dy is >= -22 and < -10) above[x]++;
                    else if (dy >= 3) below[x]++;
                }
                if (dy < -7 && b >= 208 && g >= 169 && r >= 130 && b - r >= 19) sparks[x]++;
                if (dy is >= -21 and < -6 && b < 190 && g < 83 && r < 78) shadow[x]++;
            }
        }
        for (int x = 1; x <= 320; x++)
        {
            above[x] += above[x - 1];
            below[x] += below[x - 1];
            sparks[x] += sparks[x - 1];
            shadow[x] += shadow[x - 1];
        }
        if (above[320] > .29 * 320 * 12 || below[320] > .29 * 320 * 7) return null;

        halos.Clear();
        int start = -1;
        for (int x = 0; x <= 320; x++)
        {
            bool lit = x < 320 && Fraction(above, x, 10, 12) > .29 && Fraction(below, x, 10, 7) > .39 &&
                Fraction(sparks, x, 18, 28) is > .042 and < .43 && Fraction(shadow, x, 7, 15) is > .035 and < .66;
            if (lit && start < 0) start = x;
            if (lit || start < 0) continue;
            if (x - start >= 3) halos.Add((start * 2, (x - 1) * 2));
            start = -1;
        }
        if (halos.Count == 0) return null;

        // The caster lifts the sword before crossing the rope. Damage numbers sometimes
        // cover the torso, leaving its feet visible through the same electric halo.
        Cv2.Resize(image, half, new Size(640, 360), interpolation: InterpolationFlags.Area);
        Cv2.ExtractChannel(half, blue, blueChannel);
        Cv2.GaussianBlur(blue, blurred, new Size(0, 0), 5);
        Cv2.Subtract(blurred, blue, signature);
        bool held = false;
        if (!Matches(stance, 60, 64, .67))
        {
            Cv2.GaussianBlur(blue, blurred, new Size(19, 1), 4);
            Cv2.Subtract(blurred, blue, signature);
            if (!Matches(feet, 11, 58, .73))
            {
                held = HasCasterEye(half, rgba, 2 * rope, halos);
                if (!held) return null;
            }
        }
        return new("flash", new(0, 4 * rope - 60, FrameLoop.Width, 4 * rope + 2, .5f), held);

        bool Matches(Mat[] templates, int footOffset, int margin, double threshold)
        {
            int top = 2 * rope - footOffset - 7;
            foreach (var (left, right) in halos)
            {
                int x = Math.Max(0, left - margin), end = Math.Min(640, right + margin);
                using var region = new Mat(signature, new Rect(x, top, end - x, templates[0].Height + 14));
                foreach (Mat template in templates)
                {
                    Cv2.MatchTemplate(region, template, scores, TemplateMatchModes.CCoeffNormed);
                    Cv2.MinMaxLoc(scores, out _, out double score, out _, out _);
                    if (score >= threshold) return true;
                }
            }
            return false;
        }
    }

    // During the held low-sword pose the raised-sword templates miss both the torso and feet.
    // The red eye stays inside the dark blue head, at the same height above the electric halo.
    internal static unsafe bool HasCasterEye(Mat image, bool rgba, int rope, List<(int Left, int Right)> halos)
    {
        int r = rgba ? 0 : 2, b = rgba ? 2 : 0, channels = image.Channels();
        foreach (var (left, right) in halos)
        {
            int start = Math.Max(10, left - 24), end = Math.Min(image.Width - 10, right + 24);
            for (int y = rope - 38; y <= rope - 25; y++)
                for (int x = start; x <= end; x++)
                {
                    byte* p = (byte*)image.Ptr(y) + x * channels;
                    if (p[r] < 170 || p[r] - p[1] < 90 || p[r] - p[b] < 60) continue;
                    int glint = 0, shadow = 0;
                    for (int dy = -8; dy <= 8; dy++)
                    {
                        byte* q = (byte*)image.Ptr(y + dy) + (x - 9) * channels;
                        for (int dx = -9; dx <= 9; dx++, q += channels)
                        {
                            if (q[r] < 100 && q[1] < 105 && q[b] < 198 && q[b] - q[1] >= 28) shadow++;
                            if (Math.Abs(dx) <= 3 && Math.Abs(dy) <= 3 && q[r] >= 135 &&
                                q[r] - q[1] >= 65 && q[r] - q[b] >= 40 && q[1] < 110) glint++;
                        }
                    }
                    if (glint is >= 2 and <= 9 && shadow >= 100) return true;
                }
        }
        return false;
    }

    private static double Fraction(ReadOnlySpan<int> sum, int x, int radius, int rows)
    {
        int left = Math.Max(0, x - radius), right = Math.Min(320, x + radius + 1);
        return (sum[right] - sum[left]) / (double)((right - left) * rows);
    }

    public void Dispose()
    {
        foreach (var image in stance) image.Dispose();
        foreach (var image in feet) image.Dispose();
        quarter.Dispose(); half.Dispose(); blue.Dispose(); blurred.Dispose(); signature.Dispose(); scores.Dispose();
    }
}
