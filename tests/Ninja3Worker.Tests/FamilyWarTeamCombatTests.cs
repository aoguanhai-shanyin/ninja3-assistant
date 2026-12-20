using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class FamilyWarTeamCombatTests
{
    private static readonly ScreenPoint Weapon = new(380, 628), Card = new(522, 668), Link = new(634, 668);

    [Fact]
    public async Task OnlyTeamDungeonUsesReadyWeaponAndLowerActionsWithoutBoss()
    {
        using var rgba = Hud();
        Rim(rgba, Weapon, 50);
        Rim(rgba, Card, 43);
        Rim(rgba, Link, 43);
        Assert.Empty(await Replay(rgba, team: false));
        Assert.Equal(new[] { Weapon, Card, Link }, await Replay(rgba, team: true));
    }

    [Fact]
    public async Task ARowChangeDoesNotCastCooldownDisabledOrUnlitSlots()
    {
        using var ready = Hud();
        Rim(ready, new(522, 618), 43);
        using var cooling = Hud();
        Rim(cooling, Card, 43);
        Cv2.Rectangle(cooling, new Rect(Card.X - 4, Card.Y - 12, 9, 25), Scalar.All(255), -1);
        Assert.True(HayabusaWeapons.HasCenteredCooldown(cooling, Card));
        Rim(cooling, Weapon, 50);
        Cv2.Line(cooling, new Point(353, 655), new Point(407, 601), Scalar.All(255), 5);
        Assert.True(TeamBattleHud.DisabledWeapon(cooling, Weapon));
        Rim(cooling, new(522, 568), 43);
        Assert.Empty(await Replay(cooling, team: true, initial: ready));
    }

    [Fact]
    public async Task StandardRowRemainsAvailableWithNoLowerReadyRim()
    {
        using var rgba = Hud();
        ScreenPoint point = new(634, 618);
        Rim(rgba, point, 43);
        Assert.Equal(point, Assert.Single(await Replay(rgba, team: true)));
        Assert.Equal(point, Assert.Single(await Replay(rgba, team: false)));
    }

    [WarBattleReplay]
    public async Task BatsOnTheRopeHaveOneReadyWeaponAndTwoLitActions()
    {
        using var image = Cv2.ImRead(Frame()!);
        using var rgba = image.CvtColor(ColorConversionCodes.BGR2RGBA);
        Assert.False(TeamBattleHud.HasBossBar(rgba));
        Assert.False(BattleCardBelt.AbyssExpanded(rgba));
        Assert.Equal(new[] { Weapon, Card, Link }, await Replay(rgba, team: true));
        Assert.Empty(await Replay(rgba, team: false));
    }

    private static Mat Hud() => new(720, 1280, MatType.CV_8UC4, new Scalar(14, 14, 14, 255));

    private static void Rim(Mat rgba, ScreenPoint p, int radius) =>
        Cv2.Circle(rgba, new Point(p.X, p.Y), radius, Scalar.All(245), 5);

    private static async Task<ScreenPoint[]> Replay(Mat rgba, bool team, Mat? initial = null)
    {
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        using var combat = new AbyssDungeonCombat(familyWarTeam: team);
        await touch.Initialized;
        for (int i = 1; i <= 12; i++)
        {
            Assert.True(touch.TryStamp(i, out var frame));
            combat.Update(new(frame, AbyssPhase.Battle), i == 1 && initial is not null ? initial : rgba,
                touch, frame.CapturedAt, coinDungeon: false);
            await Task.Delay(30);
        }
        await touch.Pause();
        return device.Presses.ToArray();
    }

    private static string? Frame()
    {
        for (DirectoryInfo? root = new(AppContext.BaseDirectory); root is not null; root = root.Parent)
        {
            string file = Path.Combine(root.FullName, "tests/fixtures/evidence/2026-12-19/family-war-152/204714-773.png");
            if (File.Exists(file)) return file;
        }
        return null;
    }

    private sealed class WarBattleReplayAttribute : FactAttribute
    {
        public WarBattleReplayAttribute()
        {
            if (Frame() is null) Skip = "缺少本地家族战消灭蝙蝠实拍帧。";
        }
    }
}
