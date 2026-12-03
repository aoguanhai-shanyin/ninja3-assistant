using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class HayabusaWeapons
{
    private static readonly ScreenPoint First = new(380, 628), Second = new(522, 618),
        Third = new(634, 618), Fourth = new(900, 628);
    private static readonly Point[][] SmallRim = MakeRays([36, 37, 38, 40, 41, 42, 43, 44, 45]);
    private static readonly Point[][] LargeRim = MakeRays([39, 40, 41, 46, 48, 50, 52, 54, 56]);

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
    }

    private readonly Slot[] slots = [new(), new(), new(), new()];
    private long lastObservation;

    public ScreenPoint? Observe(Mat pixels, ScreenPoint? first, long now, bool outerSlotsOnly = false) =>
        Observe(pixels, first, now, innerY: outerSlotsOnly ? null : Second.Y);

    public ScreenPoint? Observe(Mat pixels, ScreenPoint? first, long now, int? innerY)
    {
        bool continuous = lastObservation > 0 && now > lastObservation && now - lastObservation <= Qpc.Milliseconds(350);
        lastObservation = now;
        ScreenPoint? next = null;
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
                if (!pressed.IsCompletedSuccessfully || !pressed.Result) slot.Used = false;
                slot.Pressed = null;
            }
            slot.Ready = index switch
            {
                0 when first.HasValue => first,
                0 when HasReadyRim(pixels, First, LargeRim) => First,
                1 or 2 when innerY is { } y => InnerReady(index == 1 ? Second.X : Third.X, y),
                3 when HasReadyRim(pixels, Fourth, LargeRim) => Fourth,
                _ => null
            };
            if (slot.Ready.HasValue)
            {
                slot.MissingSince = 0;
                slot.ReadyFrames = Math.Min(2, slot.ReadyFrames + 1);
                if (!slot.Used && (index == 0 && first.HasValue || slot.ReadyFrames == 2)) next ??= slot.Ready;
            }
            else
            {
                slot.ReadyFrames = 0;
                if (slot.MissingSince == 0) slot.MissingSince = now;
                else if (now - slot.MissingSince >= Qpc.Milliseconds(1000)) slot.Used = false;
            }
        }
        return next;

        ScreenPoint? InnerReady(int x, int y)
        {
            var center = new ScreenPoint(x, y);
            return HasReadyRim(pixels, center, SmallRim) ? center : null;
        }
    }

    public void Accepted(ScreenPoint point, Task<bool>? pressed)
    {
        foreach (Slot slot in slots)
            if (slot.Ready == point)
            {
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
        }
    }

    internal static bool HasReadySmallSlot(Mat rgba, ScreenPoint center) => HasReadyRim(rgba, center, SmallRim);
    internal static bool HasReadyLargeSlot(Mat rgba, ScreenPoint center) => HasReadyRim(rgba, center, LargeRim);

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
