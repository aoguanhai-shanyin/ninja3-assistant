using OpenCvSharp;

namespace Ninja3Worker;

// Shared actions for the dungeon HUD. Joining, settlement and relay are owned by each activity.
internal sealed class AbyssDungeonCombat(string? assets = null) : IDisposable
{
    private readonly AbyssCoinRoute coinRoute = new();
    private AbyssCoinObstacle priorCoinObstacle;
    private RaceAvoidance? course;
    private long courseAt, nextDodgeReport;
    private readonly BattleNinjutsu ninjutsu = new(NinjutsuMode.Abyss, assets, assets is null ? null : BloodShadowLayout.ForWorker());
    private readonly HayabusaWeapons weapons = new();
    private readonly DungeonChargeCards cards = new();
    private long weaponsAt, jumpAt;
    internal static readonly ScreenPoint JumpButton = new(1085, 625);
    // Preparation's side-scrolling camera keeps the runner in the left quarter.
    private static readonly ScreenPoint CourseRunner = new(290, 425);
    private static readonly long CourseInterval = Qpc.Milliseconds(70);

    internal string? ObserveCourse(Mat rgba, long capturedAt)
    {
        if (capturedAt < courseAt + CourseInterval)
            return null;
        var avoidance = course ??= new();
        if (courseAt != 0 && capturedAt - courseAt > Qpc.Milliseconds(300))
            avoidance.ForgetTerrainContinuity();
        courseAt = capturedAt;
        return avoidance.Dodge(rgba, [], capturedAt, cameraRunner: CourseRunner) is not null &&
            avoidance.LastDodge is "wall" or "pit" ? avoidance.LastDodge : null;
    }

    public void Update(AbyssScreen screen, Mat rgba, TouchLoop touch, long now, bool coinDungeon, bool useCourseAvoidance = true)
    {
        var game = new GameScreen(screen.Frame, GameScene.Battle);
        ninjutsu.ObserveCharacter(rgba, now);
        var ready = ninjutsu.ReadPrimary(rgba, screen.Ninjutsu, knownLower: screen.Ninjutsu is { Y: > 350 },
            includePortrait: false, requireGold: true);
        ninjutsu.Update(game, touch, ready, screen.FollowUpNinjutsu, rgba);
        bool expandedCards = BattleCardBelt.AbyssExpanded(rgba);
        var readyWeapon = weapons.Observe(rgba, first: null, screen.Frame.CapturedAt, innerY: expandedCards ? null : 618);
        bool castCard = expandedCards && cards.TryCast(game, rgba, touch);
        if (!castCard && readyWeapon is { } weapon &&
            now - weaponsAt >= Qpc.Milliseconds(75) &&
            BattleNinjutsu.Submit(game, touch, weapon, finger: 4, hold: 20) is { } pressed)
        {
            weapons.Accepted(weapon, pressed);
            weaponsAt = now;
        }
        if (useCourseAvoidance && screen.Ground)
        {
            if (now - jumpAt >= Qpc.Milliseconds(370) &&
                ObserveCourse(rgba, screen.Frame.CapturedAt) is not null &&
                touch.Submit(WeekendRace.CreatePitJump(screen.Frame, JumpButton, Qpc.Now)))
            {
                jumpAt = now;
                priorCoinObstacle = AbyssCoinObstacle.None;
                if (now >= nextDodgeReport)
                {
                    nextDodgeReport = now + Qpc.Milliseconds(1500);
                    ProtocolOutput.Publish("status", "深渊备战已识别跑道障碍，提交两段跳。");
                }
            }
        }
        else if (courseAt != 0)
        {
            ResetObstacle();
        }
        if (now - jumpAt >= Qpc.Milliseconds(650))
        {
            bool jump = screen.Jump;
            if (coinDungeon)
            {
                AbyssCoinObstacle obstacle = coinRoute.FindObstacle(rgba);
                jump |= (obstacle != AbyssCoinObstacle.None && obstacle == priorCoinObstacle) || coinRoute.HasJumpArc(rgba);
                priorCoinObstacle = obstacle;
            }
            if (jump && screen.Tap(JumpButton, touch, finger: 5, holdMs: 25))
            {
                jumpAt = now;
                ResetObstacle();
            }
        }

    }

    public void ResetTimers()
    {
        weaponsAt = jumpAt = 0;
        ninjutsu.Reset();
        weapons.Reset();
        cards.Reset();
        ResetObstacle();
    }

    public void ResetObstacle()
    {
        priorCoinObstacle = AbyssCoinObstacle.None;
        courseAt = 0;
        course?.Reset();
    }

    public void Dispose()
    {
        ninjutsu.Dispose();
        course?.Dispose();
        coinRoute.Dispose();
    }
}
