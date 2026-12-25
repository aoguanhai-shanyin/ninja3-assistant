using OpenCvSharp;

namespace Ninja3Worker;

internal static class TenDaySignInPage
{
    public static readonly ScreenPoint Close = new(1186, 66);

    // Cheap bottom-up prefilter for the white, black-outlined heading. Colours of the
    // panel, tickets and character change between rotations.
    public static unsafe bool MayBeVisible(Mat bottomUp)
    {
        int white = 0, black = 0;
        for (int y = 72; y <= 126; y += 9)
        {
            var row = (Vec4b*)bottomUp.Ptr(FrameLoop.Height - 1 - y);
            for (int x = 192; x < 695; x += 12)
            {
                var p = row[x];
                if (p.Item0 > 210 && p.Item1 > 200 && p.Item2 > 188) white++;
                if (p.Item0 < 45 && p.Item1 < 45 && p.Item2 < 45) black++;
            }
            if (y == 90 && (white < 10 || black < 12)) return false;
        }
        return white >= 35 && black >= 55;
    }

    public static bool Matches(GameScreenReader reader, Mat upright, bool rgba)
    {
        if (reader.Match("daily-cleanup/winter-signin-title") is null) return false;
        if (rgba) return ReadCards(reader, upright, out _);
        using var converted = upright.CvtColor(ColorConversionCodes.BGR2RGBA);
        return ReadCards(reader, converted, out _);
    }

    // Cards must be a checked prefix, at most one gold day, then locked days.
    // A missing tick, an overlay or two highlights must never become a receipt.
    public static bool ReadCards(GameScreenReader reader, Mat upright, out ScreenPoint? claim)
    {
        claim = null;
        int checkedDays = 0;
        ScreenPoint? gold = null;
        for (int row = 0; row < 2; row++)
        {
            int y = row == 0 ? FindDivider(upright, 307, 356) : FindDivider(upright, 501, 546);
            if (y == 0) return false;
            for (int column = 0; column < 5; column++)
            {
                int x = 247 + 196 * column;
                var left = upright.At<Vec4b>(y - 17, x - 54);
                var right = upright.At<Vec4b>(y - 17, x + 54);
                var body = upright.At<Vec4b>(y + 13, x - 54);
                var other = upright.At<Vec4b>(y + 13, x + 54);
                if (Distance(left, right) > 42 || Distance(body, other) > 65 ||
                    Distance(left, body) < 37 || Distance(right, other) < 37) return false;

                int index = row * 5 + column;
                if (Gold(left) || Gold(right))
                {
                    if (gold.HasValue || index != checkedDays || !Gold(left) || !Gold(right) ||
                        !GoldBody(body) || !GoldBody(other)) return false;
                    gold = new(x, y + 50);
                }
                else if (Math.Max(left.Item0, Math.Max(left.Item1, left.Item2)) < 145)
                {
                    // The last row can be cropped by the viewport. The top of its
                    // circular check remains visible in both calendar layouts.
                    var region = new Rect(x + 33, y + 79, 84, 70);
                    if (index != checkedDays || reader.Match("daily-cleanup/winter-signin-check", region) is null &&
                        (row != 1 || reader.Match("limited-check-top", region) is null)) return false;
                    checkedDays++;
                }
            }
        }
        claim = gold;
        return checkedDays > 0 || gold.HasValue;
    }

    private static int Distance(Vec4b a, Vec4b b) => Math.Abs(a.Item0 - b.Item0) +
        Math.Abs(a.Item1 - b.Item1) + Math.Abs(a.Item2 - b.Item2);

    // Locate the common header/body transition of five cards. The two rows move
    // independently of the title between releases and have different spacing.
    private static int FindDivider(Mat image, int first, int last)
    {
        int best = 0, contrast = 0;
        for (int y = first; y <= last; y++)
        {
            int score = 0;
            for (int x = 193; x <= 977; x += 196)
                score += Distance(image.At<Vec4b>(y - 1, x), image.At<Vec4b>(y, x));
            if (score > contrast) (best, contrast) = (y, score);
        }
        return contrast >= 100 ? best : 0;
    }

    public static unsafe bool RewardMayBeVisible(Mat raw)
    {
        Vec4b* row = (Vec4b*)raw.Ptr(FrameLoop.Height - 1 - 636);
        return ConfirmGold(row[565]) && ConfirmGold(row[710]);
        static bool ConfirmGold(Vec4b p) => p.Item0 >= 230 && p.Item1 >= 185 && p.Item2 <= 116;
    }

    private static bool Gold(Vec4b p) => p.Item0 >= 235 && p.Item1 is >= 153 and <= 212 && p.Item2 <= 100;
    private static bool GoldBody(Vec4b p) => p.Item0 >= 233 && p.Item1 >= 195 && p.Item2 is >= 95 and <= 175;
}
