using OpenCvSharp;

namespace Ninja3Worker;

internal static class TenDaySignInPage
{
    public const string Campaign = "limited-20261210-bloodshadow";
    public static readonly ScreenPoint Close = new(1186, 66);

    public static bool IsOpen(DateTimeOffset now) =>
        now >= new DateTimeOffset(2026, 12, 10, 4, 0, 0, TimeSpan.Zero) &&
        now < new DateTimeOffset(2027, 1, 13, 16, 0, 0, TimeSpan.Zero);

    private static ReadOnlySpan<int> Lefts => [161, 357, 553, 749, 945];
    private static ReadOnlySpan<int> Tops => [285, 468];

    public static bool Matches(GameScreenReader reader, Mat upright, bool rgba) =>
        (rgba ? RedFrame(upright.At<Vec4b>(655, 134), true) && RedFrame(upright.At<Vec4b>(652, 1150), true)
              : RedFrameBgr(upright.At<Vec3b>(655, 134)) && RedFrameBgr(upright.At<Vec3b>(652, 1150))) &&
        reader.Match("daily-cleanup/winter-signin-title") is not null;

    private static bool RedFrameBgr(Vec3b p) => RedFrame(new Vec4b(p.Item0, p.Item1, p.Item2, 0), false);

    public static unsafe bool MayBeVisible(Mat bottomUp)
    {
        Vec4b left = ((Vec4b*)bottomUp.Ptr(FrameLoop.Height - 1 - 655))[134];
        Vec4b right = ((Vec4b*)bottomUp.Ptr(FrameLoop.Height - 1 - 652))[1150];
        return RedFrame(left, true) && RedFrame(right, true);
    }

    private static bool RedFrame(Vec4b pixel, bool rgba)
    {
        int red = rgba ? pixel.Item0 : pixel.Item2;
        int blue = rgba ? pixel.Item2 : pixel.Item0;
        return red is >= 125 and <= 195 && pixel.Item1 is >= 42 and <= 88 && red - blue >= 68;
    }

    public static ScreenPoint? Claimable(Mat upright)
    {
        foreach (int y in Tops)
        foreach (int x in Lefts)
        {
            if (Gold(upright.At<Vec4b>(y + 28, x + 12)) && Gold(upright.At<Vec4b>(y + 28, x + 158)) &&
                GoldBody(upright.At<Vec4b>(y + 54, x + 15)) && GoldBody(upright.At<Vec4b>(y + 54, x + 155)))
                return new(x + 86, y + 90);
        }
        return null;
    }

    public static bool AlreadyClaimed(GameScreenReader reader, Mat upright)
    {
        bool checkedCard = false;
        foreach (int y in Tops)
        foreach (int x in Lefts)
        {
            Vec4b header = upright.At<Vec4b>(y + 28, x + 12);
            if (header.Item0 >= 227 && header.Item1 is >= 140 and <= 190 && header.Item2 is >= 111 and <= 172)
                continue; // Locked card, with the verified salmon-colored header.
            if (reader.Match("daily-cleanup/winter-signin-check", new Rect(x + 121, y + 117, 61, 61)) is null)
                return false;
            checkedCard = true;
        }
        return checkedCard;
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
