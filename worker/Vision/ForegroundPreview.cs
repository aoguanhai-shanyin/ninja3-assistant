using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using OpenCvSharp;

namespace Ninja3Worker;

// A dimmed overlay may match even though the absolute brightness changed.
// Compare disjoint bright/dark pairs inside its mask. Never accept a match
// here: only the original masked OpenCV search supplies the final location.
internal sealed class ForegroundPreview
{
    private readonly record struct Pair(int Light, int Dark, int Delta);
    private readonly Pair[] pairs;
    private readonly double energy;
    private readonly int norm, stride, width, height;

    internal ForegroundPreview(Mat template, Mat mask, int stride)
    {
        if (template.Size() != mask.Size() || mask.Type() != MatType.CV_8UC1 || template.Type() != MatType.CV_8UC1)
            throw new ArgumentException("Expected a grayscale template and equally sized byte mask.");
        this.stride = stride;
        width = template.Width;
        height = template.Height;
        var image = template.AsRows<byte>();
        var foreground = mask.AsRows<byte>();
        List<(byte Value, int Offset)> pixels = [];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
            if (foreground[y][x] != 0) pixels.Add((image[y][x], checked(y * stride + x)));
        pixels.Sort(static (a, b) => a.Value.CompareTo(b.Value));
        Cv2.MeanStdDev(template, out _, out Scalar deviation, mask);
        double full = deviation.Val0 * deviation.Val0 * pixels.Count;
        List<Pair> selected = [];
        // Each normalized difference carries delta² / 2 of centered energy.
        // Cap both work and integer accumulators (1024 * 255² fits in int).
        for (int i = 0; i < Math.Min(1024, pixels.Count / 2) && norm < 1.4 * full; i++)
        {
            var light = pixels[^(i + 1)];
            var dark = pixels[i];
            int delta = light.Value - dark.Value;
            if (delta == 0) break;
            selected.Add(new(light.Offset, dark.Offset, delta));
            norm += delta * delta;
        }
        pairs = selected.ToArray();
        energy = full > 0 ? norm / (2 * full) : 0;
    }

    internal unsafe bool MayMatch(Mat gray, Rect area, double threshold)
    {
        // As in TemplatePreview, orthogonal projection cannot increase the
        // squared residual 1 - threshold². Leave slack for masked float scores.
        int cols = area.Width - width + 1;
        if (!Avx2.IsSupported || cols < 8 || stride != gray.Step() || gray.Type() != MatType.CV_8UC1 ||
            area.Left < 0 || area.Top < 0 || area.Width > gray.Width - area.Left || area.Height > gray.Height - area.Top ||
            threshold is <= 0 or > 1 ||
            energy <= 1 - threshold * threshold) return true;
        double minimum = Math.Sqrt(1 - (1 - threshold * threshold) / energy) - .06;
        if (minimum <= .15) return true;
        var factor = Vector256.Create((float)(minimum * Math.Sqrt(norm)));
        var flat = Vector256.Create(pairs.Length * 16);
        var rows = gray.AsRows<byte>();
        for (int y = area.Top; y <= area.Bottom - height; y++)
        {
            fixed (byte* row = rows[y])
            for (int start = 0; start < cols; start += 8)
            {
                byte* left = row + area.Left + Math.Min(start, cols - 8);
                var dot = Vector256<int>.Zero;
                var length = Vector256<int>.Zero;
                foreach (ref readonly var p in pairs.AsSpan())
                {
                    var delta = Avx2.ConvertToVector256Int32(left + p.Light) - Avx2.ConvertToVector256Int32(left + p.Dark);
                    dot += delta * p.Delta;
                    length += delta * delta;
                }
                // Nearly constant masked windows need OpenCV's own numerical handling.
                if (Vector256.LessThanAny(length, flat) || Vector256.GreaterThanOrEqualAny(
                    Vector256.ConvertToSingle(dot), factor * Vector256.Sqrt(Vector256.ConvertToSingle(length))))
                    return true;
            }
        }
        return false;
    }
}
