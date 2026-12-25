using OpenCvSharp;

namespace Ninja3Worker;

internal interface IBountyRankMatcher
{
    bool AlignedSFromCapture(Mat bottomUp, ScreenPoint point);
    bool IsS(Mat gray, ScreenPoint point, int slot);
}

// Both S boards use the same grayscale template, search area and squared error.
internal sealed class BountyBadgeMatcher : IBountyRankMatcher, IDisposable
{
    private const int Width = 110, Height = 75;
    private const int Block = 5;
    private const double Limit = .012 * 74 * 45 * 255 * 255;
    private readonly Mat template;
    private readonly Mat scores = new(), leading = new(), sums = new();
    private readonly (int X, int Y, int Sum)[] blocks;
    private readonly byte[] previous = new byte[6 * Width * Height];
    private readonly bool[] matches = new bool[6];
    private readonly float[] errors = new float[6];
    private byte cached;

    public BountyBadgeMatcher(string assets)
    {
        using var image = Cv2.ImRead(Path.Combine(assets, "rank-s.png"), ImreadModes.Color);
        if (image.Width != 74 || image.Height < 45)
            throw new InvalidDataException("S 级悬赏徽记模板应为 74 像素宽，至少 45 像素高。");
        template = new Mat(45, 74, MatType.CV_8UC1);
        // Keep the template's original Pillow RGB-to-L rounding.
        for (int y = 0; y < 45; y++)
            for (int x = 0; x < 74; x++)
            {
                Vec3b pixel = image.At<Vec3b>(y, x);
                template.Set(y, x, (byte)((7471 * pixel.Item0 + 38470 * pixel.Item1 + 19595 * pixel.Item2 + 32768) >> 16));
            }
        BlockSums(template);
        // The darkest blocks rule out empty parchment first.
        blocks = [.. (from y in Enumerable.Range(0, template.Rows / Block)
                      from x in Enumerable.Range(0, template.Cols / Block)
                      let sum = sums.At<int>(y * Block, x * Block)
                      orderby sum
                      select (x * Block, y * Block, sum))];
    }

    public ReadOnlySpan<float> Errors(Mat gray, ReadOnlySpan<ScreenPoint> badges)
    {
        // Diagnostics need all scores, including the best non-match.
        for (int i = 0; i < badges.Length; i++)
        {
            using var search = new Mat(gray, new Rect(badges[i].X, badges[i].Y, Width, Height));
            Cv2.MatchTemplate(search, template, scores, TemplateMatchModes.SqDiff);
            Cv2.MinMaxLoc(scores, out double min, out _);
            errors[i] = (float)(min / (74 * 45 * 255d * 255d));
        }
        return errors.AsSpan(0, badges.Length);
    }

    public bool AlignedSFromCapture(Mat bottomUp, ScreenPoint point)
    {
        // Check both possible placements from this capture before converting the list.
        using var strip = new Mat(bottomUp, new Rect(point.X, bottomUp.Rows - point.Y - 3 - 45, 19 + 74, 45));
        Cv2.CvtColor(strip, leading, ColorConversionCodes.RGBA2GRAY);
        Cv2.Flip(leading, leading, FlipMode.X);
        // A settled card and the first fully visible sliding card are 19 px
        // apart. A passing position also proves the minimum passes. Search
        // the complete window for every other offset, with the same cutoff.
        // Leave a margin to the .012 threshold. Near misses, other
        // layouts and partially visible cards always use the full matcher.
        const double limit = .009 * 74 * 45 * 255 * 255;
        using var settled = new Mat(leading, new Rect(19, 0, 74, 45));
        if (Cv2.Norm(settled, template, NormTypes.L2SQR) < limit) return true;
        using var sliding = new Mat(leading, new Rect(0, 0, 74, 45));
        return Cv2.Norm(sliding, template, NormTypes.L2SQR) < limit;
    }

    public unsafe bool IsS(Mat gray, ScreenPoint point, int slot)
    {
        var prior = previous.AsSpan(slot * Width * Height, Width * Height);
        byte* start = (byte*)gray.Ptr(point.Y) + point.X;
        long stride = gray.Step();
        int flag = 1 << slot;
        bool same = (cached & flag) != 0;
        for (int y = 0; same && y < Height; y++)
            same = new ReadOnlySpan<byte>(start + y * stride, Width).SequenceEqual(prior.Slice(y * Width, Width));
        if (same) return matches[slot];
        for (int y = 0; y < Height; y++)
            new ReadOnlySpan<byte>(start + y * stride, Width).CopyTo(prior.Slice(y * Width, Width));
        using var search = new Mat(gray, new Rect(point.X, point.Y, Width, Height));
        matches[slot] = FindBadge(search);
        cached |= (byte)flag;
        return matches[slot];
    }

    private void BlockSums(Mat image) =>
        Cv2.BoxFilter(image, sums, MatType.CV_32S, new Size(Block, Block), new Point(0, 0), normalize: false);

    private unsafe bool FindBadge(Mat search)
    {
        // For each disjoint block, sum(delta)^2 <= pixelCount * sum(delta^2).
        // This lower bound can only reject. Verify survivors at full resolution,
        // including the four columns outside the block grid.
        BlockSums(search);
        int stride = (int)sums.Step1();
        int* start = (int*)sums.Data;
        int right = Width - template.Cols, bottom = Height - template.Rows;
        for (int y = 0; y <= bottom; y++)
            for (int x = 0; x <= right; x++)
            {
                int* at = start + y * stride + x;
                int bound = 0;
                foreach (var (dx, dy, sum) in blocks)
                {
                    int delta = at[dy * stride + dx] - sum;
                    bound += delta * delta;
                    if (bound >= Limit * Block * Block) break;
                }
                if (bound >= Limit * Block * Block) continue;
                using var candidate = new Mat(search, new Rect(x, y, template.Cols, template.Rows));
                if (Cv2.Norm(candidate, template, NormTypes.L2SQR) < Limit) return true;
            }
        return false;
    }

    public void Dispose()
    {
        template.Dispose();
        scores.Dispose();
        leading.Dispose();
        sums.Dispose();
    }
}
