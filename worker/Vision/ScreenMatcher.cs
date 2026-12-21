using System.Numerics;
using OpenCvSharp;

namespace Ninja3Worker;

// Remember the observation, never the frame stamp or the action derived from it.
internal sealed class ScreenTemplate(Mat image, Rect search, double threshold, double? maxError, Mat? mask = null)
    : IDisposable
{
    internal Mat Image { get; } = image;
    internal Mat? Mask { get; } = mask;
    internal Rect Search { get; } = search;
    internal double Threshold { get; } = threshold;
    internal double? MaxError { get; } = maxError;
    internal TemplatePreview? Preview;
    internal ForegroundPreview? Foreground;
    internal ScreenMatcher? LastReader;
    internal long LastFrame = -1;
    internal (Rect Area, double Minimum, bool Dimmed) LastQuery;
    internal ScreenPoint? LastResult;

    public void Dispose()
    {
        Preview?.Dispose();
        Mask?.Dispose();
        Image.Dispose();
    }
}

internal sealed class ScreenMatcher : IDisposable
{
    private const int Block = 3;
    private readonly Mat scores = new(), difference = new();
    private readonly Mat preview = new(), cropPreview = new();
    private Mat previous = new();
    private long frame;
    private bool previewReady, localPreview;
    private readonly ScreenMatchHistory history = new();
    internal Mat Gray { get; private set; } = new();
    internal double? LastScore { get; private set; }
    internal void ClearScore() => LastScore = null;

    internal Mat Prepare(Mat source, bool rgba = true, bool bottomUp = false)
    {
        if (source.Depth() != MatType.CV_8U)
            throw new ArgumentException("Expected an 8-bit screen capture.", nameof(source));
        Cv2.CvtColor(source, previous, rgba ? ColorConversionCodes.RGBA2GRAY : ColorConversionCodes.BGR2GRAY);
        // A board only needs colors for a few small samples. Flip the single
        // channel here, avoiding a second copy of the whole RGBA capture.
        if (bottomUp) Cv2.Flip(previous, previous, FlipMode.X);
        (Gray, previous) = (previous, Gray);
        frame++;
        previewReady = localPreview = false;
        ClearScore();
        return Gray;
    }

    internal ScreenPoint? Match(ScreenTemplate template, Rect area, double? threshold = null, bool dimmed = false,
        bool skipPreview = false)
    {
        ClearScore();
        if (area.X < 0 || area.Y < 0 || area.Width < 0 || area.Height < 0 ||
            area.Width > Gray.Width - area.X || area.Height > Gray.Height - area.Y)
            throw new ArgumentOutOfRangeException(nameof(area));
        double minimum = threshold ?? template.Threshold;
        var query = (area, minimum, dimmed);
        if (template.LastReader == this && template.LastQuery == query && (template.LastFrame == frame ||
            template.LastFrame == frame - 1 && SameArea(area)))
        {
            template.LastFrame = frame;
            return template.LastResult;
        }

        // Pages can recur after an intervening menu or popup. Check the
        // current crop byte for byte, including before reusing a miss.
        var key = ScreenMatchHistory.Key.For(Gray, template, area, minimum, dimmed);
        if (!history.TryRead(Gray, key, out var result))
        {
            // A strong independent cue can make a preview more expensive than the full check.
            bool possible = skipPreview || MayMatch(template, area, minimum, dimmed);
            result = possible ? MatchOriginal(Gray, template, area, minimum, dimmed) : null;
            if (possible) history.Remember(Gray, key, result);
        }
        template.LastReader = this;
        template.LastQuery = query;
        template.LastFrame = frame;
        return template.LastResult = result;
    }

    private bool SameArea(Rect area)
    {
        // The previous query had the same bounds. Compare all grayscale bytes,
        // even if the capture reused its address or frame sequence number.
        if (Gray.Size() != previous.Size()) return false;
        var current = Gray.AsRows<byte>();
        var prior = previous.AsRows<byte>();
        for (int y = area.Top; y < area.Bottom; y++)
            if (!current[y].Slice(area.X, area.Width).SequenceEqual(prior[y].Slice(area.X, area.Width)))
                return false;
        return true;
    }

