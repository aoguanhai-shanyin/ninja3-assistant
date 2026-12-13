using System.Numerics;
using OpenCvSharp;

namespace Ninja3Worker;

internal static class BattleCardBelt
{
    internal static bool AbyssExpanded(Mat rgba)
    {
        // The two small arrows above the expanded card belt sit at the same spot on ground and rope.
        return Bright(820, 477) && Bright(806, 481) && Bright(828, 481) &&
            Bright(802, 489) && Bright(824, 489) && Bright(810, 494) &&
            !Bright(807, 476) && !Bright(824, 494) && !Bright(815, 485);

        bool Bright(int x, int y) => WeekendVision.Minimum(rgba.At<Vec4b>(y, x)) >= 190;
    }

    internal static ulong? ReadCharge(Mat frame, ScreenPoint point)
    {
        // A usable card shows a black charge badge below and right of the card.
        // A cooldown digit is centered in the card. It has no such badge.
        var (x, y) = point;
        int bx = x + 34, by = y + 34;
        int border = 0;
        foreach (var (dx, dy) in BadgeBorder)
            if (WeekendVision.Maximum(frame.At<Vec4b>(by + dy, bx + dx)) < 75) border++;
        if (border >= 6 && WeekendVision.Share(frame, new(x - 22, y - 25, 44, 38),
                static p => WeekendVision.Maximum(p) >= 110 && WeekendVision.Maximum(p) - WeekendVision.Minimum(p) >= 45,
                step: 3) >= .17)
        {
            ulong glyph = 0;
            for (int i = 0; i < 64; i++)
                if (WeekendVision.Minimum(frame.At<Vec4b>(by + i / 8 * 2 - 8, bx + i % 8 * 2 - 8)) >= 182)
                    glyph |= 1UL << i;
            if (BitOperations.PopCount(glyph) is >= 4 and <= 37) return glyph;
        }
        return null;
    }

    private static readonly (int X, int Y)[] BadgeBorder =
        [(-12, 0), (12, 0), (0, -12), (0, 12), (-8, -8), (8, -8), (-8, 8), (8, 8)];

}

internal sealed class DungeonChargeCards
{
    private static readonly ScreenPoint[] Slots = [new(522, 568), new(634, 568), new(746, 568),
        new(522, 668), new(634, 668), new(746, 668)];
    private readonly ulong?[] seen = new ulong?[Slots.Length];
    private readonly ulong?[] spent = new ulong?[Slots.Length];
    private readonly long[] missingSince = new long[Slots.Length];
    private (int Slot, ulong Badge, long At, Task<bool> Pressed)? pending;
    private long lastFrame, nextCast;

    // Cards share the weapon touch. A confirmed card consumes only its own frame,
    // leaving weapons and coordination available on subsequent frames.
    internal bool TryCast(GameScreen screen, Mat rgba, TouchLoop touch)
    {
        long now = screen.Frame.CapturedAt;
        Span<ulong?> ready = stackalloc ulong?[Slots.Length];
        for (int i = 0; i < Slots.Length; i++)
        {
            ready[i] = BattleCardBelt.ReadCharge(rgba, Slots[i]);
            if (ready[i] is not null) missingSince[i] = 0;
            else if (missingSince[i] == 0) missingSince[i] = now;
            else if (now - missingSince[i] >= Qpc.Milliseconds(600)) spent[i] = null;
        }
        if (pending is { } use)
        {
            if (use.Pressed is { IsCompletedSuccessfully: true, Result: true } &&
                now - use.At >= Qpc.Milliseconds(130))
            {
                // Only retry an unchanged charge after the slot entered visible cooldown.
                spent[use.Slot] = use.Badge;
                pending = null;
            }
            else if (use.Pressed is { IsCompleted: true } &&
                (!use.Pressed.IsCompletedSuccessfully || !use.Pressed.Result) ||
                now - use.At >= Qpc.Milliseconds(600))
                pending = null;
        }
        bool continuous = lastFrame != 0 && now > lastFrame && now - lastFrame <= Qpc.Milliseconds(350);
        lastFrame = now;
        bool cast = false;
        if (continuous && pending is null && now >= nextCast)
        {
            for (int i = 0; i < Slots.Length; i++)
            {
                if (ready[i] is not { } badge || seen[i] is not { } previous ||
                    BitOperations.PopCount(badge ^ previous) >= 6 ||
                    spent[i] is { } old && BitOperations.PopCount(badge ^ old) < 6) continue;
                if (BattleNinjutsu.Submit(screen, touch, Slots[i], finger: 4, hold: 45) is not { } receipt) break;
                pending = (i, badge, now, receipt);
                nextCast = now + Qpc.Milliseconds(180);
                cast = true;
                break;
            }
        }
        ready.CopyTo(seen);
        return cast;
    }

    internal void Reset()
    {
        pending = null;
        lastFrame = nextCast = 0;
        Array.Clear(seen);
        Array.Clear(spent);
        Array.Clear(missingSince);
    }
}
