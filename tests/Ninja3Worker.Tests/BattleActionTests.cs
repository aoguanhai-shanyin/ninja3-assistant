using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class BattleActionTests
{
    private static readonly ScreenPoint Main = new(380, 628), Formation = new(745, 630);

    private static Mat BossFrame()
    {
        var hud = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        Cv2.Rectangle(hud, new Rect(450, 67, 350, 12), new Scalar(245, 18, 12, 255), -1);
        return hud;
    }

    [Fact]
    public async Task FreshSceneSkillBeatsAnUnspentRetry()
    {
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        using var kernel = new BattleKernel(null);
        using var hud = BossFrame();
        await touch.Initialized;
        kernel.Weapons.RetryUnspent = true;
        long start = Qpc.Now - Qpc.Milliseconds(1100);
        Assert.Equal(Main, kernel.Weapons.Observe(hud, Main, start, innerY: null, singleReadyFrame: true));
        kernel.Weapons.Accepted(Main, Task.FromResult(true));
        Assert.True(kernel.TryWeapon(Stamp(touch, 1), touch, hud, null, first: Main, singleReadyFrame: true,
            sceneSkill: Formation));
        Assert.Equal(Main, kernel.Weapons.RetryOffer);
        Assert.True(device.Entered.Wait(1000));
        Assert.Equal(Formation, Assert.Single(device.Presses));
    }

    [Fact]
    public async Task IncreasingSequenceCannotReviveAPictureCapturedBeforeStop()
    {
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        using var battle = new BountyBattle();
        await touch.Initialized;
        var stop = Stamp(touch, 1).Frame;
        battle.Update(new(stop, BountyTerrain.Unconfirmed, null), touch);
        var older = stop with { Sequence = 2, CapturedAt = stop.CapturedAt - Qpc.Milliseconds(60) };
        battle.Update(new(older, BountyTerrain.Boss, null, AdditionalWeapon: Formation), touch);
        await touch.Pause();
        Assert.Equal(0, ProtocolJson.ToElement(touch.Metrics()).GetProperty("offered").GetInt64());
        Assert.Empty(device.Presses);
    }

    [Fact]
    public async Task SameFrameStopCancelsPendingPlansAndAnOlderHudCannotResumeThem()
    {
        using var blocked = new ManualResetEventSlim();
        var device = new MockTouch { Block = blocked };
        using var touch = new TouchLoop(device);
        using var battle = new BountyBattle();
        await touch.Initialized;
        try
        {
            var first = Stamp(touch, 1).Frame;
            battle.Update(new(first, BountyTerrain.Boss, new(55, 62)), touch);
            Assert.True(device.Entered.Wait(1000));
            var second = Stamp(touch, 2).Frame;
            battle.Update(new(second, BountyTerrain.Boss, null, AdditionalWeapon: Formation), touch);
            battle.Update(new(second, BountyTerrain.Unconfirmed, null), touch);
            battle.Update(new(first, BountyTerrain.Boss, null, AdditionalWeapon: Formation), touch);
        }
        finally { blocked.Set(); }
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref device.UpCount) == 1, 1000));
        await touch.Pause();
        Assert.Equal(new ScreenPoint(55, 62), Assert.Single(device.Presses));
    }

    [Fact]
    public async Task RaceWeaponProtectsItsFingerFromSubmissionEvenOnALateFrame()
    {
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        using var kernel = new BattleKernel(null, NinjutsuMode.Race, requireBossBar: false)
            { Weapons = { MultiplayerRace = true } };
        using var hud = BossFrame();
        await touch.Initialized;
        var fresh = Stamp(touch, 1).Frame;
        var delayed = fresh with { CapturedAt = fresh.CapturedAt - Qpc.Milliseconds(75) };
        long submitting = Qpc.Now;
        Assert.True(kernel.TryWeapon(new(delayed, GameScene.Battle), touch, hud, null, hold: 55, first: Main));
        Assert.True(kernel.LastWeapon >= submitting);
        Assert.True(SpinWait.SpinUntil(() => device.Presses.Count == 1, 650));
        Assert.Equal(Main, Assert.Single(device.Presses));
    }

    [Fact]
    public async Task PendingWeaponKeepsItsFingerButDoesNotBlockNinjutsu()
    {
        using var blocked = new ManualResetEventSlim();
        var device = new MockTouch { Block = blocked };
        using var touch = new TouchLoop(device);
        using var kernel = new BattleKernel(null);
        using var hud = BossFrame();
        await touch.Initialized;
        try
        {
            var first = Stamp(touch, 1);
            Assert.True(kernel.TryWeapon(first, touch, hud, null, first: Main, sceneSkill: Formation));
            Assert.True(device.Entered.Wait(1000));
            Assert.Equal(Main, Assert.Single(device.Presses));

            var next = Stamp(touch, 2);
            Assert.False(kernel.TryWeapon(next, touch, hud, null, first: new(900, 628), minimumGapMs: 0));
            Assert.True(kernel.WeaponPressPending);
            Task<bool>? ninja = null;
            kernel.UpdateNinjutsu(next, touch, new(60, 65), new(82, 338), submitted: receipt => ninja = receipt);
            Assert.NotNull(ninja);
            Assert.Equal(first.Frame.CapturedAt, kernel.LastWeapon);
            kernel.Stop(Stamp(touch, 3).Frame, touch);
            Assert.False(await ninja.WaitAsync(TimeSpan.FromSeconds(1)));
        }
        finally { blocked.Set(); }
        await touch.Pause();
        Assert.Equal(1, device.UpCount);
        Assert.Single(device.Presses);
    }

    [Fact]
    public async Task ExpiredDuplicateAndPreviousGenerationCannotArmWeapon()
    {
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        using var kernel = new BattleKernel(null);
        using var hud = BossFrame();
        Cv2.Circle(hud, new Point(Main.X, Main.Y), 50, Scalar.White, 8);
        await touch.Initialized;
        var stale = Stamp(touch, 1).Frame;
        stale = stale with { CapturedAt = stale.CapturedAt - Qpc.Milliseconds(230) };
        Assert.False(Try(new(stale, GameScene.Battle)));
        var first = Stamp(touch, 2);
        Assert.False(Try(first));
        Assert.False(Try(Stamp(touch, 2)));
        Assert.True(touch.ChangeScene(first.Frame));
        Assert.False(Try(first));
        var second = Stamp(touch, 3);
        Assert.False(Try(second));
        Assert.False(Try(new(second.Frame with { Sequence = 4, CapturedAt = stale.CapturedAt }, GameScene.Battle)));
        Assert.True(Try(Stamp(touch, 5)));
        Assert.True(device.Entered.Wait(1000));
        Assert.Equal(Main, Assert.Single(device.Presses));

        bool Try(GameScreen game) => kernel.TryWeapon(game, touch, hud, innerY: null);
    }

    [Fact]
    public async Task SuppressionAppliesToBothOffersAndAFormationDoesNotSpendTheWeapon()
    {
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        using var kernel = new BattleKernel(null);
        using var hud = BossFrame();
        await touch.Initialized;
        Assert.False(kernel.TryWeapon(Stamp(touch, 1), touch, hud, null, first: Main,
            sceneSkill: Formation, suppressed: true));
        Assert.True(kernel.TryWeapon(Stamp(touch, 2), touch, hud, null, first: Main,
            sceneSkill: Formation, allowed: false));
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref device.UpCount) == 1, 1000));
        Assert.Equal(Formation, Assert.Single(device.Presses));
        Assert.True(kernel.TryWeapon(Stamp(touch, 3), touch, hud, null, first: Main, minimumGapMs: 0));
        Assert.True(SpinWait.SpinUntil(() => device.Presses.Count == 2, 1000));
        Assert.Equal(new[] { Formation, Main }, device.Presses.ToArray());
    }

    [Fact]
    public async Task PendingNinjutsuCannotBeSupersededByTheNextFollowUp()
    {
        using var blocked = new ManualResetEventSlim();
        var device = new MockTouch { Block = blocked };
        using var touch = new TouchLoop(device);
        using var kernel = new BattleKernel(null);
        await touch.Initialized;
        try
        {
            int submissions = 0;
            kernel.UpdateNinjutsu(Stamp(touch, 1), touch, new(55, 62), null, submitted: _ => submissions++);
            Assert.True(device.Entered.Wait(1000));
            kernel.UpdateNinjutsu(Stamp(touch, 2), touch, null, new(82, 338), submitted: _ => submissions++);
            Assert.Equal(1, submissions);
        }
        finally { blocked.Set(); }
        await touch.Pause();
        Assert.Equal(new ScreenPoint(55, 62), Assert.Single(device.Presses));
        Assert.Equal(1, device.UpCount);
    }

    private static GameScreen Stamp(TouchLoop touch, long sequence)
    {
        Assert.True(touch.TryStamp(sequence, out var frame));
        return new(frame, GameScene.Battle);
    }
}
