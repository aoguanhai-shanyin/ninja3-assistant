using System.Collections.Immutable;
using OpenCvSharp;

namespace Ninja3Worker;

// Shared actions for the dungeon HUD. Joining, settlement and relay are owned by each activity.
internal sealed class AbyssDungeonCombat : IDisposable
{
    private readonly AbyssCoinRoute coinRoute = new();
    private AbyssCoinObstacle priorCoinObstacle;
    private long castAt, weaponsAt, jumpAt;

    public void Update(AbyssScreen screen, Mat rgba, TouchLoop touch, long now, bool coinDungeon)
    {
        ScreenPoint? spell = screen.Ninjutsu ?? (now - castAt >= Qpc.Milliseconds(850) ? screen.VisibleNinjutsu : null);
        if (spell is { } skill && now - castAt >= Qpc.Milliseconds(320) && screen.Tap(skill, touch, holdMs: 20))
            castAt = now;
        if (screen.Weapons is { Length: > 0 } weapons && now - weaponsAt >= Qpc.Milliseconds(320) && UseWeapons(weapons))
            weaponsAt = now;
        if (now - jumpAt >= Qpc.Milliseconds(650))
        {
            bool jump = screen.Jump;
            if (coinDungeon)
            {
                AbyssCoinObstacle obstacle = coinRoute.FindObstacle(rgba);
                jump |= (obstacle != AbyssCoinObstacle.None && obstacle == priorCoinObstacle) || coinRoute.HasJumpArc(rgba);
                priorCoinObstacle = obstacle;
            }
            if (jump && screen.Tap(new(1085, 625), touch, finger: 5, holdMs: 25))
            {
                jumpAt = now;
                ResetObstacle();
            }
        }

        bool UseWeapons(ScreenPoint[] weapons)
        {
            long expires = screen.Frame.CapturedAt + Qpc.Milliseconds(200);
            var steps = ImmutableArray.CreateBuilder<TouchStep>(weapons.Length);
            for (int i = 0; i < weapons.Length; i++)
            {
                long due = now + Qpc.Milliseconds(37 * i);
                long release = due + Qpc.Milliseconds(32);
                if (release > expires) break;
                var weapon = weapons[i];
                steps.Add(new(weapon.X, weapon.Y, due, due + Qpc.Milliseconds(12), release, i == 0, 20));
            }
            return steps.Count > 0 && touch.Submit(new(screen.Frame, now, expires, 4, false, steps.ToImmutable()));
        }
    }

    public void ResetTimers() => castAt = weaponsAt = jumpAt = 0;

    public void ResetObstacle() => priorCoinObstacle = AbyssCoinObstacle.None;

    public void Dispose() => coinRoute.Dispose();
}
