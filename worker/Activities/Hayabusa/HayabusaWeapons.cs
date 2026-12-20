using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class HayabusaWeapons(bool readTrainingCountdown = false, bool allowSecondStage = false,
    bool requireBossBar = true, bool verifyWeapons = false)
{
    private const int SwitchDelayMs = 1000;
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
        public bool HadChargeBadge, Cooled;
        public int Retries;
        public long PendingVisualAt;
        public Task<bool>? Pressed;
        public ulong Icon, SubmittedIcon;
        public long RetryAfter, FirstAt, SecondAt;
        public int SecondAttempts, SecondHiddenFrames;
    }

    private readonly Slot[] slots = [new(), new(), new(), new()];
    private long lastObservation;
    internal bool RetryUnspent { get; set; }
    internal bool MultiplayerRace { get; set; }
    private bool VerifyWeapons => verifyWeapons || MultiplayerRace;
    internal ScreenPoint? RetryOffer { get; private set; }
    internal int RetryNumber => VerifyWeapons && RetryOffer is { } point &&
        (point == First || point == Fourth) ? slots[point == First ? 0 : 3].Retries + 1 : 0;
    internal int RaceRetryNumber => MultiplayerRace ? RetryNumber : 0;

    // The upper 49 bits describe the inner glyph. A bare white ring, a flash
    // or a charge badge alone must never sustain retries across lost frames.
    private static bool HasGlyph(Slot slot) => BitOperations.PopCount(slot.SubmittedIcon >> 15) is >= 5 and <= 44;
    private static bool CanRecheck(Slot slot) => !slot.HadChargeBadge && !slot.Cooled &&
        (slot.SecondAt == 0 || slot.PendingSecond) && !slot.ConfirmedSecond && HasGlyph(slot);
    internal ScreenPoint? SecondStageOffer { get; private set; }
    internal ScreenPoint? CooldownConfirmed { get; private set; }

    public ScreenPoint? Observe(Mat pixels, ScreenPoint? first, long now, bool outerSlotsOnly = false) =>
        Observe(pixels, first, now, innerY: outerSlotsOnly ? null : Second.Y);

    public ScreenPoint? Observe(Mat pixels, ScreenPoint? first, long now, int? innerY, bool confirmCooldown = false,
        bool singleReadyFrame = false)
    {
        bool ordered = lastObservation > 0 && now > lastObservation;
        bool freshPair = ordered && now - lastObservation <= Qpc.Milliseconds(350);
        bool continuous = freshPair || ordered && singleReadyFrame;
        lastObservation = now;
        ScreenPoint? next = null;
        bool? bossBar = null;
        RetryOffer = SecondStageOffer = CooldownConfirmed = null;
        for (int index = 0; index < slots.Length; index++)
        {
            Slot slot = slots[index];
            bool weapon = index is 0 or 3;
            bool verify = weapon && VerifyWeapons;
            if (!continuous)
            {
                slot.ReadyFrames = 0;
                slot.MissingSince = 0;
            }
            // Snow can start on one ready frame. Rechecking a delivered press
            // by its rim alone still needs two new samples after a HUD gap.
            else if (verify && !freshPair && slot.Used && !(index == 0 && first.HasValue))
                slot.ReadyFrames = 0;
            if (slot.Pressed is { IsCompleted: true } pressed)
            {
                bool accepted = pressed.IsCompletedSuccessfully && pressed.Result;
                if ((confirmCooldown || verify) && accepted)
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
                    else if (verify)
                        slot.RetryAfter = 0;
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
            if (allowSecondStage && weapon)
            {
                var point = index == 0 ? First : Fourth;
                slot.SawSecondCue = (slot.Ready.HasValue || slot.ConfirmedFirst) && HasSecondStageCue(pixels, point);
                if (!slot.SawSecondCue) slot.BlockOldSecondCue = false;
            }
            if (allowSecondStage && weapon && slot.ConfirmedFirst && !slot.ConfirmedSecond &&
                slot.Pressed is null)
            {
                var point = index == 0 ? First : Fourth;
                if (slot.SawSecondCue && !slot.BlockOldSecondCue)
                {
                    slot.Ready = point;
                    // The cue can flash before the second press is admissible.
                    // Suspend the first-stage retry until the cue disappears.
                    // Only a delivered second press retires it permanently.
                    if (!verify || !CanRecheck(slot)) slot.RetryAfter = 0;
                    slot.SecondHiddenFrames = 0;
                    if (slot.SecondAttempts < 4 && now - slot.FirstAt >= Qpc.Milliseconds(650) &&
                        (slot.SecondAt == 0 || now - slot.SecondAt >= Qpc.Milliseconds(500)) && MayCast(index))
                        SecondStageOffer ??= point;
                }
                else if (slot.SecondAt != 0 && !slot.Ready.HasValue &&
                    now - slot.SecondAt >= Qpc.Milliseconds(120) && ++slot.SecondHiddenFrames >= 2)
                    slot.ConfirmedSecond = true;
            }
            if ((confirmCooldown || verify) && slot.PendingVisualAt > 0)
            {
                ScreenPoint? center = index switch
                {
                    0 => First,
                    3 => Fourth,
                    1 or 2 when innerY is { } y => new(index == 1 ? Second.X : Third.X, y),
                    _ => null
                };
                if (center is { } point && now - slot.PendingVisualAt <= Qpc.Milliseconds(2000) &&
                    !slot.Ready.HasValue && Cooling(point))
                {
                    CooldownConfirmed ??= point;
                    slot.PendingVisualAt = 0;
                    if (verify)
                    {
                        slot.Cooled = true;
                        slot.RetryAfter = 0;
                    }
                }
                else if (now - slot.PendingVisualAt > Qpc.Milliseconds(2000))
                    slot.PendingVisualAt = 0;
            }
            if (slot.Ready.HasValue)
            {
                slot.MissingSince = 0;
                slot.ReadyFrames = Math.Min(2, slot.ReadyFrames + 1);
                if (verify || RetryUnspent)
                {
                    ulong previousIcon = slot.Icon;
                    slot.Icon = ReadIcon(pixels, slot.Ready.Value);
                    if (verify && slot.ConfirmedFirst && slot.SawSecondCue)
                        slot.ReadyFrames = 0;
                    // A genuine cooldown might only have been observed on one
                    // frame before a blind interval. The next use is a new cast.
                    if (verify && slot.Cooled && !slot.SawSecondCue &&
                        now - Math.Max(slot.FirstAt, slot.SecondAt) >= Qpc.Milliseconds(SwitchDelayMs))
                    {
                        slot.Used = slot.ConfirmedFirst = slot.ConfirmedSecond = slot.Cooled = false;
                        slot.Retries = 0;
                    }
                    if (verify && !slot.Used)
                    {
                        // A white rim can precede the end of the switch shade or ready pulse.
                        // Count the latest frame as the first stable sample when the icon moves.
                        if (MultiplayerRace && slot.ReadyFrames == 2 && BitOperations.PopCount(previousIcon ^ slot.Icon) > 2)
                            slot.ReadyFrames = 1;
                        slot.HadChargeBadge = pixels.Type() != MatType.CV_8UC4 ||
                            HasChargeBadge(pixels.AsRows<Vec4b>(), slot.Ready.Value);
                    }
                    // A brief HUD gap invalidates the samples, not an unconfirmed
                    // weapon. SameWeapon requires fresh, stable evidence again.
                    if (!(verify && CanRecheck(slot)) && (!continuous ||
                        !weapon && slot.Icon != slot.SubmittedIcon ||
                        now - slot.RetryAfter > Qpc.Milliseconds(verify ? 2000 : 1000)))
                        slot.RetryAfter = 0;
                    if (slot.RetryAfter != 0 && now >= slot.RetryAfter && slot.Pressed is null &&
                        !slot.SawSecondCue && MayCast(index) &&
                        (verify ? SameWeapon(slot, previousIcon) : slot.Icon == slot.SubmittedIcon))
                        RetryOffer ??= slot.Ready;
                }
                if (!slot.Used && (singleReadyFrame || index == 0 && first.HasValue || slot.ReadyFrames == 2) &&
                    MayCast(index)) next ??= slot.Ready;
            }
            else
            {
                if (!verify || !CanRecheck(slot)) slot.RetryAfter = 0;
                slot.ReadyFrames = 0;
                if (slot.MissingSince == 0) slot.MissingSince = now;
                else if (now - slot.MissingSince >= Qpc.Milliseconds(1000))
                {
                    slot.Used = slot.ConfirmedFirst = slot.ConfirmedSecond = slot.Cooled = false;
                    slot.RetryAfter = slot.Retries = 0;
                }
            }
        }
        if (next.HasValue || SecondStageOffer.HasValue) RetryOffer = null;
        return SecondStageOffer ?? next ?? RetryOffer;

        // The white readiness pulse and weapon switch shade change a few icon
        // samples. Wait for two matching frames and never guess across charges.
        bool SameWeapon(Slot slot, ulong previousIcon)
        {
            // The white pulse can change a few samples in the lower-right
            // badge area. The central 7x7 glyph must still agree on both frames.
            ulong change = slot.Icon ^ previousIcon;
            if (!slot.ConfirmedFirst || slot.SecondAt != 0 || slot.ReadyFrames != 2 ||
                (change >> 15) != 0 || BitOperations.PopCount(change) > 3 ||
                slot.HadChargeBadge || slot.Ready is not { } point || pixels.Type() != MatType.CV_8UC4 ||
                HasChargeBadge(pixels.AsRows<Vec4b>(), point)) return false;

            ulong delta = slot.Icon ^ slot.SubmittedIcon;
            if (BitOperations.PopCount(delta) <= 8) return true;

            // As the switch shade clears, glyph samples only brighten. The
            // white pulse can simultaneously fade at the three badge samples
            // outside radius 38 in ReadIcon's 3x5 grid. Keep the normal one-bit
            // allowance elsewhere and never expand the glyph budget.
            const ulong badge = (1UL << 15) - 1;
            const ulong rim = 0b00000_00001_00011;
            ulong badgeChange = delta & badge;
            if ((slot.SubmittedIcon & ~slot.Icon & ~badge) == 0 &&
                BitOperations.PopCount(delta & ~badge) <= 8 &&
                (BitOperations.PopCount(badgeChange) == 1 ||
                    (badgeChange & ~rim) == 0 && (badgeChange & slot.Icon) == 0))
                return true;

            // Two frames of the initial enlarged pulse may have been identical.
            // Sample the settled glyph at the corresponding scale, keeping the
            // badge samples at their original coordinates.
            return BitOperations.PopCount(ReadIcon(pixels, point, step: 7) ^ slot.SubmittedIcon) <= 8;
        }

        bool MayCast(int index)
        {
            // Only the outer buttons share a weapon lockout. Keep observing both
            // slots during it so the current weapon can still offer its next stage.
            if (index is 1 or 2) return true;
            var other = slots[3 - index];
            if (other.Used && now - Math.Max(other.FirstAt, other.SecondAt) < Qpc.Milliseconds(SwitchDelayMs))
                return false;
            return !requireBossBar || (bossBar ??= TeamBattleHud.HasBossBar(pixels));
        }

        ScreenPoint? ReadyAt(ScreenPoint center, bool large)
        {
            bool ready = readTrainingCountdown ? TrainingSlotReady(pixels, center, large) :
                HasReadyRim(pixels, center, large ? LargeRim : SmallRim);
            // A combat flash can light the outer rim while the actual button
            // still displays its own cooldown number.
            if (ready && (confirmCooldown || large && VerifyWeapons) && Cooling(center)) return null;
            return ready && (!large || pixels.Channels() != 4 ||
                !TeamBattleHud.DisabledWeapon(pixels, center)) ? center : null;
        }

        bool Cooling(ScreenPoint point) => HasCenteredCooldown(pixels, point) ||
            MultiplayerRace && HasRaceCooldown(pixels, point);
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
                bool verify = VerifyWeapons && (point == First || point == Fourth);
                bool retry = verify && RetryOffer == point;
                slot.Retries = retry ? slot.Retries + 1 : 0;
                slot.Cooled = false;
                slot.SubmittedIcon = slot.Icon;
                // The SDK receipt proves delivery only. Back off while this
                // uncharged weapon is still visibly ready, checking the HUD
                // again before each attempt. Never queue a future press.
                if (verify)
                {
                    int delay = slot.Retries switch { 0 => 1000, 1 => 2000, _ => 4000 };
                    // Keep the explicit one-shot option and the race's original
                    // first retry. Other fights need an identifiable weapon even then.
                    bool eligible = retry ? CanRecheck(slot) : MultiplayerRace || RetryUnspent || HasGlyph(slot);
                    slot.RetryAfter = pressed is not null && eligible && !slot.HadChargeBadge
                        ? lastObservation + Qpc.Milliseconds(delay) : 0;
                }
                else
                    slot.RetryAfter = RetryUnspent && !slot.Used ? lastObservation + Qpc.Milliseconds(1000) : 0;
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
            slot.SawSecondCue = slot.BlockOldSecondCue = slot.HadChargeBadge = slot.Cooled = false;
            slot.Retries = 0;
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
        var rows = image.AsRows<Vec4b>();
        if (!HasChargeBadge(rows, slot)) return false;

        // The timer moves vertically as the icon pulses after the first cast.
        // Verify its short white outline and cyan interior together in the slot ROI.
        Span<int> rim = stackalloc int[33];
        Span<int> cyan = stackalloc int[33];
        Span<int> brightRun = stackalloc int[33];
        for (int row = 0; row < rim.Length; row++)
        {
            var line = rows[slot.Y - 82 + row].Slice(slot.X - 44, 80);
            (rim[row], cyan[row], brightRun[row]) = TimerRow(line);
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
    }

    private static bool HasChargeBadge(MatRowAccessor<Vec4b> rows, ScreenPoint slot)
    {
        int white = 0;
        for (int y = slot.Y + 22; y < slot.Y + 45; y++)
        {
            // The white glyph spans 12 pixels, only four lanes of the second vector.
            var line = MemoryMarshal.Cast<Vec4b, uint>(rows[y].Slice(slot.X + 25, 16));
            white += BitOperations.PopCount(Classify(Vector256.Create<uint>(line)).White);
            white += BitOperations.PopCount(Classify(Vector256.Create<uint>(line[8..])).White & 0x0fu);
        }
        if (white / (12d * 23) is < .12 or > .53) return false;
        int dark = 0;
        for (int y = slot.Y + 19; y < slot.Y + 48; y++)
        {
            var line = MemoryMarshal.AsBytes(rows[y].Slice(slot.X + 21, 24));
            for (int x = 0; x < line.Length; x += Vector256<byte>.Count)
            {
                var low = Vector256.LessThan(Vector256.Create<byte>(line[x..]), Vector256.Create((byte)75));
                var rgb = Vector256.Create(0x00ffffffu);
                dark += BitOperations.PopCount(Vector256.Equals(low.AsUInt32() & rgb, rgb).ExtractMostSignificantBits());
            }
        }
        return dark >= 24 * 29 / 2;
    }

    // One bit per RGBA pixel. Inlining also lets the badge skip the two timer-only masks.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (uint White, uint Cyan, uint Lit) Classify(Vector256<uint> pixels)
    {
        var mask = Vector256.Create(255u);
        var r = pixels & mask;
        var g = (pixels >> 8) & mask;
        var b = (pixels >> 16) & mask;
        var low = Vector256.Min(r, Vector256.Min(g, b));
        var high = Vector256.Max(r, Vector256.Max(g, b));
        var pale = Vector256.GreaterThanOrEqual(low, Vector256.Create(178u)) &
            Vector256.LessThanOrEqual(high - low, Vector256.Create(65u));
        var blue = Vector256.GreaterThanOrEqual(b, Vector256.Max(Vector256.Create(165u), r + Vector256.Create(50u))) &
            Vector256.GreaterThanOrEqual(g, Vector256.Max(Vector256.Create(115u), r + Vector256.Create(42u)));
        var lit = Vector256.GreaterThanOrEqual(high, Vector256.Create(180u));
        return (pale.ExtractMostSignificantBits(), blue.ExtractMostSignificantBits(), lit.ExtractMostSignificantBits());
    }

    private static (int White, int Cyan, int BrightRun) TimerRow(Span<Vec4b> line)
    {
        // Narrow each pair of RGBA pixels to its first pixel, preserving the
        // original stride of two. Only the first 38 samples belong to the timer.
        var pairs = MemoryMarshal.Cast<Vec4b, ulong>(line);
        ulong bright = 0;
        int whiteCount = 0, cyanCount = 0;
        for (int i = 0; i < 40; i += 8)
        {
            var pixels = Vector256.Narrow(Vector256.Create<ulong>(pairs[i..]), Vector256.Create<ulong>(pairs[(i + 4)..]));
            var (white, cyan, lit) = Classify(pixels);
            uint valid = i == 32 ? 0x3fu : 0xffu;
            whiteCount += BitOperations.PopCount(white & valid);
            cyanCount += BitOperations.PopCount(cyan & valid);
            bright |= (ulong)(lit & valid) << i;
        }
        // Each intersection shortens every contiguous run by one.
        int run = 0;
        while (bright != 0)
        {
            bright &= bright >> 1;
            run++;
        }
        return (whiteCount, cyanCount, run);
    }

    // Include the charge badge: spending one charge may leave the main button ready.
    private static unsafe ulong ReadIcon(Mat image, ScreenPoint center, int step = 8)
    {
        ulong bits = 0;
        int channels = image.Channels(), stride = checked((int)image.Step());
        byte* origin = (byte*)image.Ptr(center.Y) + center.X * channels;
        for (int y = -3; y <= 3; y++)
            for (int x = -3; x <= 3; x++) Sample(x * step, y * step);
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
        var bounds = new Rect(center.X - 32, center.Y - 23, 65, 47);
        // A contour starting at or above row 13 and ending at or below
        // row 32 must have ink on every intervening row, even for a hollow zero.
        if (image.Type() == MatType.CV_8UC4)
        {
            var rows = image.AsRows<Vec4b>();
            for (int y = 13; y <= 32; y++)
            {
                bool ink = false;
                foreach (var pixel in rows[bounds.Y + y].Slice(bounds.X, bounds.Width))
                    if (pixel is { Item0: >= 202, Item1: >= 202, Item2: >= 202 }) { ink = true; break; }
                if (!ink) return false;
            }
        }
        using var label = image.SubMat(bounds);
        using var mask = new Mat();
        Cv2.InRange(label, new Scalar(202, 202, 202, 0), Scalar.All(255), mask);
        Cv2.FindContours(mask, out Point[][] strokes, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        foreach (var stroke in strokes)
        {
            if (stroke.Length < 3) continue;
            var glyph = Cv2.BoundingRect(stroke);
            if (glyph.Y is >= 7 and <= 13 && glyph.Bottom is >= 33 and <= 39 &&
                glyph.Height is >= 21 and <= 30 && glyph.Width is >= 5 and <= 23 &&
                Cv2.ContourArea(stroke) >= 62) return true;
        }
        return false;
    }

    // Multiplayer races paint the two weapon countdowns in green, including
    // while the separate white utility timers are counting down between them.
    internal static bool HasRaceCooldown(Mat image, ScreenPoint center)
    {
        using var label = image.SubMat(new Rect(center.X - 32, center.Y - 23, 65, 47));
        using var mask = new Mat();
        Cv2.InRange(label, new Scalar(0, 200, 0, 0), new Scalar(80, 255, 80, 255), mask);
        Cv2.FindContours(mask, out Point[][] strokes, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        foreach (var stroke in strokes)
        {
            var glyph = Cv2.BoundingRect(stroke);
            if (glyph.Y is >= 8 and <= 12 && glyph.Bottom is >= 34 and <= 38 &&
                glyph.Height is >= 24 and <= 29 && glyph.Width is >= 8 and <= 22 &&
                Cv2.ContourArea(stroke) >= 80) return true;
        }
        return false;
    }

    private static unsafe bool HasSlotOutline(Mat image, ScreenPoint center, Point[][] rays)
    {
        int stride = checked((int)image.Step()), channels = image.Channels();
        byte* origin = (byte*)image.Ptr(center.Y) + center.X * channels;
        int edges = 0, misses = 0;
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
            if (rim < 75 && adjacent - rim > 48)
            {
                if (++edges >= 25) return true;
            }
            else if (++misses > rays.Length - 25) return false;
        }
        return edges >= 25;
    }

    // Each usable slot shows a pale ring with a dark inner border. The
    // cooldown number inside the icon can be white too. Only sample the annulus.
    private static unsafe bool HasReadyRim(Mat image, ScreenPoint center, Point[][] rays)
    {
        int stride = checked((int)image.Step()), channels = image.Channels();
        byte* origin = (byte*)image.Ptr(center.Y) + center.X * channels;
        int lit = 0, misses = 0;
        foreach (Point[] ray in rays)
        {
            // A ray needs one neutral, bright outer pixel and one inner
            // pixel at least 45 levels darker. Most cold slots have no rim.
            int bright = 0;
            for (int i = 3; i < ray.Length; i++)
            {
                byte* pixel = origin + ray[i].Y * stride + ray[i].X * channels;
                if (pixel[0] < 185 || pixel[1] < 185 || pixel[2] < 185) continue;
                int low = Math.Min(pixel[0], Math.Min(pixel[1], pixel[2]));
                if (Math.Max(pixel[0], Math.Max(pixel[1], pixel[2])) - low <= 55)
                    bright = Math.Max(bright, low);
            }
            bool ready = false;
            for (int i = 0; bright != 0 && i < 3; i++)
            {
                byte* pixel = origin + ray[i].Y * stride + ray[i].X * channels;
                if (Math.Max(pixel[0], Math.Max(pixel[1], pixel[2])) <= bright - 45)
                {
                    ready = true;
                    break;
                }
            }
            if (ready)
            {
                if (++lit >= 25) return true;
            }
            else if (++misses > rays.Length - 25) return false;
        }
        return lit >= 25;
    }
}
