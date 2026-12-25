using OpenCvSharp;

namespace Ninja3Worker;

// The house badge, dim list item and enlarged selection use the same portrait at different scales.
// Keep the face only, excluding the red dot, label, border and the room behind it.
internal static class HousePortrait
{
    private static readonly Rect Face = new(298, 629, 44, 42);
    internal const int Length = 44 * 42;

    public static byte[]? Capture(Mat rgba)
    {
        using var crop = new Mat(rgba, Face);
        using var gray = crop.CvtColor(ColorConversionCodes.RGBA2GRAY);
        Cv2.MeanStdDev(gray, out _, out var contrast);
        if (contrast.Val0 < 8) return null;
        gray.GetArray(out byte[] pixels);
        return pixels;
    }

    public static bool Same(byte[] portrait, byte[]? current)
    {
        if (current is not { Length: Length }) return false;
        using var image = Mat.FromPixelData(Face.Height, Face.Width, MatType.CV_8UC1, current);
        return Find(image, portrait, 1, .9) is not null;
    }

    public static ScreenPoint? FindInPicker(Mat rgba, byte[] portrait, bool selected)
    {
        var area = new Rect(35, 570, 925, 116);
        using var strip = new Mat(rgba, area);
        using var gray = strip.CvtColor(ColorConversionCodes.RGBA2GRAY);
        // A dim candidate can only be selected. Spending requires the larger, much closer match
        // both on the selection panel and underneath the five-rice confirmation.
        var location = selected ? Find(gray, portrait, 1.62, .91) : Find(gray, portrait, 1.25, .70);
        if (location is not { } point) return null;
        int y = point.Y + area.Y;
        if (selected ? y is < 611 or > 626 : y is < 626 or > 641) return null;
        return new(point.X + area.X, y);
    }

    private static ScreenPoint? Find(Mat gray, byte[] portrait, double scale, double threshold)
    {
        if (portrait.Length != Length) return null;
        using var face = Mat.FromPixelData(Face.Height, Face.Width, MatType.CV_8UC1, portrait);
        using var template = new Mat();
        Cv2.Resize(face, template, default, scale, scale);
        using var scores = new Mat();
        Cv2.MatchTemplate(gray, template, scores, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out double score, out _, out Point at);
        return score >= threshold ? new(at.X + template.Width / 2, at.Y + template.Height / 2) : null;
    }
}
