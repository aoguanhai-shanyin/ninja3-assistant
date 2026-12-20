using OpenCvSharp;

namespace Ninja3Worker;

internal static class BountyOwnedOrderPage
{
    internal static readonly ScreenPoint Toggle = new(1115, 670);
    internal static readonly Rect Count = new(1217, 624, 19, 25);
    private static readonly Rect CardTitles = new(106, 170, 1106, 45);
    private static readonly Rect Detail = new(72, 100, 1136, 600);
    private const string RankTitle = @"(?<![A-Z+])(?:SS\+?|S)(?:级)?(?:[召诏]令)?悬赏(?:令)?";

    // On the same parchment page, the public board has a yellow footer. The personal list has a blue one.
    internal static bool IsList(Mat rgba, bool bottomUp = false)
    {
        using var button = new Mat(rgba, new Rect(1030, bottomUp ? rgba.Rows - 652 : 642, 32, 10));
        var color = Cv2.Mean(button);
        return color.Val0 < 120 && color.Val1 > 125 && color.Val2 > 192 && color.Val2 - color.Val1 > 30;
    }

    internal static (ScreenPoint? Card, int HigherCount) ReadCards(OcrQueue.Word[] words, Mat evidence, Mat current)
    {
        var ranks = OcrLabels.Find(words, RankTitle, CardTitles)
            .Where(hit => hit.Text.EndsWith('令') && OcrLabels.SameGlyphs(evidence, current, hit.Bounds, dark: true))
            .ToArray();
        foreach (var rank in ranks)
            if (IsS(rank))
                return (rank.Center with { Y = rank.Center.Y + 145 }, 0);
        return (null, ranks.Length);
    }

    internal static ScreenPoint? FindCreate(OcrQueue.Word[] words, Mat evidence, Mat current)
    {
        var ranks = OcrLabels.Find(words, RankTitle, Detail);
        foreach (var button in OcrLabels.Find(words, "创建队伍", Detail))
        {
            var title = ranks.Where(hit => hit.Center.Y < button.Center.Y &&
                    Math.Abs(hit.Center.X - button.Center.X) <= hit.Bounds.Width * .8)
                .OrderByDescending(hit => hit.Center.Y).FirstOrDefault();
            if (title.Text is not null && IsS(title) &&
                (OcrLabels.SameGlyphs(evidence, current, title.Bounds, dark: true) ||
                 OcrLabels.SameGlyphs(evidence, current, title.Bounds)) &&
                (OcrLabels.SameGlyphs(evidence, current, button.Bounds) ||
                 OcrLabels.SameGlyphs(evidence, current, button.Bounds, dark: true)))
                return button.Center;
        }
        return null;
    }

    private static bool IsS(OcrLabels.Hit rank) => !rank.Text.StartsWith("SS", StringComparison.Ordinal);
}
