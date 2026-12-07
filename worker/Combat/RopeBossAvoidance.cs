using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class RopeBossAvoidance(string assets) : IDisposable
{
    private readonly XumiCrow crow = new(assets);
    private readonly XumiGhost ghost = new(assets);
    private long entered, until;

    public bool CanFlipUp(Mat rgba) => crow.CanFlipUp(rgba);

    public bool Update(BountyBattleScreen screen, Mat rgba, TouchLoop touch, Action? interrupt = null)
    {
        var frame = screen.Frame;
        long now = Qpc.Now;
        if (screen.Terrain == BountyTerrain.Boss && entered == 0) entered = frame.CapturedAt;
        if (!screen.OnRope)
        {
            if (until != 0) touch.Revoke(frame, 5);
            until = 0;
            return false;
        }
        if (now < until) return true;
        if (screen.Terrain != BountyTerrain.Boss) return false;
        var battle = new GameScreen(frame, GameScene.Battle);
        var action = crow.Observe(rgba, frame, entered);
        if (action.Kind != XumiCrow.Dodge.None)
        {
            interrupt?.Invoke();
            if (action.Kind == XumiCrow.Dodge.Feather)
            {
                long start = now + Qpc.Milliseconds(8), back = start + Qpc.Milliseconds(action.ReturnDelay);
                long expires = back + Qpc.Milliseconds(65);
                if (expires > frame.CapturedAt + Qpc.Milliseconds(1000) ||
                    !touch.Submit(new(frame, now, expires, 5, false, [Step(1090, start), Step(190, back)]))) return false;
                until = expires;
            }
            else
            {
                ScreenPoint point = action.Kind == XumiCrow.Dodge.FlipDown ? new(190, 630) : new(1090, 630);
                if (!battle.TapAt(point, touch, finger: 5, holdMs: 25)) return false;
                until = now + Qpc.Milliseconds(60);
            }
            crow.Accepted(action);
        }
        else if (ghost.Observe(rgba, frame) is { } flip)
        {
            interrupt?.Invoke();
            if (!battle.TapAt(flip, touch, finger: 5, holdMs: 25)) return false;
            until = now + Qpc.Milliseconds(60);
            ghost.Accepted(frame);
        }
        return now < until;

        static TouchStep Step(int x, long due) =>
            new(x, 630, due, due + Qpc.Milliseconds(40), due + Qpc.Milliseconds(65), false, 25);
    }

    public void Reset()
    {
        crow.Reset();
        ghost.Reset();
        entered = until = 0;
    }

    public void Dispose() { crow.Dispose(); ghost.Dispose(); }
}
