using OpenCvSharp;

namespace Ninja3Worker;

internal static class TenDaySignInPage
{
    public static GameScreen? Read(FrameStamp frame, GameScreenReader reader, Mat gray)
    {
        if (reader.Match("daily-cleanup/ten-signin", new Rect(170, 45, 550, 120), dimmed: true) is null)
            return null;
        using var title = new Mat(gray, new Rect(179, 50, 524, 105));
        if (Cv2.Mean(title).Val0 > 62)
            return new(frame, GameScene.TenDaySignIn, Back: new(1220, 705));

        // The item description has a bright rectangular border over the dimmed calendar.
        using var edges = new Mat();
        Cv2.Canny(gray, edges, 75, 130);
        Cv2.FindContours(edges, out Point[][] contours, out _, RetrievalModes.List, ContourApproximationModes.ApproxSimple);
        foreach (var contour in contours)
        {
            Rect box = Cv2.BoundingRect(contour);
            if (box.Width is >= 500 and <= 620 && box.Height is >= 130 and <= 220 &&
                Cv2.ContourArea(contour) > .88 * box.Width * box.Height)
                return new(frame, GameScene.TenDayRewardDetails, Back: new(1220, 705));
        }
        return null;
    }

    public static bool CanClaim(Mat bgra, ScreenPoint label)
    {
        if (label.Y + 100 > bgra.Height) return false;
        // Glows spill onto adjacent days. Both edges inside this card must light up.
        return BrightEdge(label.X - 86) && BrightEdge(label.X + 85);

        bool BrightEdge(int x)
        {
            int white = 0;
            for (int y = label.Y; y < label.Y + 100; y++)
            {
                Vec4b pixel = bgra.At<Vec4b>(y, x);
                if (Math.Min(pixel.Item0, Math.Min(pixel.Item1, pixel.Item2)) > 200)
                    white++;
            }
            return white > 35;
        }
    }
}
