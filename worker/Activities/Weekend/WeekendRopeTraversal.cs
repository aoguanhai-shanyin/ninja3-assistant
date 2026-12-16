using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using OpenCvSharp;

namespace Ninja3Worker;

// Same cadence as the replayed weekend RaceRopeTraversal: no down input on a rope.
internal sealed class WeekendRopeTraversal(string assets) : IDisposable
{
    private const int MaxPlatformError = 23;
    private readonly Platform[] platforms = LoadPlatforms(assets);
    private readonly Mat resized = new(), scores = new(), difference = new(), sums = new();
    private long lastHop;

    internal static bool HasRope(Mat gray)
    {
        var rows = gray.AsRows<byte>();
        Span<int> dark = stackalloc int[355];
        for (int y = 0; y < dark.Length; y++)
        {
            var row = rows[205 + y];
            int count = 0, x = 135;
            if (Vector256.IsHardwareAccelerated)
            {
                // Load four samples, seven pixels apart. Ignore the overlap
                // with the next group and finish the last samples below.
                const uint samples = 1 | 1 << 7 | 1 << 14 | 1 << 21;
                for (; x + Vector256<byte>.Count <= 1145; x += 28)
                {
                    var pixels = Vector256.Create<byte>(row[x..]);
                    var low = Vector256.LessThan(pixels, Vector256.Create((byte)45));
                    count += BitOperations.PopCount(low.ExtractMostSignificantBits() & samples);
                }
            }
            for (; x < 1145; x += 7)
                if (row[x] < 45) count++;
            dark[y] = count;
        }
        for (int y = 13; y + 13 < dark.Length; y++)
            if (dark[y] >= 99 && dark[y + 2] >= 99 && dark[y - 12] <= 50 && dark[y + 12] <= 50)
                return true;
        return false;
    }

    internal bool Hop(FrameStamp frame, Mat gray, ScreenPoint player, TouchLoop touch, long now)
    {
        if (now - lastHop < Qpc.Milliseconds(480)) return false;
        long until = frame.CapturedAt + Qpc.Milliseconds(265);
        if (now - frame.CapturedAt > Qpc.Milliseconds(70)) return false;
        TouchStep first = Jump(15);
        if (first.Release > until) return false;
        TouchStep second = Jump(155);
        bool doubleHop = second.Release <= until && HasUpperPlatform(gray, player);
        if (!touch.Submit(new(frame, now, until, 5, false, doubleHop ? [first, second] : [first]))) return false;
        lastHop = now;
        return true;

        TouchStep Jump(int ms) => new(1090, 630, now + Qpc.Milliseconds(ms), now + Qpc.Milliseconds(ms + 18),
            now + Qpc.Milliseconds(ms + 35), ms == 15);
    }

