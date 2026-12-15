using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class HayabusaWeapons(bool readTrainingCountdown = false, bool allowSecondStage = false)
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
        public bool Used, ConfirmedFirst, PendingSecond, ConfirmedSecond, SawSecondCue, BlockOldSecondCue;
        public long PendingVisualAt;
        public Task<bool>? Pressed;
        public ulong Icon, SubmittedIcon;
        public long RetryAfter, FirstAt, SecondAt;
        public int SecondAttempts, SecondHiddenFrames;
    }

    private readonly Slot[] slots = [new(), new(), new(), new()];
    private long lastObservation;
    internal bool RetryUnspent { get; set; }
    internal ScreenPoint? RetryOffer { get; private set; }
    internal ScreenPoint? SecondStageOffer { get; private set; }
    internal ScreenPoint? CooldownConfirmed { get; private set; }

    public ScreenPoint? Observe(Mat pixels, ScreenPoint? first, long now, bool outerSlotsOnly = false) =>
        Observe(pixels, first, now, innerY: outerSlotsOnly ? null : Second.Y);

    public ScreenPoint? Observe(Mat pixels, ScreenPoint? first, long now, int? innerY, bool confirmCooldown = false,
        bool singleReadyFrame = false)
    {
        bool continuous = lastObservation > 0 && now > lastObservation &&
            (singleReadyFrame || now - lastObservation <= Qpc.Milliseconds(350));
        lastObservation = now;
        ScreenPoint? next = null;
        RetryOffer = SecondStageOffer = CooldownConfirmed = null;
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
                bool accepted = pressed.IsCompletedSuccessfully && pressed.Result;
                if (confirmCooldown && accepted)
                    slot.PendingVisualAt = slot.PendingSecond ? slot.SecondAt : slot.FirstAt;
                if (slot.PendingSecond)
                {
                    // The SDK receipt confirms only that a touch reached the button.
                    // A cast is confirmed later by the on-screen transition.
                    if (!accepted)
                    {
                        slot.SecondAt = 0;
                        slot.SecondAttempts--;
                    }
                }
                else if (accepted)
                {
                    slot.ConfirmedFirst = true;
                    slot.SecondAttempts = slot.SecondHiddenFrames = 0;
                    slot.SecondAt = 0;
                }
                else
                {
                    slot.Used = false;
                    slot.RetryAfter = 0;
                }
                slot.Pressed = null;
                slot.PendingSecond = false;
            }
            slot.Ready = index switch
            {
                0 when !readTrainingCountdown && first.HasValue => first,
                0 => ReadyAt(First, large: true),
                1 or 2 when innerY is { } y => ReadyAt(new(index == 1 ? Second.X : Third.X, y), large: false),
                3 => ReadyAt(Fourth, large: true),
                _ => null
            };
            if (allowSecondStage && index is 0 or 3)
            {
                var point = index == 0 ? First : Fourth;
                slot.SawSecondCue = (slot.Ready.HasValue || slot.ConfirmedFirst) && HasSecondStageCue(pixels, point);
                if (!slot.SawSecondCue) slot.BlockOldSecondCue = false;
            }
            if (allowSecondStage && index is 0 or 3 && slot.ConfirmedFirst && !slot.ConfirmedSecond &&
                slot.Pressed is null)
            {
                var point = index == 0 ? First : Fourth;
                if (slot.SawSecondCue && !slot.BlockOldSecondCue)
                {
                    slot.Ready = point;
                    slot.SecondHiddenFrames = 0;
                    if (slot.SecondAttempts < 4 && now - slot.FirstAt >= Qpc.Milliseconds(650) &&
                        (slot.SecondAt == 0 || now - slot.SecondAt >= Qpc.Milliseconds(500)))
                        SecondStageOffer ??= point;
                }
                else if (slot.SecondAt != 0 && !slot.Ready.HasValue &&
                    now - slot.SecondAt >= Qpc.Milliseconds(120) && ++slot.SecondHiddenFrames >= 2)
                    slot.ConfirmedSecond = true;
            }
            if (confirmCooldown && slot.PendingVisualAt > 0)
            {
                ScreenPoint? center = index switch
                {
                    0 => First,
                    3 => Fourth,
                    1 or 2 when innerY is { } y => new(index == 1 ? Second.X : Third.X, y),
                    _ => null
                };
                if (center is { } point && now - slot.PendingVisualAt <= Qpc.Milliseconds(2000) &&
                    !slot.Ready.HasValue && HasCenteredCooldown(pixels, point))
                {
                    CooldownConfirmed ??= point;
                    slot.PendingVisualAt = 0;
                }
                else if (now - slot.PendingVisualAt > Qpc.Milliseconds(2000))
                    slot.PendingVisualAt = 0;
            }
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
                if (!slot.Used && (singleReadyFrame || index == 0 && first.HasValue || slot.ReadyFrames == 2)) next ??= slot.Ready;
            }
            else
            {
                slot.RetryAfter = 0;
                slot.ReadyFrames = 0;
                if (slot.MissingSince == 0) slot.MissingSince = now;
                else if (now - slot.MissingSince >= Qpc.Milliseconds(1000))
                    slot.Used = slot.ConfirmedFirst = slot.ConfirmedSecond = false;
            }
        }
        if (next.HasValue || SecondStageOffer.HasValue) RetryOffer = null;
        return SecondStageOffer ?? next ?? RetryOffer;

        ScreenPoint? ReadyAt(ScreenPoint center, bool large)
        {
            bool ready = readTrainingCountdown ? TrainingSlotReady(pixels, center, large) :
                HasReadyRim(pixels, center, large ? LargeRim : SmallRim);
            // A combat flash can light the outer rim while the actual button
            // still displays its own cooldown number.
            if (ready && confirmCooldown && HasCenteredCooldown(pixels, center)) return null;
            return ready && (!large || pixels.Channels() != 4 ||
                !TeamBattleHud.DisabledWeapon(pixels, center)) ? center : null;
        }
    }

    public void Accepted(ScreenPoint point, Task<bool>? pressed)
    {
        foreach (Slot slot in slots)
            if (slot.Ready == point)
            {
                if (SecondStageOffer == point)
                {
                    slot.PendingSecond = pressed is not null;
                    slot.SecondAt = lastObservation;
                    slot.SecondAttempts++;
                    slot.SecondHiddenFrames = 0;
                    slot.Pressed = pressed;
                    return;
                }
                slot.RetryAfter = RetryUnspent && !slot.Used ? lastObservation + Qpc.Milliseconds(1000) : 0;
                slot.SubmittedIcon = slot.Icon;
                slot.Used = true;
                slot.FirstAt = lastObservation;
                // A cue already in the same frame as the first press is not proof
                // that this press armed a second stage (e.g. a static HUD or stale rim).
                slot.BlockOldSecondCue = slot.SawSecondCue;
                slot.Pressed = pressed;
                return;
            }
    }

    public void Reset()
    {
        lastObservation = 0;
        RetryOffer = SecondStageOffer = CooldownConfirmed = null;
        foreach (Slot slot in slots)
        {
            slot.Used = slot.ConfirmedFirst = slot.PendingSecond = slot.ConfirmedSecond = false;
            slot.Pressed = null;
            slot.Ready = null;
            slot.ReadyFrames = 0;
            slot.SecondAttempts = slot.SecondHiddenFrames = 0;
            slot.SawSecondCue = slot.BlockOldSecondCue = false;
            slot.MissingSince = 0;
            slot.FirstAt = slot.SecondAt = slot.RetryAfter = slot.PendingVisualAt = 0;
        }
    }

    // The outer weapon's second action displays a short timer above its
    // icon and the bright one-charge glyph in its dark badge. Timer paint
    // varies by weapon; the orange recast can lack a white outline.
    internal static bool HasSecondStageCue(Mat image, ScreenPoint slot)
    {
        if (image.Channels() != 4 || slot.X < 46 || slot.X + 46 >= image.Width || slot.Y < 82 || slot.Y + 48 >= image.Height)
            return false;
        if (WeekendVision.Share(image, new(slot.X + 25, slot.Y + 22, 12, 23),
                White) is < .12 or > .53 ||
            WeekendVision.Share(image, new(slot.X + 21, slot.Y + 19, 24, 29), static p =>
                WeekendVision.Maximum(p) < 75) < .50)
            return false;

        // The timer moves vertically as the icon pulses after the first cast.
        // Verify its short white outline and cyan interior together in the slot ROI.
        Span<int> rim = stackalloc int[33];
        Span<int> cyan = stackalloc int[33];
        Span<int> brightRun = stackalloc int[33];
        rim.Clear();
        cyan.Clear();
        brightRun.Clear();
        for (int row = 0; row < rim.Length; row++)
        {
            int y = slot.Y - 82 + row;
            int run = 0;
            for (int x = slot.X - 44; x <= slot.X + 31; x += 2)
            {
                var pixel = image.At<Vec4b>(y, x);
                if (White(pixel)) rim[row]++;
                run = WeekendVision.Maximum(pixel) >= 180 ? run + 1 : 0;
                if (run > brightRun[row]) brightRun[row] = run;
                if (pixel.Item2 >= 165 && pixel.Item1 >= 115 &&
                    pixel.Item2 - pixel.Item0 >= 50 && pixel.Item1 - pixel.Item0 >= 42) cyan[row]++;
            }
        }
        for (int row = 0; row + 9 < rim.Length; row++)
        {
            if (rim[row] < 18) continue;
            for (int height = 5; height <= 9; height++)
            {
                if (rim[row + height] < 17) continue;
                int bands = 0;
                for (int i = row + 1; i < row + height; i++)
                    if (cyan[i] >= 8) bands++;
                if (bands >= 2) return true;
            }
        }
        // Several horizontally continuous rows bracketed by a sharp drop identify
        // the compact timer without requiring any specific hue or glow color.
        for (int start = 1; start < brightRun.Length - 4; start++)
        {
            if (brightRun[start - 1] >= 22 || brightRun[start] < 27) continue;
            int end = start;
            while (end < brightRun.Length && brightRun[end] >= 27) end++;
            if (end - start is >= 4 and <= 10 && end < brightRun.Length &&
                brightRun[end] < 24) return true;
        }
        return false;

        static bool White(Vec4b pixel) => WeekendVision.Minimum(pixel) >= 178 &&
            WeekendVision.Maximum(pixel) - WeekendVision.Minimum(pixel) <= 65;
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
        return !HasCenteredCooldown(image, center);
    }

    internal static bool HasCenteredCooldown(Mat image, ScreenPoint center)
    {
        using var label = image.SubMat(new Rect(center.X - 32, center.Y - 23, 65, 47));
        using var mask = new Mat();
        Cv2.InRange(label, new Scalar(202, 202, 202, 0), Scalar.All(255), mask);
        Cv2.FindContours(mask, out Point[][] strokes, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        foreach (var stroke in strokes)
        {
            var glyph = Cv2.BoundingRect(stroke);
            if (glyph.Y is >= 7 and <= 13 && glyph.Bottom is >= 33 and <= 39 &&
                glyph.Height is >= 21 and <= 30 && glyph.Width is >= 5 and <= 23 &&
                Cv2.ContourArea(stroke) >= 62) return true;
        }
        return false;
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
