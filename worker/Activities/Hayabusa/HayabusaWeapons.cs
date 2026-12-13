using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class HayabusaWeapons(bool readTrainingCountdown = false)
{
    private static readonly ScreenPoint First = new(380, 628), Second = new(522, 618),
        Third = new(634, 618), Fourth = new(900, 628);
    private static readonly Point[][] SmallRim = MakeRays([36, 37, 38, 40, 41, 42, 43, 44, 45]);
    private static readonly Point[][] LargeRim = MakeRays([39, 40, 41, 46, 48, 50, 52, 54, 56]);
    private static readonly Point[][] SmallOutline = OutlineRays(41), LargeOutline = OutlineRays(48);

    private static Point[][] OutlineRays(int radius) =>
        MakeRays([radius - 15, radius - 12, radius - 9, radius - 6, radius - 4,
            radius - 2, radius, radius + 2, radius + 4, radius + 6, radius + 8]);

    private static Point[][] MakeRays(int[] radii) => Enumerable.Range(0, 32).Select(ray =>
        radii.Select(radius => new Point(
            (int)Math.Round(radius * Math.Cos(ray * Math.Tau / 32)),
            (int)Math.Round(radius * Math.Sin(ray * Math.Tau / 32)))).ToArray()).ToArray();

    private sealed class Slot
    {
        public ScreenPoint? Ready;
        public int ReadyFrames;
        public long MissingSince;
        public bool Used;
        public Task<bool>? Pressed;
        public ulong Icon, SubmittedIcon;
        public long RetryAfter;
    }

    private readonly Slot[] slots = [new(), new(), new(), new()];
    private long lastObservation;
    internal bool RetryUnspent { get; set; }
    internal ScreenPoint? RetryOffer { get; private set; }

    public ScreenPoint? Observe(Mat pixels, ScreenPoint? first, long now, bool outerSlotsOnly = false) =>
        Observe(pixels, first, now, innerY: outerSlotsOnly ? null : Second.Y);

    public ScreenPoint? Observe(Mat pixels, ScreenPoint? first, long now, int? innerY)
    {
        bool continuous = lastObservation > 0 && now > lastObservation && now - lastObservation <= Qpc.Milliseconds(350);
        lastObservation = now;
        ScreenPoint? next = null;
        RetryOffer = null;
        for (int index = 0; index < slots.Length; index++)
        {
            Slot slot = slots[index];
            if (!continuous)
            {
                slot.ReadyFrames = 0;
                slot.MissingSince = 0;
            }
            if (slot.Pressed is { IsCompleted: true } pressed)
            {
                if (!pressed.IsCompletedSuccessfully || !pressed.Result)
                {
                    slot.Used = false;
                    slot.RetryAfter = 0;
                }
                slot.Pressed = null;
            }
            slot.Ready = index switch
            {
                0 when !readTrainingCountdown && first.HasValue => first,
                0 => ReadyAt(First, large: true),
                1 or 2 when innerY is { } y => ReadyAt(new(index == 1 ? Second.X : Third.X, y), large: false),
                3 => ReadyAt(Fourth, large: true),
                _ => null
            };
            if (slot.Ready.HasValue)
            {
                slot.MissingSince = 0;
                slot.ReadyFrames = Math.Min(2, slot.ReadyFrames + 1);
                if (RetryUnspent)
                {
                    slot.Icon = ReadIcon(pixels, slot.Ready.Value);
                    if (!continuous || slot.Icon != slot.SubmittedIcon) slot.RetryAfter = 0;
                    if (slot.RetryAfter != 0 && now >= slot.RetryAfter && slot.Pressed is null)
                        RetryOffer ??= slot.Ready;
                }
                if (!slot.Used && (index == 0 && first.HasValue || slot.ReadyFrames == 2)) next ??= slot.Ready;
            }
            else
            {
                slot.RetryAfter = 0;
                slot.ReadyFrames = 0;
                if (slot.MissingSince == 0) slot.MissingSince = now;
                else if (now - slot.MissingSince >= Qpc.Milliseconds(1000)) slot.Used = false;
            }
        }
        if (next.HasValue) RetryOffer = null;
        return next ?? RetryOffer;

        ScreenPoint? ReadyAt(ScreenPoint center, bool large)
        {
            bool ready = readTrainingCountdown ? TrainingSlotReady(pixels, center, large) :
                HasReadyRim(pixels, center, large ? LargeRim : SmallRim);
            return ready ? center : null;
        }
    }

    public void Accepted(ScreenPoint point, Task<bool>? pressed)
    {
        foreach (Slot slot in slots)
            if (slot.Ready == point)
            {
                slot.RetryAfter = RetryUnspent && !slot.Used ? lastObservation + Qpc.Milliseconds(1000) : 0;
                slot.SubmittedIcon = slot.Icon;
                slot.Used = true;
                slot.Pressed = pressed;
                return;
            }
    }

    public void Reset()
    {
        lastObservation = 0;
        foreach (Slot slot in slots)
        {
            slot.Used = false;
            slot.Pressed = null;
            slot.RetryAfter = 0;
        }
    }

    // Include the charge badge: spending one charge may leave the main button ready.
    private static unsafe ulong ReadIcon(Mat image, ScreenPoint center)
    {
        ulong bits = 0;
        int channels = image.Channels(), stride = checked((int)image.Step());
        byte* origin = (byte*)image.Ptr(center.Y) + center.X * channels;
        for (int y = -24; y <= 24; y += 8)
            for (int x = -24; x <= 24; x += 8) Sample(x, y);
        for (int x = 20; x <= 26; x += 3)
            for (int y = 20; y <= 32; y += 3) Sample(x, y);
        return bits;

        void Sample(int dx, int dy)
        {
            byte* p = origin + dy * stride + dx * channels;
            bits = bits << 1 | (p[0] + p[1] + p[2] >= 360 ? 1UL : 0UL);
        }
    }

    internal static bool HasReadySmallSlot(Mat rgba, ScreenPoint center) => HasReadyRim(rgba, center, SmallRim);
    internal static bool HasReadyLargeSlot(Mat rgba, ScreenPoint center) => HasReadyRim(rgba, center, LargeRim);

    internal static bool TrainingSlotReady(Mat image, ScreenPoint center, bool large)
    {
        // The small slots can disappear after a relay. Require the circular button itself.
        if (!HasReadyRim(image, center, large ? LargeRim : SmallRim) &&
            !HasSlotOutline(image, center, large ? LargeOutline : SmallOutline)) return false;
        using var label = image.SubMat(new Rect(center.X - 32, center.Y - 23, 65, 47));
        using var mask = new Mat();
        Cv2.InRange(label, new Scalar(202, 202, 202, 0), Scalar.All(255), mask);
        Cv2.FindContours(mask, out Point[][] strokes, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        foreach (var stroke in strokes)
        {
            var glyph = Cv2.BoundingRect(stroke);
            if (glyph.Y is >= 7 and <= 13 && glyph.Bottom is >= 33 and <= 39 &&
                glyph.Height is >= 21 and <= 30 && glyph.Width is >= 5 and <= 23 &&
                Cv2.ContourArea(stroke) >= 62) return false;
        }
        return true;
    }

    private static unsafe bool HasSlotOutline(Mat image, ScreenPoint center, Point[][] rays)
    {
        int stride = checked((int)image.Step()), channels = image.Channels();
        byte* origin = (byte*)image.Ptr(center.Y) + center.X * channels;
        int edges = 0;
        foreach (var ray in rays)
        {
            int rim = 255, adjacent = 0;
            for (int i = 0; i < ray.Length; i++)
            {
                byte* p = origin + ray[i].Y * stride + ray[i].X * channels;
                int v = Math.Max(p[0], Math.Max(p[1], p[2]));
                if (i is >= 3 and <= 8) rim = Math.Min(rim, v);
                else adjacent = Math.Max(adjacent, v);
            }
            if (rim < 75 && adjacent - rim > 48) edges++;
        }
        return edges >= 25;
    }

    // Each usable slot shows a pale ring with a dark inner border. The
    // cooldown number inside the icon can be white too. Only sample the annulus.
    private static unsafe bool HasReadyRim(Mat image, ScreenPoint center, Point[][] rays)
    {
        int stride = checked((int)image.Step()), channels = image.Channels();
        byte* origin = (byte*)image.Ptr(center.Y) + center.X * channels;
        int lit = 0;
        foreach (Point[] ray in rays)
        {
            int dark = 255, bright = 0;
            for (int i = 0; i < ray.Length; i++)
            {
                byte* pixel = origin + ray[i].Y * stride + ray[i].X * channels;
                int high = Math.Max(pixel[0], Math.Max(pixel[1], pixel[2]));
                if (i < 3) dark = Math.Min(dark, high);
                else
                {
                    int low = Math.Min(pixel[0], Math.Min(pixel[1], pixel[2]));
                    if (high - low <= 55) bright = Math.Max(bright, low);
                }
            }
            if (bright >= 185 && bright - dark >= 45) lit++;
        }
        return lit >= 25;
    }
}
