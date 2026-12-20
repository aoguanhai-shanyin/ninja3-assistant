using System.Collections.Immutable;

namespace Ninja3Worker;

internal sealed class BattleMovement
{
    private enum Mode { Ground, SlideOnly, Race, RaceJumps, RacePair }
    private long until, generation;
    private Mode active;
    private ImmutableArray<TouchStep> raceJumps = [];

    public bool GroundSkate(FrameStamp frame, TouchLoop touch, bool stayLow = false) =>
        Skate(frame, touch, stayLow ? Mode.SlideOnly : Mode.Ground);
    public bool RaceSkate(FrameStamp frame, TouchLoop touch) => Skate(frame, touch, Mode.Race);
    public bool RaceJumps(FrameStamp frame, TouchLoop touch) => Skate(frame, touch, Mode.RaceJumps);

    public bool RaceJumpPair(FrameStamp frame, TouchLoop touch) => Skate(frame, touch, Mode.RacePair);

    private bool Skate(FrameStamp frame, TouchLoop touch, Mode mode)
    {
        bool doubleJump = mode is Mode.Race or Mode.RaceJumps or Mode.RacePair;
        bool stayLow = mode == Mode.SlideOnly;
        int cycle = doubleJump ? 480 : 108;
        long now = Qpc.Now;
        bool live = now < until && generation == frame.Generation;
        if (live && active == mode)
            return true;
        if (mode is Mode.RaceJumps or Mode.RacePair)
        {
            if (!touch.Revoke(frame, 1)) return false;
            // Retain both scheduled jumps rather than restarting midway through a pair.
            if (mode == Mode.RaceJumps && live && active == Mode.Race)
            {
                active = mode;
                return true;
            }
        }
        if (stayLow && active != Mode.SlideOnly)
            touch.Revoke(frame, 2);
        // Continuous replacements keep a finger down for swipes. For a new
        // jump, let the old contact lift and leave a frame of separation.
        long start = now;
        if (live && doubleJump && !raceJumps.IsEmpty)
        {
            // A second switch can arrive while the first is still waiting.
            start = Math.Max(start, raceJumps[0].Due);
            foreach (var edge in raceJumps)
            {
                if (edge.Due > now) break;
                start = Math.Max(start, edge.Release + Qpc.Milliseconds(20));
            }
        }
        // A single row uses the normal two jump edges, without renewing
        // the skating cycle on the clear platform that follows.
        long expires = mode == Mode.RacePair ? start + Qpc.Milliseconds(cycle) :
            frame.CapturedAt + Qpc.Milliseconds(3000);
        var slide = ImmutableArray.CreateBuilder<TouchStep>();
        var jump = ImmutableArray.CreateBuilder<TouchStep>();
        for (int offset = 0; start + Qpc.Milliseconds(offset + cycle) <= expires; offset += cycle)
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
        var jumps = jump.ToImmutable();
        bool accepted = mode switch
        {
            Mode.SlideOnly => touch.Submit(new(frame, now, expires, 1, true, slide.ToImmutable())),
            Mode.RaceJumps or Mode.RacePair => touch.Submit(new(frame, now, expires, 2, true, jumps)),
            _ => touch.SubmitMovement(new(frame, now, expires, 1, true, slide.ToImmutable()),
                new(frame, now, expires, 2, true, jumps))
        };
        if (accepted)
        {
            generation = frame.Generation;
            active = mode;
            raceJumps = doubleJump ? jumps : [];
            until = slide[^1].Release;
            return true;
        }
        return false;

        TouchStep Step(int x, int y, int due, int release) => new(x, y, start + Qpc.Milliseconds(due),
            start + Qpc.Milliseconds(due + 12), start + Qpc.Milliseconds(release), due == 0 && start == now);
    }

    public void Stop(FrameStamp frame, TouchLoop touch)
    {
        if (until == 0)
            return;
        touch.RevokeMovement(frame);
        until = 0;
        active = default;
        raceJumps = [];
    }
}
