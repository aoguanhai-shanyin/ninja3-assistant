using OpenCvSharp;

namespace Ninja3Worker;

internal static class BountyTeamRoomPage
{
    public static bool HasReadyGuest(Mat rgba, bool rosterOpen = false) =>
        ReadyBadge(rgba, 603) || !rosterOpen && ReadyBadge(rgba, 856);

    public static bool IsGuestReady(Mat rgba, int slot) => ReadyBadge(rgba, slot == 0 ? 603 : 856);

    private static bool IsGreen(Vec4b color) => color.Item1 >= 100 &&
        color.Item1 > color.Item0 * 1.25 && color.Item1 > color.Item2 * 1.8;

    private static bool ReadyBadge(Mat rgba, int x) =>
        IsGreen(rgba.At<Vec4b>(570, x)) && IsGreen(rgba.At<Vec4b>(570, x + 75));

    public static ScreenPoint? FindCaptainDeparture(Mat rgba)
    {
        Vec4b captain = rgba.At<Vec4b>(572, 352);
        return captain.Item2 > 185 && captain.Item1 > 145 && captain.Item0 < 85 && HasReadyGuest(rgba) &&
            IsGreen(rgba.At<Vec4b>(652, 1010)) && IsGreen(rgba.At<Vec4b>(655, 1190))
            ? new(1110, 663) : null;
    }
}
