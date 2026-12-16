using OpenCvSharp;

namespace Ninja3Worker;

// Called only on an unobscured regional chat frame. The title template does not identify a specific boss.
internal sealed class RegionalWatch : IDisposable
{
    public static readonly ScreenPoint RegionTab = new(640, 36);
    private static readonly Rect Messages = new(0, 70, 733, 575);
    private static readonly Rect MessagePixels = new(0, 0, Messages.Width, Messages.Height);
    private readonly Mat joinButton;
    private readonly Mat[] leader;
    private readonly Mat mask = new(), priorMask = new(), gray = new(), scores = new(), priorMessages = new();
    private Rect[] buttons = [];
    private readonly List<Rect> inspected = [];
    private IReadOnlyList<Recruitment> priorRecruitments = [];

    internal readonly record struct Recruitment(ScreenPoint Button, ScreenPoint Title);

    public RegionalWatch(string assets)
    {
        using var original = Cv2.ImRead(Path.Combine(assets, "regional-boss", "leader-stage.png"), ImreadModes.Grayscale);
        if (original.Empty()) throw new InvalidDataException("缺少地区招募文字模板 leader-stage。");
        joinButton = Cv2.ImRead(Path.Combine(assets, "regional-boss", "join-button.png"), ImreadModes.Grayscale);
        if (joinButton.Empty()) throw new InvalidDataException("缺少地区招募按钮模板 join-button。");
        leader = new[] { 1d, .9, 1.1 }.Select(scale => original.Resize(default, scale, scale)).ToArray();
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
        var recruitments = FindRecruitments(rgba, out regionSelected, bottomUp);
        return recruitments.Count == 0 ? null : recruitments[0].Button;
    }

    internal IReadOnlyList<Recruitment> FindRecruitments(Mat rgba, out bool regionSelected, bool bottomUp)
    {
        regionSelected = RegionSelected(rgba, bottomUp);
        if (!regionSelected) return [];
        var area = bottomUp ? new Rect(Messages.X, rgba.Rows - Messages.Bottom, Messages.Width, Messages.Height) : Messages;
        using var messages = new Mat(rgba, area);
        Rect changed = ChangedRows(messages, MessagePixels, bottomUp);
        if (changed.Height == 0) return priorRecruitments;
        var captured = bottomUp ? new Rect(0, Messages.Height - changed.Bottom, changed.Width, changed.Height) : changed;
        using var update = new Mat(messages, captured);
        Cv2.InRange(update, new Scalar(201, 141, 0, 0), new Scalar(255, 255, 144, 255), mask);
        if (bottomUp) Cv2.Flip(mask, mask, FlipMode.X);
        bool reuse = true;
        if (!SameMask(changed))
        {
            priorMask.Create(Messages.Height, Messages.Width, MatType.CV_8UC1);
            using var rows = new Mat(priorMask, changed);
            mask.CopyTo(rows);
            // A button can cross the changed band, so contours still run on the whole mask.
            Cv2.FindContours(priorMask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            var current = contours.Select(Cv2.BoundingRect).Where(IsGoldButton).OrderByDescending(box => box.Y).ToArray();
            reuse = buttons.AsSpan().SequenceEqual(current);
            buttons = current;
        }
        // The candidate order and every input consulted by the last result must
        // be identical. A gold decoration elsewhere can change independently.
        if (reuse)
        {
            foreach (Rect region in inspected)
                if (region.IntersectsWith(changed) && ChangedRows(messages, region, bottomUp).Height > 0)
                {
                    reuse = false;
                    break;
                }
        }
        priorMessages.Create(Messages.Height, Messages.Width, MatType.CV_8UC4);
        using var target = new Mat(priorMessages, changed);
        if (bottomUp) Cv2.Flip(update, target, FlipMode.X);
        else update.CopyTo(target);
        if (!reuse) priorRecruitments = ReadButtons(priorMessages);
        return priorRecruitments;
    }

    private bool IsGoldButton(Rect box)
    {
        if (box.Width is < 155 or > 205 || box.Height is < 32 or > 65 ||
            box.Width < 3 * box.Height || box.Width > 5 * box.Height)
            return false;
        // The filled button has small corner cutouts and dark lettering, unlike gold chat decorations.
        using var pixels = new Mat(priorMask, box);
        return 10 * Cv2.CountNonZero(pixels) >= 7 * box.Width * box.Height;
    }

    private unsafe bool SameMask(Rect changed)
    {
        int bytes = Messages.Width * changed.Height;
        return !priorMask.Empty() && new ReadOnlySpan<byte>((void*)mask.Data, bytes)
            .SequenceEqual(new ReadOnlySpan<byte>((byte*)priorMask.Data + changed.Y * Messages.Width, bytes));
    }

    private unsafe Rect ChangedRows(Mat messages, Rect area, bool bottomUp)
    {
        if (priorMessages.Empty()) return area;
        byte* current = (byte*)messages.Data + area.X * 4, previous = (byte*)priorMessages.Data + area.X * 4;
        int rowBytes = area.Width * 4;
        long stride = messages.Step(), priorStride = priorMessages.Step();
        int top = area.Top, bottom = area.Bottom;
        while (top < bottom && Equal(top)) top++;
        while (bottom > top + 1 && Equal(bottom - 1)) bottom--;
        return new(area.X, top, area.Width, bottom - top);

        bool Equal(int row) =>
            new ReadOnlySpan<byte>(current + (bottomUp ? Messages.Height - 1 - row : row) * stride, rowBytes)
                .SequenceEqual(new ReadOnlySpan<byte>(previous + row * priorStride, rowBytes));
    }

    private IReadOnlyList<Recruitment> ReadButtons(Mat messages)
    {
        inspected.Clear();
        if (buttons.Length == 0) return [];
        List<Recruitment> found = new(buttons.Length);
        foreach (Rect box in buttons)
        {
            Rect buttonArea = new Rect(box.X - 9, box.Y - 9, box.Width + 18, box.Height + 18).Intersect(MessagePixels);
            ReadGray(buttonArea);
            if (Match(gray, joinButton) is null) continue;

            // The title is at the upper left of the same card, not anywhere above the button.
            int left = Math.Max(0, box.X - 180), top = Math.Max(0, box.Y - 170), bottom = box.Y - 90;
            if (box.X == left || bottom <= top) continue;
            Rect title = new(left, top, box.X - left, bottom - top);
            if (FindLeaderTitle(title) is { } hit)
                found.Add(new(new(box.X + box.Width / 2, Messages.Y + box.Y + box.Height / 2),
                    new(title.X + hit.X, Messages.Y + title.Y + hit.Y)));
        }
        return found;

        ScreenPoint? FindLeaderTitle(Rect area)
        {
            ReadGray(area);
            foreach (Mat template in leader)
                if (Match(gray, template) is { } hit) return hit;
            return null;
        }

        void ReadGray(Rect area)
        {
            inspected.Add(area);
            using var region = new Mat(messages, area);
            Cv2.CvtColor(region, gray, ColorConversionCodes.RGBA2GRAY);
        }
    }

    private ScreenPoint? Match(Mat image, Mat template)
    {
        if (template.Width > image.Width || template.Height > image.Height) return null;
        Cv2.MatchTemplate(image, template, scores, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out double score, out _, out Point at);
        return score >= .90 ? new(at.X + template.Width / 2, at.Y + template.Height / 2) : null;
    }

    public void Dispose()
    {
        joinButton.Dispose();
        foreach (Mat template in leader) template.Dispose();
        mask.Dispose();
        priorMask.Dispose();
        gray.Dispose();
        scores.Dispose();
        priorMessages.Dispose();
    }
}
