using OpenCvSharp;

namespace Ninja3Worker;

// Called only on an unobscured, upright regional chat frame. Templates contain text, not a boss identity.
internal sealed class RegionalWatch : IDisposable
{
    public static readonly ScreenPoint RegionTab = new(640, 36);
    private static readonly Rect Messages = new(0, 70, 733, 575);
    private readonly Mat[] join, leader;
    private readonly Mat mask = new(), gray = new(), scores = new(), priorMessages = new();
    private ScreenPoint? priorJoin;

    public RegionalWatch(string assets)
    {
        join = Load("join-team");
        leader = Load("leader-stage");
        Mat[] Load(string name)
        {
            using var original = Cv2.ImRead(Path.Combine(assets, "regional-boss", name + ".png"), ImreadModes.Grayscale);
            if (original.Empty()) throw new InvalidDataException($"缺少地区招募文字模板 {name}。");
            return new[] { 1d, .9, 1.1 }.Select(scale => original.Resize(default, scale, scale)).ToArray();
        }
    }

    public static bool RegionSelected(Mat rgba)
    {
        int count = 0;
        foreach (int x in (ReadOnlySpan<int>)[600, 640, 700])
        {
            Vec4b color = rgba.At<Vec4b>(55, x);
            if (color.Item0 > 210 && color.Item1 > 200 && color.Item2 > 160 && ++count == 2) return true;
        }
        return false;
    }

    public ScreenPoint? Find(Mat rgba)
    {
        if (!RegionSelected(rgba)) return null;
        using var messages = new Mat(rgba, Messages);
        // Identical pixels have the same answer. Any change runs detection on this frame, with no extra wait.
        if (SameMessages(messages)) return priorJoin;
        messages.CopyTo(priorMessages);
        return priorJoin = ReadButtons(messages);
    }

    private unsafe bool SameMessages(Mat messages)
    {
        if (priorMessages.Empty()) return false;
        byte* current = (byte*)messages.Data, previous = (byte*)priorMessages.Data;
        int rowBytes = Messages.Width * 4;
        long stride = messages.Step(), priorStride = priorMessages.Step();
        for (int row = 0; row < Messages.Height; row++)
            if (!new ReadOnlySpan<byte>(current + row * stride, rowBytes)
                .SequenceEqual(new ReadOnlySpan<byte>(previous + row * priorStride, rowBytes))) return false;
        return true;
    }

    private ScreenPoint? ReadButtons(Mat messages)
    {
        Cv2.InRange(messages, new Scalar(201, 141, 0, 0), new Scalar(255, 255, 144, 255), mask);
        Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        Rect[] buttons = contours.Select(Cv2.BoundingRect).Where(box => box.Width is >= 90 and <= 240 &&
            box.Height is >= 24 and <= 65).OrderByDescending(box => box.Y).ToArray();
        if (buttons.Length == 0) return null;
        Cv2.CvtColor(messages, gray, ColorConversionCodes.RGBA2GRAY);
        foreach (Rect box in buttons)
        {
            using var button = new Mat(gray, box);
            if (Match(button, join, .92) is not { } hit) continue;
            int left = Math.Max(0, box.X - 220), top = Math.Max(0, box.Y - 230);
            if (top == box.Y) continue;
            Rect above = new(left, top, Math.Min(gray.Width, box.Right + 10) - left, box.Y - top);
            using var header = new Mat(gray, above);
            if (Match(header, leader, .90) is not null)
                return new(box.X + hit.X, Messages.Y + box.Y + hit.Y);
        }
        return null;
    }

    private ScreenPoint? Match(Mat image, Mat[] templates, double threshold)
    {
        foreach (Mat template in templates)
        {
            if (template.Width > image.Width || template.Height > image.Height) continue;
            Cv2.MatchTemplate(image, template, scores, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(scores, out _, out double score, out _, out Point at);
            if (score >= threshold) return new(at.X + template.Width / 2, at.Y + template.Height / 2);
        }
        return null;
    }

    public void Dispose()
    {
        foreach (Mat template in join.Concat(leader)) template.Dispose();
        mask.Dispose();
        gray.Dispose();
        scores.Dispose();
        priorMessages.Dispose();
    }
}
