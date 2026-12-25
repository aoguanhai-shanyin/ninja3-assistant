using OpenCvSharp;

namespace Ninja3Worker;

internal readonly record struct LoginPage(FrameStamp Frame, ScreenPoint LoginButton)
{
    public static LoginPage? Read(FrameStamp frame, GameScreenReader reader) =>
        reader.Match("startup-login") is { } login && reader.Match("startup-server") is not null
            ? new(frame, login) : null;

    public bool EnterSelectedServer(TouchLoop touch, TaskCompletionSource<bool> pressed) =>
        new GameScreen(Frame, GameScene.Login).TapAt(LoginButton, touch, holdMs: 70, pressed: pressed);

    public static unsafe bool MayBeVisible(Mat bottomUpRgba)
    {
        // Both sides of 登录 must be enabled before checking the button and the server selector.
        Vec4b* row = (Vec4b*)bottomUpRgba.Ptr(FrameLoop.Height - 1 - 511);
        return Gold(row[560]) && Gold(row[713]);

        static bool Gold(Vec4b p) => p.Item0 >= 200 && p.Item1 >= 155 && p.Item2 <= 155 && p.Item1 > p.Item2 + 45;
    }

    public static unsafe bool AccountSignInInProgress(Mat bottomUpRgba)
    {
        // The account SDK draws a white card, a bordered account-switch button, and dims 登录 underneath.
        Vec4b Pixel(int x, int y) => ((Vec4b*)bottomUpRgba.Ptr(FrameLoop.Height - 1 - y))[x];
        static bool White(Vec4b p) => p.Item0 >= 246 && p.Item1 >= 246 && p.Item2 >= 246;
        static bool Border(Vec4b p) => p.Item0 is >= 155 and <= 205 &&
            Math.Abs(p.Item0 - p.Item1) < 5 && Math.Abs(p.Item0 - p.Item2) < 5;
        Vec4b button = Pixel(713, 511);
        return button.Item0 is > 70 and < 155 && button.Item1 > button.Item2 + 35 &&
            White(Pixel(360, 50)) && White(Pixel(920, 135)) &&
            Border(Pixel(746, 90)) && Border(Pixel(905, 90));
    }

    public static unsafe ScreenPoint? ChannelPromotionClose(Mat bottomUpRgba)
    {
        Vec4b Pixel(int x, int y) => ((Vec4b*)bottomUpRgba.Ptr(FrameLoop.Height - 1 - y))[x];
        static bool White(Vec4b p) => p.Item0 >= 195 && p.Item1 >= 195 && p.Item2 >= 195 &&
            Math.Abs(p.Item0 - p.Item2) <= 14;
        static bool Dark(Vec4b p) => p.Item0 < 150 && p.Item1 < 150 && p.Item2 < 150;
        static bool Red(Vec4b p) => p.Item0 >= 45 && p.Item0 > Math.Max(p.Item1, p.Item2) + 30;
        static bool Gold(Vec4b p) => p.Item0 >= 185 && p.Item1 >= 140 && p.Item1 > p.Item2 + 28;
        static bool Ribbon(Vec4b p) => p.Item0 >= 180 && p.Item1 >= 175 && p.Item1 > p.Item2 + 40;

        // Require the ring and both strokes of the X, then distinguish the two observed banners above it.
        if (!White(Pixel(640, 633)) || !White(Pixel(640, 678)) || !White(Pixel(617, 655)) || !White(Pixel(662, 655)) ||
            !White(Pixel(632, 648)) || !White(Pixel(647, 648)) || !White(Pixel(632, 663)) || !White(Pixel(647, 663)) ||
            !Dark(Pixel(640, 642)) || !Dark(Pixel(627, 655))) return null;
        bool signInGift = Gold(Pixel(500, 482)) && Gold(Pixel(684, 480)) &&
            Red(Pixel(570, 554)) && Red(Pixel(600, 554)) && Red(Pixel(680, 554)) && White(Pixel(581, 567));
        bool benefitsCenter = Gold(Pixel(510, 388)) && Gold(Pixel(699, 415)) &&
            Ribbon(Pixel(465, 470)) && Ribbon(Pixel(670, 477)) && Ribbon(Pixel(780, 484)) &&
            Gold(Pixel(556, 546)) && Gold(Pixel(705, 550));
        return signInGift || benefitsCenter ? new(640, 655) : null;
    }

    internal static unsafe bool EmptyLoginResponseVisible(Mat bottomUpRgba)
    {
        Vec4b Pixel(int x, int y) => ((Vec4b*)bottomUpRgba.Ptr(FrameLoop.Height - 1 - y))[x];
        static bool White(Vec4b p) => p.Item0 >= 246 && p.Item1 >= 246 && p.Item2 >= 246;
        if (!White(Pixel(274, 220)) || !White(Pixel(1001, 220)) ||
            !White(Pixel(274, 493)) || !White(Pixel(1001, 493)) ||
            White(Pixel(245, 265)) || White(Pixel(1036, 265))) return false;

        // The channel SDK shows a short first line and a single teal action.
        // Reject longer notices and two-button account prompts before OCR.
        return Ink(new(303, 243, 164, 49)) >= 120 && Ink(new(301, 313, 349, 41)) >= 150 &&
            Ink(new(652, 312, 341, 40)) < 5 && Ink(new(701, 437, 162, 46)) < 5 &&
            Ink(new(900, 440, 71, 41), teal: true) >= 30;

        int Ink(Rect area, bool teal = false)
        {
            int count = 0;
            for (int y = area.Y; y < area.Bottom; y += 3)
            {
                Vec4b* row = (Vec4b*)bottomUpRgba.Ptr(FrameLoop.Height - 1 - y);
                for (int x = area.X; x < area.Right; x += 3)
                {
                    var p = row[x];
                    if (teal ? p.Item0 < 64 && p.Item1 is > 101 and < 177 && p.Item2 > 88 && p.Item1 > p.Item2
                        : !White(p)) count++;
                }
            }
            return count;
        }
    }

    public static ScreenPoint? NetworkButton(Func<string, Rect, OcrLabels.Hit?> read)
    {
        Rect title = new(495, 260, 300, 70), message = new(395, 332, 490, 68), button = new(515, 502, 240, 72);
        if (read("网络异常", title) is not null && read("请检查您的网络连接并重试", message) is not null)
            return read("^重试$", button)?.Center;
        if (read("网络错误", title) is not null && read("与服务器失去连接", message) is not null &&
            read("[点占]击返回登[陆录]界面", new(480, 385, 340, 67)) is not null)
            return read("^确定$", button)?.Center;
        if (read("^网络(错误|异常)$", title) is not null &&
            read("^与服务器通信(发生网络错误|超时)$", new(440, 316, 400, 54)) is not null &&
            read("^[点占]击重新连接$", new(495, 375, 290, 52)) is not null)
            return read("^确定$", button)?.Center;
        if (read("^登录提示$", new(280, 226, 716, 76)) is not null &&
            read("^异常信息:登录返回为空。$", new(279, 304, 717, 49)) is not null)
            return read("^确定$", new(860, 414, 133, 82))?.Center;
        return null;
    }
}
