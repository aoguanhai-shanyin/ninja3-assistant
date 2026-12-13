using OpenCvSharp;

namespace Ninja3Worker;

internal sealed record HayabusaTeachingDodge(string Id, string Name, HayabusaTimedStep[] Steps)
{
    // BV1P4qEYZE7f, original 60 fps, 391.700–396.267 seconds. Read the button
    // shrink animation for input timing. The right button can also add a jump in flight.
    public static readonly HayabusaTeachingDodge GroundSlam1 = new("p3_ground_slam_1", "砸地板一式",
    [
        new(0, HayabusaMove.Jump), new(200, HayabusaMove.Jump), new(367, HayabusaMove.Jump),
        new(700, HayabusaMove.Drop), new(867, HayabusaMove.Jump), new(1083, HayabusaMove.Jump),
        new(1283, HayabusaMove.Jump), new(1433, HayabusaMove.Jump), new(1667, HayabusaMove.Drop),
        new(1833, HayabusaMove.Jump), new(2017, HayabusaMove.Jump), new(2200, HayabusaMove.Jump),
        new(2367, HayabusaMove.Jump), new(2700, HayabusaMove.Drop), new(2883, HayabusaMove.Jump),
        new(3117, HayabusaMove.Jump), new(3283, HayabusaMove.Jump), new(3450, HayabusaMove.Jump),
        new(3750, HayabusaMove.Drop), new(3900, HayabusaMove.Jump), new(4233, HayabusaMove.Jump),
        new(4400, HayabusaMove.Jump), new(4567, HayabusaMove.Jump)
    ]);

    // Original 60 fps, relative to the first dark clone appearing at frame 24026.
    public static readonly HayabusaTeachingDodge GroundSlam2 = new("p3_ground_slam_2", "砸地板二式",
    [
        new(33, HayabusaMove.Jump), new(117, HayabusaMove.Drop), new(333, HayabusaMove.Jump),
        new(600, HayabusaMove.Drop), new(950, HayabusaMove.Jump), new(1167, HayabusaMove.Jump),
        new(1367, HayabusaMove.Jump), new(1683, HayabusaMove.Drop), new(1800, HayabusaMove.Jump),
        new(2317, HayabusaMove.Jump), new(2500, HayabusaMove.Jump), new(2650, HayabusaMove.Jump),
        new(2950, HayabusaMove.Drop), new(3150, HayabusaMove.Jump), new(3367, HayabusaMove.Jump),
        new(3550, HayabusaMove.Jump), new(3983, HayabusaMove.Drop), new(4133, HayabusaMove.Jump),
        new(4467, HayabusaMove.Jump), new(4650, HayabusaMove.Jump), new(5083, HayabusaMove.Drop),
        new(5233, HayabusaMove.Jump), new(5567, HayabusaMove.Jump), new(5733, HayabusaMove.Jump),
        new(6117, HayabusaMove.Drop), new(6250, HayabusaMove.Jump), new(6683, HayabusaMove.Jump),
        new(6850, HayabusaMove.Jump), new(7050, HayabusaMove.Jump), new(7683, HayabusaMove.Drop),
        new(7817, HayabusaMove.Jump)
    ]);

    // BV1P4qEYZE7f, public 30 fps. Frame 4075 is the first jump, 4258 starts
    // an edited slow replay. Frame 4572 matches 4257; normal play resumes
    // from that point. The HUD clock independently confirms the tail timing.
    public static readonly HayabusaTeachingDodge Shuriken3 = new("p1_shuriken_3", "手里剑三式",
    [
        new(0, HayabusaMove.Jump), new(133, HayabusaMove.FlipDown), new(400, HayabusaMove.FlipUp),
        new(567, HayabusaMove.FlipDown), new(833, HayabusaMove.FlipUp), new(967, HayabusaMove.Jump),
        new(1100, HayabusaMove.FlipDown), new(1333, HayabusaMove.FlipUp), new(1500, HayabusaMove.FlipDown),
        new(1733, HayabusaMove.FlipUp), new(1867, HayabusaMove.Jump), new(2067, HayabusaMove.FlipDown),
        new(2300, HayabusaMove.FlipUp), new(2433, HayabusaMove.Jump), new(2600, HayabusaMove.FlipDown),
        new(2767, HayabusaMove.FlipUp), new(3667, HayabusaMove.Jump), new(3800, HayabusaMove.FlipDown),
        new(4033, HayabusaMove.FlipUp), new(4200, HayabusaMove.FlipDown), new(4433, HayabusaMove.FlipUp),
        new(4633, HayabusaMove.Jump), new(4767, HayabusaMove.FlipDown), new(5000, HayabusaMove.FlipUp),
        new(5167, HayabusaMove.FlipDown), new(5400, HayabusaMove.FlipUp), new(5533, HayabusaMove.Jump),
        new(5700, HayabusaMove.FlipDown), new(6000, HayabusaMove.FlipUp), new(6133, HayabusaMove.FlipDown),
        new(6400, HayabusaMove.FlipUp), new(7333, HayabusaMove.Jump), new(7533, HayabusaMove.FlipDown),
        new(8433, HayabusaMove.FlipUp), new(8633, HayabusaMove.Jump), new(8967, HayabusaMove.Jump),
        new(9433, HayabusaMove.Jump)
    ]);

