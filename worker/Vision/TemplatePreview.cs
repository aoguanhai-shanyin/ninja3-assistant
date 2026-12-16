using System.Runtime.Intrinsics;
using OpenCvSharp;

namespace Ninja3Worker;

// Rejection filter for unmasked CCoeffNormed. A positive result still needs the
// full-resolution search, including its original score and location checks.
internal sealed class TemplatePreview : IDisposable
{
    private readonly int block;
    private readonly Mat preview = new();
    private readonly Mat? alignments;
    private readonly double energy, cosine, normSquared;

    internal TemplatePreview(Mat image, int blockSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(blockSize, 2);
        block = blockSize;
        int width = (image.Width - block + 1) / block, height = (image.Height - block + 1) / block;
        if (width < 1 || height < 1 || width * height <= 2) return;

        // Every match contains an aligned grid starting 0..block-1 pixels inside
        // its bounds. Sum all centered grid projections for a common prototype.
        Cv2.MeanStdDev(image, out _, out Scalar deviation);
        if (deviation.Val0 == 0) return;
        preview.Create(height, width, MatType.CV_32FC1);
        preview.SetTo(Scalar.All(0));
        using var projections = new Mat(height * block * block, width, MatType.CV_32F);
        for (int i = 0; i < block * block; i++)
        {
            using var crop = new Mat(image, new Rect(i % block, i / block, width * block, height * block));
            using var grid = projections.RowRange(i * height, (i + 1) * height);
            Prepare(crop, grid, block);
            Cv2.Subtract(grid, Cv2.Mean(grid), grid);
            Cv2.Add(preview, grid, preview);
        }

        // Remove the small rounding residual left by adding the centered grids.
        Cv2.Subtract(preview, Cv2.Mean(preview), preview);
        double norm = Cv2.Norm(preview);
        normSquared = norm * norm;
        if (norm == 0) return;
        double fullEnergy = deviation.Val0 * deviation.Val0 * image.Total();
        energy = cosine = 1;
        bool keepAlignments = block == 2 && width * height <= 400 && Vector256.IsHardwareAccelerated;
        for (int i = 0; i < block * block; i++)
        {
            using var grid = projections.RowRange(i * height, (i + 1) * height);
            double length = Cv2.Norm(grid);
            if (length == 0) { energy = 0; return; }
            // A block sum S represents block² copies of S / block².
            energy = Math.Min(energy, length * length / (block * block * fullEnergy));
            cosine = Math.Min(cosine, grid.Dot(preview) / (length * norm));
            if (keepAlignments) grid.ConvertTo(grid, MatType.CV_32F, 1 / length);
        }
        if (keepAlignments) alignments = projections.Clone();
    }

    internal double Minimum(double threshold)
    {
        if (cosine <= 0 || energy <= 0 || threshold is <= 0 or > 1) return 0;
        // For unit centered template T and input X with correlation >= threshold,
        // distance(T, span(X))² <= 1 - threshold². Orthogonal projection onto
        // the centered grid cannot increase that distance. Divide by ||PT||²
        // to bound the squared sine between PT and PX. Add the worst prototype
        // angle and leave a margin for numerical noise in OpenCV's scores.
        double sin2 = (1 - threshold * threshold) / energy;
        if (sin2 >= 1) return 0;
        return cosine * Math.Sqrt(1 - sin2) - Math.Sqrt((1 - cosine * cosine) * sin2) - .04;
    }

    // The common scale factor cancels in normalized scores. Retain block sums
    // so OpenCV's near-zero variance guard cannot mask single-level contrasts.
    internal static unsafe void Prepare(Mat source, Mat small, int blockSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(blockSize, 2);
        if (source.Type() != MatType.CV_8UC1)
            throw new ArgumentException("Template previews require an 8-bit grayscale frame.", nameof(source));
        int width = source.Width / blockSize, height = source.Height / blockSize;
        small.Create(height, width, MatType.CV_32FC1);
        // Fuse conversion and summation. Work only on complete blocks and honor
        // both strides, including non-contiguous regions cut from a larger frame.
        byte* input = (byte*)source.Data, output = (byte*)small.Data;
        long stride = source.Step(), pitch = small.Step();
        for (int y = 0; y < height; y++)
        {
            byte* row = input + y * blockSize * stride;
            float* sums = (float*)(output + y * pitch);
            if (blockSize == 2)
            {
                byte* next = row + stride;
                for (int x = 0; x < width; x++, row += 2, next += 2)
                    sums[x] = row[0] + row[1] + next[0] + next[1];
            }
            else if (blockSize == 3)
            {
                for (int x = 0; x < width; x++, row += 3)
                    sums[x] = Three(row) + Three(row + stride) + Three(row + 2 * stride);
            }
            else if (blockSize == 5)
            {
                for (int x = 0; x < width; x++, row += 5)
                    sums[x] = Five(row) + Five(row + stride) + Five(row + 2 * stride) +
                        Five(row + 3 * stride) + Five(row + 4 * stride);
            }
            else
            {
                for (int x = 0; x < width; x++, row += blockSize)
                {
                    int sum = 0;
                    for (int dy = 0; dy < blockSize; dy++)
                    for (int dx = 0; dx < blockSize; dx++)
                        sum += row[dy * stride + dx];
                    sums[x] = sum;
                }
            }
        }
        GC.KeepAlive(source);
        GC.KeepAlive(small);
        static int Three(byte* row) => row[0] + row[1] + row[2];
        static int Five(byte* row) => Three(row) + row[3] + row[4];
    }

