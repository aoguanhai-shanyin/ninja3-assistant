using OpenCvSharp;

namespace Ninja3Worker;

// A queued tap can expire before the SDK dispatches it. Only a real press
// allows a slow team transition to outlive the usual unknown-page timeout.
internal readonly record struct BountyCaptainDeparture(long SubmittedAt, Task<bool> Receipt)
{
    private bool Pressed => Receipt.IsCompletedSuccessfully && Receipt.Result;

    internal bool MayRetry(long now) => Receipt.IsCompleted && (!Pressed || now - SubmittedAt >= Qpc.Milliseconds(3500));
    internal bool Loading(GameScene scene) => scene == GameScene.Unknown && Pressed;
    internal bool Expired(long now) => now - SubmittedAt >= Qpc.Milliseconds(BountyTeamRoomPage.LoadingTimeoutMs);
}

internal static class BountyTeamRoomPage
{
    internal const int LoadingTimeoutMs = 90_000;

    internal static bool ShowsLoadingCards(Mat rgba)
    {
        // Adjacent cards have blue footers on black, with a gap at one of two
        // positions depending on whether the number of players is odd or even.
        return Pair(535) || Pair(640);

        bool Pair(int gap) => Black(gap, 557) && Footer(gap - 140) && Footer(gap + 70);

        bool Footer(int x)
        {
            var p = rgba.At<Vec4b>(557, x);
            return p.Item0 < 70 && p.Item1 is >= 100 and <= 170 && p.Item2 > p.Item1 + 45 &&
                p.Item2 > 170 && Black(x, 580);
        }

        bool Black(int x, int y)
        {
            var p = rgba.At<Vec4b>(y, x);
            return p.Item0 < 24 && p.Item1 < 24 && p.Item2 < 24;
        }
    }

    public static bool HasReadyGuest(Mat rgba, bool rosterOpen = false) =>
        ReadyBadge(rgba, 603) || !rosterOpen && ReadyBadge(rgba, 856);

    public static bool IsGuestReady(Mat rgba, int slot) => ReadyBadge(rgba, slot == 0 ? 603 : 856);

    // The order captain occupies the far left card. A single prepared guest
    // is not enough in this five-slot room, even if that guest is in the middle.
    public static bool HasReadyOrderParty(Mat rgba, bool rosterOpen = false)
    {
        int ready = 0;
        for (int slot = 0; slot < (rosterOpen ? 2 : 4); slot++)
            if (ReadyBadge(rgba, 350 + slot * 253) && ++ready == 2) return true;
        return false;
    }

    private static bool IsGreen(Vec4b color) => color.Item1 >= 100 &&
        color.Item1 > color.Item0 * 1.25 && color.Item1 > color.Item2 * 1.8;

    private static bool ReadyBadge(Mat rgba, int x) =>
        IsGreen(rgba.At<Vec4b>(570, x)) && IsGreen(rgba.At<Vec4b>(570, x + 75));

    public static ScreenPoint? FindCaptainDeparture(Mat rgba, bool ownedOrder = false)
    {
        Vec4b captain = rgba.At<Vec4b>(572, ownedOrder ? 99 : 352);
        return captain.Item2 > 185 && captain.Item1 > 145 && captain.Item0 < 85 &&
            (ownedOrder ? HasReadyOrderParty(rgba) : HasReadyGuest(rgba)) &&
            IsGreen(rgba.At<Vec4b>(652, 1010)) && IsGreen(rgba.At<Vec4b>(655, 1190))
            ? new(1110, 663) : null;
    }
}
