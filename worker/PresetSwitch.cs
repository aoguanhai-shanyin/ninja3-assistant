using System.Text.RegularExpressions;
using OpenCvSharp;

namespace Ninja3Worker;

internal static partial class PresetSwitch
{
    private static readonly Rect Title = new(570, 254, 142, 48);
    private static readonly Rect Detail = new(325, 334, 630, 43);
    private static readonly Rect Confirm = new(791, 437, 125, 51);
    private static readonly Rect Cancel = new(320, 397, 420, 120);
    private static readonly Rect Checkbox = new(70, 413, 193, 39);
    private static readonly Rect[] Identity = [Title, Detail, Confirm, Checkbox];

    public static unsafe bool IsVisible(Mat frame, bool rgba, bool bottomUp = false)
    {
        int channels = frame.Channels();
        byte* row = Row(321);
        if (!Dark(row + 280 * channels) || !Dark(row + 995 * channels))
            return false;
        if (!WhiteLine(Row(240), channels) || !WhiteLine(Row(465), channels))
            return false;
        byte* fill = Row(449) + 773 * channels;
        return fill[rgba ? 0 : 2] >= 220 && fill[1] >= 170 && fill[rgba ? 2 : 0] <= 130;

        static bool Dark(byte* pixel) => pixel[0] < 30 && pixel[1] < 30 && pixel[2] < 30;

        byte* Row(int y) => (byte*)frame.Ptr(bottomUp ? FrameLoop.Height - 1 - y : y);

        static bool WhiteLine(byte* line, int channels)
        {
            int white = 0;
            for (int x = 25; x < 300; x += 15)
            {
                byte* p = line + x * channels;
                if (p[0] >= 195 && p[1] >= 195 && p[2] >= 195)
                    white++;
            }
            return white >= 17;
        }
    }

    public static ScreenPoint? ConfirmPoint(OcrQueue.Word[] words)
    {
        if (!Text(Title).Contains("默认方案", StringComparison.Ordinal) ||
            !SwitchQuestion().IsMatch(Text(Detail)) ||
            !Text(Checkbox).Contains("默认切换不再提示", StringComparison.Ordinal))
            return null;
        var button = words.Where(word => Inside(word, Confirm)).ToArray();
        if (string.Concat(button.Select(word => word.Text)).Replace(" ", "") != "确定" || button.Length == 0)
            return null;
        return new((button[0].X + button[^1].X + button[^1].Width) / 2,
            (button[0].Center.Y + button[^1].Center.Y) / 2);

        string Text(Rect area) => string.Concat(words.Where(word => Inside(word, area)).Select(word => word.Text))
            .Replace(" ", "");
    }

    public static ScreenPoint? CancelPoint(OcrQueue.Word[] words, Mat before, Mat fresh) =>
        ConfirmPoint(words) is not null
            ? OcrLabels.FindStable(words, before, fresh, "^取消$", Cancel)?.Center : null;

    public static bool SameDialog(Mat before, Mat fresh, Mat difference)
    {
        if (!IsVisible(fresh, rgba: false))
            return false;
        foreach (Rect rect in Identity)
        {
            using var oldPixels = new Mat(before, rect);
            using var newPixels = new Mat(fresh, rect);
            Cv2.Absdiff(oldPixels, newPixels, difference);
            var mean = Cv2.Mean(difference);
            if ((mean.Val0 + mean.Val1 + mean.Val2) / 3 >= 10)
                return false;
        }
        return true;
    }

    private static bool Inside(OcrQueue.Word word, Rect area) =>
        area.Contains(new Point(word.Center.X, word.Center.Y));

    [GeneratedRegex("默认方案.*是否切.{0,2}至该方案")]
    private static partial Regex SwitchQuestion();
}
