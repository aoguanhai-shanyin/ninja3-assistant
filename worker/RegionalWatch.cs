using OpenCvSharp;

namespace Ninja3Worker;

// Called only on an unobscured regional chat frame. Templates contain text, not a boss identity.
internal sealed class RegionalWatch : IDisposable
{
    public static readonly ScreenPoint RegionTab = new(640, 36);
    private static readonly Rect Messages = new(0, 70, 733, 575);
    private static readonly Rect MessagePixels = new(0, 0, Messages.Width, Messages.Height);
    private readonly Mat[] join, leader;
    private readonly Mat mask = new(), priorMask = new(), gray = new(), scores = new(), priorMessages = new();
    private Rect[] buttons = [];
    private readonly List<Rect> inspected = [];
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

    public static bool RegionSelected(Mat rgba, bool bottomUp = false)
    {
        int count = 0, tabRow = bottomUp ? rgba.Rows - 1 - 55 : 55;
        foreach (int x in (ReadOnlySpan<int>)[600, 640, 700])
        {
            Vec4b color = rgba.At<Vec4b>(tabRow, x);
            if (color.Item0 > 210 && color.Item1 > 200 && color.Item2 > 160 && ++count == 2) return true;
        }
        return false;
    }

    public ScreenPoint? Find(Mat rgba, bool bottomUp = false) => Find(rgba, out _, bottomUp);

    public ScreenPoint? Find(Mat rgba, out bool regionSelected, bool bottomUp)
    {
        regionSelected = RegionSelected(rgba, bottomUp);
        if (!regionSelected) return null;
        var area = bottomUp ? new Rect(Messages.X, rgba.Rows - Messages.Bottom, Messages.Width, Messages.Height) : Messages;
        using var messages = new Mat(rgba, area);
        if (SamePixels(messages, MessagePixels, bottomUp)) return priorJoin;
        Cv2.InRange(messages, new Scalar(201, 141, 0, 0), new Scalar(255, 255, 144, 255), mask);
        if (bottomUp) Cv2.Flip(mask, mask, FlipMode.X);
        if (SameMask())
        {
            // The geometry and every input consulted by the last result must be identical.
            // Pixels outside those regions can animate without triggering another search.
            bool same = true;
            foreach (Rect region in inspected)
                if (!SamePixels(messages, region, bottomUp)) { same = false; break; }
            if (same) return priorJoin;
        }
        else
        {
            mask.CopyTo(priorMask);
            Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            buttons = contours.Select(Cv2.BoundingRect).Where(box => box.Width is >= 90 and <= 240 &&
                box.Height is >= 24 and <= 65).OrderByDescending(box => box.Y).ToArray();
        }
        if (bottomUp) Cv2.Flip(messages, priorMessages, FlipMode.X);
        else messages.CopyTo(priorMessages);
        return priorJoin = ReadButtons(priorMessages);
    }

    private unsafe bool SameMask()
    {
        int bytes = Messages.Width * Messages.Height;
        return !priorMask.Empty() && new ReadOnlySpan<byte>((void*)mask.Data, bytes)
            .SequenceEqual(new ReadOnlySpan<byte>((void*)priorMask.Data, bytes));
    }

    private unsafe bool SamePixels(Mat messages, Rect area, bool bottomUp)
    {
        if (priorMessages.Empty()) return false;
        byte* current = (byte*)messages.Data + area.X * 4, previous = (byte*)priorMessages.Data + area.X * 4;
        int rowBytes = area.Width * 4;
        long stride = messages.Step(), priorStride = priorMessages.Step();
        for (int row = area.Top; row < area.Bottom; row++)
            if (!new ReadOnlySpan<byte>(current + (bottomUp ? Messages.Height - 1 - row : row) * stride, rowBytes)
                .SequenceEqual(new ReadOnlySpan<byte>(previous + row * priorStride, rowBytes))) return false;
        return true;
    }

    private ScreenPoint? ReadButtons(Mat messages)
    {
        inspected.Clear();
        foreach (Rect box in buttons)
        {
            if (Inspect(box, join, .92) is not { } hit) continue;
            int left = Math.Max(0, box.X - 220), top = Math.Max(0, box.Y - 230);
            if (top == box.Y) continue;
            Rect above = new(left, top, Math.Min(messages.Width, box.Right + 10) - left, box.Y - top);
            if (Inspect(above, leader, .90) is not null)
                return new(box.X + hit.X, Messages.Y + box.Y + hit.Y);
        }
        return null;

        ScreenPoint? Inspect(Rect area, Mat[] templates, double threshold)
        {
            inspected.Add(area);
            using var region = new Mat(messages, area);
            Cv2.CvtColor(region, gray, ColorConversionCodes.RGBA2GRAY);
            return Match(gray, templates, threshold);
        }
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
        priorMask.Dispose();
        gray.Dispose();
        scores.Dispose();
        priorMessages.Dispose();
    }
}