    // BV1P4qEYZE7f, first visible high shuriken at 158.700. Button feedback
    // from the replay is aligned to the original-speed display before conversion.
    public static readonly HayabusaTeachingDodge Shuriken4 = new("p1_shuriken_4", "手里剑四式",
    [
        new(1550, HayabusaMove.FlipDown), new(1767, HayabusaMove.Roll), new(2167, HayabusaMove.FlipUp),
        new(2400, HayabusaMove.Jump), new(2683, HayabusaMove.FlipDown), new(3117, HayabusaMove.FlipUp),
        new(3333, HayabusaMove.Jump), new(3633, HayabusaMove.FlipDown), new(4050, HayabusaMove.FlipUp),
        new(4283, HayabusaMove.Jump), new(4433, HayabusaMove.FlipDown), new(5783, HayabusaMove.FlipUp),
        new(6017, HayabusaMove.Jump), new(6317, HayabusaMove.FlipDown), new(6783, HayabusaMove.FlipUp),
        new(7000, HayabusaMove.Jump), new(7283, HayabusaMove.FlipDown), new(7717, HayabusaMove.FlipUp),
        new(7933, HayabusaMove.Jump), new(8000, HayabusaMove.FlipDown)
    ]);
}

internal sealed class HayabusaShurikenOpening
{
    private long generation, lastColumn;
    private (long At, double X, double Height)? top;

    public long? Read(GameScreen screen)
    {
        var frame = screen.Frame;
        if (frame.Generation != generation)
        {
            lastColumn = 0;
            top = null;
            generation = frame.Generation;
        }
        if (screen.RopeHeight is not { } rope || screen.Attacks is not { } attacks) return null;
        long now = frame.CapturedAt;
        int count = 0;
        double x = 0, dy = 0;
        bool between = false, middle = false, lower = false;
        foreach (var attack in attacks)
        {
            if (attack.Kind != "shuriken") continue;
            var body = attack.Body;
            double cx = (body.Left + body.Right) / 2, cy = (body.Top + body.Bottom) / 2 - rope;
            if (cx is < 920 or > 1080) continue;
            count++;
            x = cx;
            dy = cy;
            if (top is not { } first || Math.Abs(cx - first.X) > 38) continue;
            double fromTop = cy - first.Height;
            // Forms one and four build the same first four rows from the top.
            // The four opening then fills the gap between the two highest rows.
            between |= fromTop / -first.Height is >= .14 and <= .26;
            middle |= fromTop is >= 65 and <= 145;
            lower |= fromTop is >= 150 and <= 325;
        }
        if (top is { } pending)
        {
            long elapsed = now - pending.At;
            if (elapsed <= Qpc.Milliseconds(1100) && elapsed >= Qpc.Milliseconds(200) && between && middle && lower)
            {
                top = null;
                lastColumn = now;
                return pending.At;
            }
            if (elapsed > Qpc.Milliseconds(1100)) top = null;
        }
        // A fully formed column is ambiguous. Only an isolated high start selects form four.
        if (count == 1 && dy <= -190 && (lastColumn == 0 || now - lastColumn >= Qpc.Milliseconds(320)))
            top = (now, x, dy);
        if (count > 0) lastColumn = now;
        return null;
    }
}