    internal bool MayMatch(Mat small, Rect area, Mat scores, double threshold)
    {
        double minimum = Minimum(threshold);
        if (minimum <= 0) return true;
        int left = (area.Left + block - 1) / block, top = (area.Top + block - 1) / block;
        var bounds = new Rect(left, top, area.Right / block - left, area.Bottom / block - top);
        if (bounds.Width < preview.Width || bounds.Height < preview.Height) return true;
        using var search = new Mat(small, bounds);
        // Direct correlation is cheaper than an OpenCV transform for small menu
        // controls. These limits select the implementation, not the acceptance score.
        int columns = search.Width - preview.Width + 1, rows = search.Height - preview.Height + 1;
        if ((block == 3 || alignments is not null) &&
            Vector256.IsHardwareAccelerated && columns >= Vector256<float>.Count &&
            preview.Total() <= 1300 && columns * (long)rows * preview.Total() <= 1_000_000 &&
            search.Type() == MatType.CV_32FC1)
        {
            bool possible = MayMatchDirect(search, minimum, columns, rows, threshold);
            GC.KeepAlive(preview);
            GC.KeepAlive(alignments);
            return possible;
        }
        Cv2.MatchTemplate(search, preview, scores, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out double score);
        return !(score < minimum);
    }

    // Each lane checks one horizontal position. Overlap the last batch so even
    // its rightmost load stays inside the input row, including for strided crops.
    private unsafe bool MayMatchDirect(Mat search, double minimum, int columns, int rows, double threshold)
    {
        using var sums = new Mat();
        using var squares = new Mat();
        Cv2.Integral(search, sums, squares, MatType.CV_64F);
        var sumRows = sums.AsRows<double>();
        var squareRows = squares.AsRows<double>();
        int width = preview.Width, height = preview.Height, lanes = Vector256<float>.Count;
        long pitch = search.Step() / sizeof(float), stride = preview.Step() / sizeof(float);
        var input = (float*)search.Data;
        var pattern = (float*)preview.Data;
        double factor = minimum * minimum * normSquared;
        double aligned = alignments is null ? 0 : Math.Sqrt(1 - (1 - threshold * threshold) / energy) - .04;
        for (int y = 0; y < rows; y++)
        for (int start = 0; start < columns; start += lanes)
        {
            int x = Math.Min(start, columns - lanes);
            float* patch = input + y * pitch + x;
            // Subtracting a constant leaves the dot product with a centered
            // template unchanged and avoids cancellation on low-contrast images.
            var origin = Vector256.Load(patch);
            var a = Vector256<float>.Zero;
            var b = a;
            var c = a;
            var d = a;
            for (int i = 0; i < height; i++)
            {
                float* row = patch + i * pitch;
                float* weights = pattern + i * stride;
                int j = 0;
                for (; j <= width - 4; j += 4)
                {
                    a = Accumulate(row + j, weights[j], origin, a);
                    b = Accumulate(row + j + 1, weights[j + 1], origin, b);
                    c = Accumulate(row + j + 2, weights[j + 2], origin, c);
                    d = Accumulate(row + j + 3, weights[j + 3], origin, d);
                }
                for (; j < width; j++) a = Accumulate(row + j, weights[j], origin, a);
            }
            var dot = (a + b) + (c + d);
            if (Vector256.LessThanOrEqualAll(dot, Vector256<float>.Zero)) continue;
            for (int lane = 0; lane < lanes; lane++)
            {
                double value = dot[lane];
                if (value <= 0) continue;
                int left = x + lane, right = left + width;
                double sum = sumRows[y + height][right] - sumRows[y][right] -
                    sumRows[y + height][left] + sumRows[y][left];
                double square = squareRows[y + height][right] - squareRows[y][right] -
                    squareRows[y + height][left] + squareRows[y][left];
                double variance = square - sum * sum / (width * height);
                if (value * value >= factor * variance && (alignments is null ||
                    MatchesAlignment(patch + lane, pitch, width, height, (float*)alignments.Data,
                        aligned * Math.Sqrt(Math.Max(0, variance))))) return true;
            }
        }
        return false;

        static Vector256<float> Accumulate(float* row, float weight, Vector256<float> origin, Vector256<float> sum) =>
            Vector256.MultiplyAddEstimate(Vector256.Load(row) - origin, Vector256.Create(weight), sum);
    }

    // On small 2x2 previews compare the rare candidates against all four
    // centered, unit-length grids. This removes the prototype-angle allowance
    // without deciding which subpixel offset a full-resolution match will use.
    private static unsafe bool MatchesAlignment(float* input, long pitch, int width, int height,
        float* aligned, double minimum)
    {
        var origin = Vector256.Create(*input);
        for (int k = 0; k < 4; k++)
        {
            var dot = Vector256<float>.Zero;
            double tail = 0;
            for (int y = 0; y < height; y++, aligned += width)
            {
                float* row = input + y * pitch;
                int x = 0;
                for (; x <= width - Vector256<float>.Count; x += Vector256<float>.Count)
                    dot = Vector256.MultiplyAddEstimate(Vector256.Load(row + x) - origin, Vector256.Load(aligned + x), dot);
                for (; x < width; x++) tail += (row[x] - *input) * aligned[x];
            }
            if (Vector256.Sum(dot) + tail >= minimum) return true;
        }
        return false;
    }

    public void Dispose()
    {
        alignments?.Dispose();
        preview.Dispose();
    }
}
