using System.Collections.Immutable;

namespace Ninja3Worker;

internal sealed class BattleMovement
{
    private long until;
    private bool slideOnly;

    public bool GroundSkate(FrameStamp frame, TouchLoop touch, bool stayLow = false) =>
        Skate(frame, touch, doubleJump: false, stayLow);
    public bool RaceSkate(FrameStamp frame, TouchLoop touch) => Skate(frame, touch, doubleJump: true);

    private bool Skate(FrameStamp frame, TouchLoop touch, bool doubleJump, bool stayLow = false)
    {
        int cycle = doubleJump ? 480 : 108;
        long now = Qpc.Now;
        if (now < until && slideOnly == stayLow)
            return true;
        if (stayLow && !slideOnly)
            touch.Revoke(frame, 2);
        long expires = frame.CapturedAt + Qpc.Milliseconds(3000);
        var slide = ImmutableArray.CreateBuilder<TouchStep>();
        var jump = ImmutableArray.CreateBuilder<TouchStep>();
        for (int offset = 0; now + Qpc.Milliseconds(offset + cycle) <= expires; offset += cycle)
        {
            if (doubleJump)
            {
                jump.Add(Step(1090, 630, offset, offset + 35));
                jump.Add(Step(1090, 630, offset + 160, offset + 195));
                slide.Add(Step(190, 620, offset + 320, offset + cycle));
                slide.Add(Step(190, 700, offset + 328, offset + cycle));
            }
            else
            {
                slide.Add(Step(190, 620, offset, offset + 40));
                slide.Add(Step(190, 700, offset + 8, offset + 40));
                if (!stayLow) jump.Add(Step(1090, 630, offset + 8, offset + 40));
                slide.Add(Step(190, 620, offset + 60, offset + cycle));
                slide.Add(Step(190, 700, offset + 72, offset + cycle));
            }
        }
        var slidePlan = new TouchPlan(frame, now, expires, 1, true, slide.ToImmutable());
        if (stayLow ? touch.Submit(slidePlan) : touch.SubmitMovement(slidePlan,
            new(frame, now, expires, 2, true, jump.ToImmutable())))
        {
            slideOnly = stayLow;
            until = slide[^1].Release;
            return true;
        }
        return false;

        TouchStep Step(int x, int y, int due, int release) => new(x, y, now + Qpc.Milliseconds(due),
            now + Qpc.Milliseconds(due + 12), now + Qpc.Milliseconds(release), due == 0);
    }

    public void Stop(FrameStamp frame, TouchLoop touch)
    {
        if (until == 0)
            return;
        touch.RevokeMovement(frame);
        until = 0;
        slideOnly = false;
    }
}