internal sealed class HayabusaSlamOpening : IDisposable
{
    private const int Top = 194, Width = 340, Height = 275;
    private readonly Mat mask = new(Height, Width, MatType.CV_8UC1);
    private readonly Mat headMask = new(287, 100, MatType.CV_8UC1);
    private readonly Mat secondHead = new(294, 210, MatType.CV_8UC1), secondClone = new(294, 210, MatType.CV_8UC1);
    private readonly Mat labels = new(), stats = new(), centers = new();
    private readonly Queue<(long At, ScreenPoint Point)> heads = new();
    private long generation, leftAt, lastArc, lastSecond;
    private bool leftWasVisible, rightWasVisible;

    public HayabusaTeachingDodge? Read(FrameStamp frame, Mat image, bool rgba)
    {
        if (generation != frame.Generation)
        {
            Reset();
            generation = frame.Generation;
        }
        long now = frame.CapturedAt;
        ScreenPoint? head = FindHead(image, rgba);
        while (heads.TryPeek(out var old) && now - old.At > Qpc.Milliseconds(150)) heads.Dequeue();
        bool left = FindArc(image, rgba, mirrored: false), right = FindArc(image, rgba, mirrored: true);
        // Only the opening combines an isolated left arc with the right boss diving.
        bool opened = false;
        if (left && !leftWasVisible && !right && !rightWasVisible && head is { X: >= 1085 and <= 1135, Y: >= 135 and <= 278 } current &&
            (lastArc == 0 || now - lastArc >= Qpc.Milliseconds(650)))
        {
            bool hasPriorHead = false;
            foreach (var previous in heads)
            {
                if (now - previous.At < Qpc.Milliseconds(60) || Math.Abs(current.X - previous.Point.X) > 30) continue;
                hasPriorHead = true;
                opened |= current.Y - previous.Point.Y is >= 20 and <= 155;
            }
            if (!opened && !hasPriorHead) leftAt = now;
        }
        long gap = now - leftAt;
        opened |= right && !rightWasVisible && leftAt != 0 &&
            gap >= Qpc.Milliseconds(65) && gap <= Qpc.Milliseconds(195);
        if (opened || right || gap > Qpc.Milliseconds(195)) leftAt = 0;
        if (left || right) lastArc = now;
        leftWasVisible = left;
        rightWasVisible = right;
        if (head.HasValue) heads.Enqueue((now, head.Value));
        bool second = false;
        if (FindSecondForm(image, rgba))
        {
            second = lastSecond == 0 || now - lastSecond >= Qpc.Milliseconds(1200);
            lastSecond = now;
        }
        return opened ? HayabusaTeachingDodge.GroundSlam1 : second ? HayabusaTeachingDodge.GroundSlam2 : null;
    }

    public void Reset()
    {
        leftAt = lastArc = lastSecond = 0;
        leftWasVisible = rightWasVisible = false;
        heads.Clear();
    }

    private unsafe ScreenPoint? FindHead(Mat image, bool rgba)
    {
        const int left = 1065, top = 43;
        int red = rgba ? 0 : 2, blue = rgba ? 2 : 0, channels = image.Channels();
        int width = headMask.Cols, height = headMask.Rows;
        int colored = 0;
        for (int y = 0; y < height; y++)
        {
            byte* pixel = (byte*)image.Ptr(top + y) + left * channels;
            byte* row = (byte*)headMask.Ptr(y);
            for (int x = 0; x < width; x++, pixel += channels)
            {
                int r = pixel[red], g = pixel[1], b = pixel[blue];
                bool light = IsWhiteHead(r, g, b);
                row[x] = light ? (byte)255 : (byte)0;
                if (light) colored++;
            }
        }
        if (colored < 320) return null;
        int count = Cv2.ConnectedComponentsWithStats(headMask, labels, stats, centers);
        int largest = 0;
        ScreenPoint? found = null;
        for (int i = 1; i < count; i++)
        {
            int w = stats.At<int>(i, 2), h = stats.At<int>(i, 3), area = stats.At<int>(i, 4);
            if (w is < 23 or > 47 || h is < 16 or > 42 || area is < 320 or > 900 || area <= largest) continue;
            found = new(left + stats.At<int>(i, 0) + w / 2, top + stats.At<int>(i, 1) + h / 2);
            largest = area;
        }
        return found;
    }

