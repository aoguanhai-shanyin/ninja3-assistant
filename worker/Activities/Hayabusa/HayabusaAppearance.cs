using OpenCvSharp;

namespace Ninja3Worker;

// Recover a briefly obscured detector result from the last independently confirmed torso.
internal sealed class HayabusaAppearance : IDisposable
{
    private readonly Mat template = new(), gray = new(), scores = new();
    private FrameStamp? anchor;
    private Rect torso;
    private PlayerBody measured;

    public void Remember(FrameStamp frame, Mat image, bool rgba, PlayerBody body)
    {
        Reset();
        if (body.Confidence < .45f || body.Width < 32 || body.Height < 32) return;
        int width = (int)(body.Width * .65), height = (int)(body.Height * .6);
        torso = new((int)((body.Left + body.Right - width) / 2), (int)((body.Top + body.Bottom - height) / 2),
            width, height);
        using var patch = new Mat(image, torso);
        Cv2.CvtColor(patch, template, rgba ? ColorConversionCodes.RGBA2GRAY : ColorConversionCodes.BGR2GRAY);
        Cv2.MeanStdDev(template, out _, out Scalar deviation);
        if (deviation.Val0 < 20) return;
        anchor = frame;
        measured = body;
    }

    public PlayerBody? Find(FrameStamp frame, Mat image, bool rgba)
    {
        if (anchor is not { } first || first.Generation != frame.Generation || frame.CapturedAt <= first.CapturedAt ||
            frame.CapturedAt - first.CapturedAt > Qpc.Milliseconds(220)) return null;
        var search = new Rect(torso.X - 55, torso.Y - 90, torso.Width + 110, torso.Height + 180)
            .Intersect(new Rect(0, 70, image.Width, 485));
        using var patch = new Mat(image, search);
        Cv2.CvtColor(patch, gray, rgba ? ColorConversionCodes.RGBA2GRAY : ColorConversionCodes.BGR2GRAY);
        Cv2.MatchTemplate(gray, template, scores, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out var best, out _, out var at);
        if (best < .78) return null;
        Cv2.Rectangle(scores, new Rect(at.X - 15, at.Y - 15, 31, 31), Scalar.All(-1), -1);
        Cv2.MinMaxLoc(scores, out _, out double second);
        if (best - second < .18) return null;
        int dx = search.X + at.X - torso.X, dy = search.Y + at.Y - torso.Y;
        if (measured.Left + dx <= 0 || measured.Right + dx >= image.Width ||
            measured.Top + dy <= 70 || measured.Bottom + dy >= 555) return null;
        return measured with { Left = measured.Left + dx, Top = measured.Top + dy, Right = measured.Right + dx,
            Bottom = measured.Bottom + dy, Confidence = .5f };
    }

    public void Reset() => anchor = null;
    public void Dispose() { template.Dispose(); gray.Dispose(); scores.Dispose(); }
}
