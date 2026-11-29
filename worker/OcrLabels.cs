using System.Text;
using System.Text.RegularExpressions;
using OpenCvSharp;

namespace Ninja3Worker;

internal static class OcrLabels
{
    internal readonly record struct Hit(string Text, Rect Bounds)
    {
        public ScreenPoint Center => new(Bounds.X + Bounds.Width / 2, Bounds.Y + Bounds.Height / 2);
    }

    public static string Compact(string value) =>
        string.Concat(value.Normalize(NormalizationForm.FormKC).Where(c => !char.IsWhiteSpace(c)))
            .Replace('毎', '每')
            .Replace("阝艮", "限").Replace("剌余", "剩余").Replace("坎数", "次数");

    public static Hit[] Find(OcrQueue.Word[] words, string pattern, Rect area)
    {
        var text = new StringBuilder();
        List<OcrQueue.Word> positions = [];
        foreach (var word in words)
        {
            if (!area.Contains(new Point(word.Center.X, word.Center.Y)))
                continue;
            string compact = Compact(word.Text);
            text.Append(compact);
            for (int i = 0; i < compact.Length; i++)
                positions.Add(word);
        }
        List<Hit> hits = [];
        foreach (Match match in Regex.Matches(text.ToString(), pattern, RegexOptions.CultureInvariant))
        {
            int left = int.MaxValue, top = int.MaxValue, right = int.MinValue, bottom = int.MinValue;
            for (int i = match.Index; i < match.Index + match.Length; i++)
            {
                var word = positions[i];
                left = Math.Min(left, word.X);
                top = Math.Min(top, word.Y);
                right = Math.Max(right, word.X + word.Width);
                bottom = Math.Max(bottom, word.Y + word.Height);
            }
            hits.Add(new(match.Value, new(left, top, right - left, bottom - top)));
        }
        return hits.ToArray();
    }

    public static Hit? FindStable(OcrQueue.Word[] words, Mat evidence, Mat current, string pattern, Rect area)
    {
        foreach (var hit in Find(words, pattern, area))
            if (SameGlyphs(evidence, current, hit.Bounds) || SameGlyphs(evidence, current, hit.Bounds, dark: true))
                return hit;
        return null;
    }

    public static bool SameGlyphs(Mat before, Mat after, Rect bounds, double tolerance = 8, bool dark = false)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0 || bounds.X < 0 || bounds.Y < 0 ||
            bounds.Right > before.Width || bounds.Bottom > before.Height || before.Size() != after.Size())
            return false;
        using var source = new Mat(before, bounds);
        using var current = new Mat(after, bounds);
        using var gray = new Mat();
        using var currentGray = new Mat();
        using var mask = new Mat();
        using var delta = new Mat();
        Cv2.CvtColor(source, gray, ColorConversionCodes.BGRA2GRAY);
        Cv2.CvtColor(current, currentGray, ColorConversionCodes.BGRA2GRAY);
        if (dark)
        {
            Cv2.BitwiseNot(gray, gray);
            Cv2.BitwiseNot(currentGray, currentGray);
        }
        Cv2.MinMaxLoc(gray, out double low, out double high);
        if (high <= low)
            return false;
        Cv2.InRange(gray, new Scalar(low + (high - low) * .55), new Scalar(255), mask);
        if (dark)
        {
            using var otherMask = new Mat();
            Cv2.MinMaxLoc(currentGray, out double currentLow, out double currentHigh);
            Cv2.InRange(currentGray, new Scalar(currentLow + (currentHigh - currentLow) * .55),
                new Scalar(255), otherMask);
            Cv2.BitwiseOr(mask, otherMask, mask);
        }
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        Cv2.Dilate(mask, mask, kernel);
        Cv2.Absdiff(gray, currentGray, delta);
        return Cv2.CountNonZero(mask) != 0 && Cv2.Mean(delta, mask).Val0 <= tolerance;
    }
}