    private static bool IsWhiteHead(int r, int g, int b) =>
        r > 156 && g > 160 && b > 165 && Math.Abs(r - g) < 46 && Math.Abs(b - g) < 47;

    private unsafe bool FindSecondForm(Mat image, bool rgba)
    {
        // The white-haired boss stays aloft directly above an unlit dark clone before the first beam.
        const int left = 1030, top = 130, width = 210, height = 294;
        int red = rgba ? 0 : 2, blue = rgba ? 2 : 0, channels = image.Channels();
        int whites = 0;
        for (int y = 0; y < height; y++)
        {
            byte* pixel = (byte*)image.Ptr(top + y) + left * channels;
            byte* head = (byte*)secondHead.Ptr(y), clone = (byte*)secondClone.Ptr(y);
            for (int x = 0; x < width; x++, pixel += channels)
            {
                int r = pixel[red], g = pixel[1], b = pixel[blue];
                bool light = IsWhiteHead(r, g, b);
                head[x] = light ? (byte)255 : (byte)0;
                clone[x] = r < 30 && g < 37 && b < 45 ? (byte)255 : (byte)0;
                if (light) whites++;
            }
        }
        if (whites < 320) return false;
        int count = Cv2.ConnectedComponentsWithStats(secondHead, labels, stats, centers);
        Rect? white = null;
        for (int i = 1; i < count; i++)
        {
            Rect bounds = Bounds(i);
            if (bounds.X is >= 1138 and <= 1160 && bounds.Y is >= 145 and <= 248 && bounds.Width is >= 23 and <= 47 &&
                bounds.Height is >= 16 and <= 42 && stats.At<int>(i, 4) is >= 320 and <= 880)
                white = bounds;
        }
        if (white is not { } boss) return false;
        count = Cv2.ConnectedComponentsWithStats(secondClone, labels, stats, centers);
        for (int i = 1; i < count; i++)
        {
            Rect bounds = Bounds(i);
            int xDifference = Math.Abs(bounds.X + bounds.Width / 2 - boss.X - boss.Width / 2);
            if (bounds.X is >= 1090 and <= 1145 && bounds.Width is >= 60 and <= 120 && bounds.Height is >= 70 and <= 118 &&
                stats.At<int>(i, 4) is >= 1050 and <= 4000 && bounds.Y - boss.Y is >= 55 and <= 158 && xDifference <= 47)
                return true;
        }
        return false;

        Rect Bounds(int row) => new(left + stats.At<int>(row, 0), top + stats.At<int>(row, 1), stats.At<int>(row, 2), stats.At<int>(row, 3));
    }

    private unsafe bool FindArc(Mat image, bool rgba, bool mirrored)
    {
        int blue = rgba ? 2 : 0, red = rgba ? 0 : 2, channels = image.Channels();
        int start = mirrored ? (image.Width - 1) * channels : 0;
        int stride = mirrored ? -channels : channels;
        int colored = 0;
        for (int y = 0; y < Height; y++)
        {
            byte* pixel = (byte*)image.Ptr(Top + y) + start;
            byte* row = (byte*)mask.Ptr(y);
            for (int x = 0; x < Width; x++, pixel += stride)
            {
                int b = pixel[blue], g = pixel[1], r = pixel[red];
                bool cyan = g > 155 && b > 226 && b - r > 75 && g - r > 40;
                row[x] = cyan ? (byte)255 : (byte)0;
                if (cyan) colored++;
            }
        }
        if (colored < 2800) return false;
        int count = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centers);
        for (int i = 1; i < count; i++)
        {
            int x = stats.At<int>(i, 0), y = stats.At<int>(i, 1), w = stats.At<int>(i, 2), h = stats.At<int>(i, 3);
            if (w is >= 70 and <= 335 && h >= 95 && stats.At<int>(i, 4) >= 2800 && Top + y + h >= 355 && x + w >= 210)
                return true;
        }
        return false;
    }

    public void Dispose()
    {
        mask.Dispose();
        headMask.Dispose();
        secondHead.Dispose();
        secondClone.Dispose();
        labels.Dispose();
        stats.Dispose();
        centers.Dispose();
    }
}
