using OpenCvSharp;

namespace Ninja3Worker;

// Local movement evidence only. The matched buttons tell us which side of the
// rope the player is on; the observed line locates the two attack lanes.
internal sealed class WarmSnowRopeDodge
{
    internal const int Finger = 5;
    private long lastFlip;
    internal Threat Submitted { get; private set; }

    internal enum Threat { None, Beam, Projectile }

    internal bool Update(GameScreen screen, TouchLoop touch, Mat rgba, WarmSnowBattleControls controls)
    {
        Submitted = Threat.None;
        long at = screen.Frame.CapturedAt;
        if (lastFlip != 0 && at - lastFlip < Qpc.Milliseconds(360)) return controls.OnRope;
        Threat threat = Read(rgba, controls);
        if (threat == Threat.None) return false;
        ScreenPoint target = controls.BelowRope ? controls.UpButton : controls.DownButton;
        if (!TryFlip(screen, touch, target)) return false;
        Submitted = threat;
        return true;
    }

    // Multiplayer stays above even when an attack is detected there. Only a
    // positively identified up control on the rope can cause a correction.
    internal bool KeepAbove(GameScreen screen, TouchLoop touch, WarmSnowBattleControls controls) =>
        KeepAboveTarget(controls) is { } target &&
        (lastFlip == 0 || screen.Frame.CapturedAt - lastFlip >= Qpc.Milliseconds(360)) &&
        TryFlip(screen, touch, target);

    internal static ScreenPoint? KeepAboveTarget(WarmSnowBattleControls? controls) =>
        controls is { OnRope: true, BelowRope: true } hud ? hud.UpButton : null;

    private bool TryFlip(GameScreen screen, TouchLoop touch, ScreenPoint target)
    {
        if (!screen.TapAt(target, touch, finger: Finger, holdMs: 35)) return false;
        lastFlip = screen.Frame.CapturedAt;
        return true;
    }

    internal static unsafe Threat Read(Mat rgba, WarmSnowBattleControls controls)
    {
        if (!controls.OnRope || rgba.Rows != FrameLoop.Height || rgba.Cols != FrameLoop.Width || rgba.Type() != MatType.CV_8UC4)
            return Threat.None;
        if (HasRedOverlay(rgba)) return Threat.None;
        int rope = 0, best = 24;
        for (int y = 345; y < 500; y += 2)
        {
            var row = (Vec4b*)rgba.Ptr(y);
            int dark = 0;
            for (int x = 480; x < 776; x += 8)
            {
                Vec4b p = row[x];
                if (p.Item0 < 30 && p.Item1 < 30 && p.Item2 < 30) dark++;
            }
            if (dark > best) { best = dark; rope = y; }
        }
        if (rope == 0) return Threat.None;
        Threat above = Lane(rope - 155, rope - 19);
        Threat below = Lane(rope + 14, Math.Min(rope + 145, 565));
        return controls.BelowRope
            ? above == Threat.None ? below : Threat.None
            : below == Threat.None ? above : Threat.None;

        Threat Lane(int top, int bottom)
        {
            int rockets = 0, cores = 0;
            for (int y = top; y < bottom; y += 3)
            {
                var row = (Vec4b*)rgba.Ptr(y);
                int beam = 0;
                for (int x = 265; x <= 658; x += 3)
                {
                    Vec4b p = row[x];
                    int r = p.Item0, g = p.Item1, b = p.Item2;
                    if (r > 218 && g > 155 && r - b > 45 && g - b > 35) beam++;
                    if (x > 510) continue; // Distant projectiles in the other lane do not block an immediate flip.
                    if (r > 205 && r - g > 72 && r - b > 67) rockets++;
                    if (r > 232 && g > 225 && b > 215) cores++;
                }
                if (beam >= 27) return Threat.Beam;
            }
            if (rockets >= 55 && cores >= 32) return Threat.Projectile;
            return Threat.None;
        }
    }

    private static unsafe bool HasRedOverlay(Mat rgba)
    {
        // Boss introductions tint the scene and overlay white WARNING text.
        int tintedRows = 0;
        for (int y = 170; y <= 550; y += 95)
        {
            var row = (Vec4b*)rgba.Ptr(y);
            int red = 0;
            for (int x = 80; x < 1200; x += 10)
            {
                Vec4b p = row[x];
                if (p.Item0 > 85 && p.Item0 > 2 * p.Item1 && 5 * p.Item0 > 8 * p.Item2) red++;
            }
            if (red >= 36 && ++tintedRows >= 2) return true;
        }
        return false;
    }

    internal void Stop(FrameStamp frame, TouchLoop touch)
    {
        if (lastFlip == 0) return;
        touch.Revoke(frame, Finger);
        lastFlip = 0;
    }
}