    internal bool HasUpperPlatform(Mat gray, ScreenPoint player)
    {
        int foot = Math.Clamp(player.Y + 90, 260, 580);
        int left = Math.Max(100, player.X - 60), right = Math.Min(1100, player.X + 280);
        int top = Math.Max(160, foot - 280);
        using var area = new Mat(gray, new Rect(left, top, right - left, foot - 30 - top));
        Cv2.Resize(area, resized, default, .5, .5, InterpolationFlags.Area);
        Cv2.Integral(resized, sums, MatType.CV_32S);
        foreach (var platform in platforms)
        {
            var template = platform.Image;
            if (template.Width >= resized.Width || template.Height >= resized.Height) continue;
            if (!platform.MayMatch(resized, sums)) continue;
            Cv2.MatchTemplate(resized, template, scores, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(scores, out _, out double likeness, out _, out Point location);
            int x = left + 2 * location.X;
            if (likeness < .82 || x + 2 * template.Width < player.X || x > player.X + 180) continue;
            using var candidate = new Mat(resized, new Rect(location.X, location.Y, template.Width, template.Height));
            Cv2.Absdiff(candidate, template, difference);
            // The lava rope can correlate with the underside of a grass platform but is much darker.
            if (Cv2.Mean(difference).Val0 <= MaxPlatformError) return true;
        }
        return false;
    }

    // The sum of absolute errors in a horizontal band is at least the
    // absolute difference of its sums. If even this lower bound exceeds
    // the full error budget everywhere, the original search cannot pass.
    internal sealed class Platform
    {
        private const int Bands = 5;
        private readonly int[] borders = new int[Bands + 1];
        private readonly int[] totals = new int[Bands];
        internal Mat Image { get; }

        internal Platform(Mat image)
        {
            Image = image;
            int height = image.Height;
            for (int i = 0; i < Bands; i++)
            {
                borders[i + 1] = height * (i + 1) / Bands;
                using var band = image.RowRange(borders[i], borders[i + 1]);
                totals[i] = (int)Cv2.Sum(band).Val0;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal bool MayMatch(Mat resized, Mat sums)
        {
            int width = Image.Width, height = Image.Height, lanes = Vector<int>.Count;
            int stride = sums.Width;
            int rows = sums.Height - height, columns = stride - width;
            if (!Vector.IsHardwareAccelerated || columns < lanes || !sums.IsContinuous()) return true;
            var integral = sums.AsSpan<int>();
            Span<int> offsets = stackalloc int[Bands];
            for (int i = 0; i < Bands; i++) offsets[i] = borders[i + 1] * stride;
            var budget = new Vector<int>(MaxPlatformError * width * height);
            int candidates = 0;
            for (int y = 0; y < rows; y++)
            for (int start = 0; start < columns; start += lanes)
            {
                // Overlap the last vector. Even the right-hand integral load
                // ends at x + width + lanes <= stride, inside its own row.
                int x = Math.Min(start, columns - lanes);
                int startAt = y * stride + x;
                var previous = Strip(integral, startAt, width);
                var error = Vector<int>.Zero;
                for (int i = 0; i < Bands; i++)
                {
                    var current = Strip(integral, startAt + offsets[i], width);
                    error += Vector.Abs(current - previous - new Vector<int>(totals[i]));
                    previous = current;
                }
                if (!Vector.LessThanOrEqualAny(error, budget)) continue;
                for (int lane = 0; lane < lanes; lane++)
                {
                    if (error[lane] > budget[0]) continue;
                    // Give broad ambiguous regions straight to the original search.
                    if (++candidates > 128 || WithinError(resized, x + lane, y, width, height, budget[0]))
                        return true;
                }
            }
            return false;

            static Vector<int> Strip(ReadOnlySpan<int> row, int x, int width) =>
                Vector.LoadUnsafe(in row[x + width]) - Vector.LoadUnsafe(in row[x]);
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private bool WithinError(Mat resized, int x, int y, int width, int height, int budget)
        {
            var rows = resized.AsRows<byte>();
            var template = Image.AsRows<byte>();
            for (int i = 0; i < height; i++)
            {
                var row = rows[y + i].Slice(x, width);
                var expected = template[i];
                int j = 0;
                if (Avx2.IsSupported)
                {
                    var sum = Vector256<ulong>.Zero;
                    for (; j <= width - 32; j += 32)
                        sum += Avx2.SumAbsoluteDifferences(Vector256.Create<byte>(row[j..]),
                            Vector256.Create<byte>(expected[j..])).AsUInt64();
                    budget -= (int)Vector256.Sum(sum);
                }
                for (; j < width; j++) budget -= Math.Abs(row[j] - expected[j]);
                if (budget < 0) return false;
            }
            return true;
        }
    }

    private static Platform[] LoadPlatforms(string assets)
    {
        List<Platform> templates = [];
        foreach (string name in new[] { "platform-grass", "platform-snow" })
        {
            string path = Path.Combine(assets, "weekend-rope", name + ".png");
            if (!File.Exists(path)) continue;
            using var original = Cv2.ImRead(path, ImreadModes.Grayscale);
            foreach (double size in new[] { .425, .50, .575 })
            {
                var scaled = new Mat();
                Cv2.Resize(original, scaled, default, size, size, InterpolationFlags.Area);
                templates.Add(new(scaled));
            }
        }
        return templates.ToArray();
    }

    public void Reset() => lastHop = 0;

    public void Dispose()
    {
        foreach (var platform in platforms) platform.Image.Dispose();
        sums.Dispose();
        difference.Dispose();
        scores.Dispose();
        resized.Dispose();
    }
}