    internal bool MayMatch(ScreenTemplate template, Rect area, double minimum, bool dimmed)
    {
        ClearScore();
        if (template.Mask is { } mask)
        {
            if (dimmed && System.Runtime.Intrinsics.X86.Avx2.IsSupported && template.Image.Total() >= 3000 &&
                area.Width - template.Image.Width is >= 7 and < 64 && area.Height - template.Image.Height is >= 0 and < 64)
            {
                var foreground = template.Foreground ??= new ForegroundPreview(template.Image, mask, checked((int)Gray.Step()));
                return foreground.MayMatch(Gray, area, minimum);
            }
            return dimmed || template.MaxError is not { } tolerance || MayPassError(template.Image, mask, area, tolerance);
        }

        // Tiny or low-contrast searches rarely amortize a second correlation.
        // These cutoffs only disable the optimization, never lower the final threshold.
        if (area.Width * area.Height < 2400 || minimum < .88)
            return true;
        var filter = template.Preview ??= new TemplatePreview(template.Image, Block);
        if (filter.Minimum(minimum) < .18) return true;
        if (!previewReady)
        {
            // A single fixed control (hall, login, reward) need not build
            // the full 1280x720 preview. Keep the same global block alignment.
            if (!localPreview && area.Width >= Block && area.Height >= Block && area.Width * area.Height < Gray.Total() / 8)
            {
                int x = area.X / Block * Block, y = area.Y / Block * Block;
                using var crop = Gray.SubMat(new Rect(x, y, area.Right - x, area.Bottom - y));
                TemplatePreview.Prepare(crop, cropPreview, Block);
                localPreview = true;
                return filter.MayMatch(cropPreview, area with { X = area.X - x, Y = area.Y - y }, scores, minimum);
            }
            TemplatePreview.Prepare(Gray, preview, Block);
            previewReady = true;
        }
        return filter.MayMatch(preview, area, scores, minimum);
    }

    // For small foreground searches, even the complete error budget can be
    // exceeded by just the whole vectors in each row. Ignoring the tail gives
    // a lower bound. Only reject if every possible placement exceeds it.
    private bool MayPassError(Mat image, Mat mask, Rect area, double tolerance)
    {
        int width = image.Width, height = image.Height;
        int lanes = Vector<byte>.Count, chunks = width / lanes;
        if (area.Width < width || area.Height < height) return false;
        // Two bytes are added per lane and chunk. Keep the ushort sums exact.
        if (!Vector.IsHardwareAccelerated || chunks == 0 || chunks * height > 128 ||
            (area.Width - width + 1L) * (area.Height - height + 1L) > 2000)
            return true;
        double budget = tolerance * Cv2.CountNonZero(mask);
        var current = Gray.AsRows<byte>();
        var target = image.AsRows<byte>();
        var foreground = mask.AsRows<byte>();
        for (int y = area.Top; y <= area.Bottom - height; y++)
        for (int x = area.Left; x <= area.Right - width; x++)
        {
            var sum = Vector<ushort>.Zero;
            for (int i = 0; i < height; i++)
            {
                var a = current[y + i].Slice(x, width);
                var b = target[i];
                var m = foreground[i];
                for (int j = 0; j <= width - lanes; j += lanes)
                {
                    var v = new Vector<byte>(a[j..]);
                    var t = new Vector<byte>(b[j..]);
                    var delta = (Vector.Max(v, t) - Vector.Min(v, t)) & new Vector<byte>(m[j..]);
                    Vector.Widen(delta, out var low, out var high);
                    sum += low + high;
                }
            }
            Vector.Widen(sum, out var left, out var right);
            if (Vector.Sum(left + right) <= budget) return true;
        }
        return false;
    }

    // Coordinates relative to a separate crop and WinML refinements bypass
    // the screen cache. Both use the same final OpenCV check.
    internal ScreenPoint? MatchOriginal(Mat source, ScreenTemplate template, Rect area,
        double? threshold = null, bool dimmed = false)
    {
        ClearScore();
        using var search = new Mat(source, area);
        int width = template.Image.Width;
        int height = template.Image.Height;
        if (search.Width < width || search.Height < height)
            return null;
        if (template.Mask is { } mask)
        {
            Cv2.MatchTemplate(search, template.Image, scores, TemplateMatchModes.CCoeffNormed, mask);
            RemoveNonFinite();
        }
        else
            Cv2.MatchTemplate(search, template.Image, scores, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out double max, out _, out Point at);
        if (double.IsFinite(max)) LastScore = max;
        if (max < (threshold ?? template.Threshold))
            return null;
        if (!dimmed && template.MaxError is { } tolerance)
        {
            using var candidate = new Mat(search, new Rect(at.X, at.Y, width, height));
            Cv2.Absdiff(candidate, template.Image, difference);
            double error = template.Mask is { } foreground
                ? Cv2.Mean(difference, foreground).Val0 : Cv2.Mean(difference).Val0;
            if (error > tolerance)
                return null;
        }
        return new(area.X + at.X + width / 2, area.Y + at.Y + height / 2);
    }

    private void RemoveNonFinite()
    {
        foreach (ref float value in scores.AsSpan<float>())
            if (!float.IsFinite(value)) value = -1;
    }

    public void Dispose()
    {
        Gray.Dispose();
        previous.Dispose();
        preview.Dispose();
        cropPreview.Dispose();
        history.Clear();
        difference.Dispose();
        scores.Dispose();
    }
}
