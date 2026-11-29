using OpenCvSharp;

namespace Ninja3Worker;

internal interface IBountyRankMatcher
{
    ReadOnlySpan<float> Errors(FrameStamp frame, Mat gray, ReadOnlySpan<ScreenPoint> badges);
}

// The S badge ONNX graph computes the minimum sum of squared differences. Use the
// same template, search area and score without loading a GPU runtime for daily S.
internal sealed class BountyBadgeMatcher : IBountyRankMatcher, IDisposable
{
    private const int Width = 110, Height = 75;
    private readonly Mat template;
    private readonly Mat scores = new();
    private readonly byte[] previous = new byte[6 * Width * Height];
    private readonly float[] errors = new float[6];
    private byte cached;

    public BountyBadgeMatcher(string assets)
    {
        using var image = Cv2.ImRead(Path.Combine(assets, "rank-s.png"), ImreadModes.Color);
        if (image.Width != 74 || image.Height < 45)
            throw new InvalidDataException("S 级悬赏徽记模板应为 74 像素宽，至少 45 像素高。");
        template = new Mat(45, 74, MatType.CV_8UC1);
        // Match the source model's Pillow RGB-to-L rounding, not the PNG decoder's conversion.
        for (int y = 0; y < 45; y++)
            for (int x = 0; x < 74; x++)
            {
                Vec3b pixel = image.At<Vec3b>(y, x);
                template.Set(y, x, (byte)((7471 * pixel.Item0 + 38470 * pixel.Item1 + 19595 * pixel.Item2 + 32768) >> 16));
            }
    }

    public unsafe ReadOnlySpan<float> Errors(FrameStamp frame, Mat gray, ReadOnlySpan<ScreenPoint> badges)
    {
        for (int i = 0; i < badges.Length; i++)
        {
            var point = badges[i];
            var prior = previous.AsSpan(i * Width * Height, Width * Height);
            byte* start = (byte*)gray.Ptr(point.Y) + point.X;
            long stride = gray.Step();
            int flag = 1 << i;
            bool same = (cached & flag) != 0;
            for (int y = 0; same && y < Height; y++)
                same = new ReadOnlySpan<byte>(start + y * stride, Width).SequenceEqual(prior.Slice(y * Width, Width));
            if (same) continue;
            for (int y = 0; y < Height; y++)
                new ReadOnlySpan<byte>(start + y * stride, Width).CopyTo(prior.Slice(y * Width, Width));
            using var search = new Mat(gray, new Rect(point.X, point.Y, Width, Height));
            Cv2.MatchTemplate(search, template, scores, TemplateMatchModes.SqDiff);
            Cv2.MinMaxLoc(scores, out double min, out _);
            errors[i] = (float)(min / (74 * 45 * 255d * 255d));
            cached |= (byte)flag;
        }
        return errors.AsSpan(0, badges.Length);
    }

    public void Dispose()
    {
        template.Dispose();
        scores.Dispose();
    }
}
