using OpenCvSharp;

namespace Ninja3Worker;

// Shared actions for the dungeon HUD. Joining, settlement and relay are owned by each activity.
internal sealed class AbyssDungeonCombat(string? assets = null, bool familyWarTeam = false, bool preparation = false) : IDisposable
{
    private readonly AbyssCoinRoute coinRoute = new();
    private AbyssCoinObstacle priorCoinObstacle;
    private RaceAvoidance? course;
    private long courseAt, nextDodgeReport;
    private readonly bool teamDungeon = familyWarTeam;
    private readonly bool preparationDungeon = preparation;
    // Preparation tracks and team dungeons have targets without a boss bar. The
    // family-war field still waits for the bar before spending either weapon.
    private readonly BattleKernel kernel = new(assets, NinjutsuMode.Abyss, requireBossBar: !familyWarTeam && !preparation);
    private readonly DungeonChargeCards cards = new();
    private long jumpAt;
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
        if (screen.Phase != AbyssPhase.Battle) return;
        var game = new GameScreen(screen.Frame, GameScene.Battle);
        kernel.Ninjutsu.ObserveCharacter(rgba, now);
        var ready = kernel.Ninjutsu.ReadPrimary(rgba, screen.Ninjutsu, knownLower: screen.Ninjutsu is { Y: > 350 },
            includePortrait: false);
        kernel.UpdateNinjutsu(game, touch, ready, screen.FollowUpNinjutsu, rgba);
        bool expandedCards = BattleCardBelt.AbyssExpanded(rgba);
        bool castCard = expandedCards && cards.TryCast(game, rgba, touch);
        // Team dungeons have no boss bar. Picking up an item shifts the action row
        // down without showing the arrows of the separate six-card belt.
        int? innerY = expandedCards ? null : 618;
        if (teamDungeon && !expandedCards && (HayabusaWeapons.HasReadySmallSlot(rgba, new(522, 668)) ||
            HayabusaWeapons.HasReadySmallSlot(rgba, new(634, 668))))
            innerY = 668;
        kernel.TryWeapon(game, touch, rgba, innerY, hold: 20, suppressed: castCard,
            confirmCooldown: teamDungeon || preparationDungeon);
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
        jumpAt = 0;
        kernel.Ninjutsu.Reset();
        kernel.ResetWeaponState();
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
        kernel.Dispose();
        course?.Dispose();
        coinRoute.Dispose();
    }
}
