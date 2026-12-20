using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class CombatWeaponRecoveryTests
{
    private static readonly ScreenPoint Left = new(380, 628), Right = new(900, 628);

    private static Mat Hud(bool boss = true)
    {
        var hud = new Mat(720, 1280, MatType.CV_8UC4, new Scalar(85, 85, 85, 255));
        if (boss)
        {
            Cv2.Rectangle(hud, new Rect(450, 60, 370, 28), Scalar.Black, -1);
            Cv2.Rectangle(hud, new Rect(450, 67, 350, 12), new Scalar(230, 20, 10, 255), -1);
        }
        Cv2.Circle(hud, new Point(Left.X, Left.Y), 50, Scalar.White, 8);
        Cv2.Rectangle(hud, new Rect(Left.X - 17, Left.Y - 17, 26, 35), new Scalar(245, 145, 45, 255), -1);
        return hud;
    }

    [Theory]
    [InlineData("Bounty", true)]
    [InlineData("Oni", true)]
    [InlineData("Abyss", true)]
    [InlineData("Abyss", false)]
    [InlineData("Brawl", false)]
    [InlineData("Race", false)]
    [InlineData("WarmSnow", true)]
    public void SameUnspentWeaponRequiresFreshEvidenceBeforeEachRetry(string activity, bool boss)
    {
        using var hud = Hud(boss);
        using var kernel = new BattleKernel(null, Enum.Parse<NinjutsuMode>(activity), requireBossBar: boss);
        var weapons = kernel.Weapons;
        long t = Qpc.Now;
        ScreenPoint? At(int ms) => weapons.Observe(hud, null, t + Qpc.Milliseconds(ms), innerY: null);
        Assert.Null(At(0));
        Assert.Equal(Left, At(100));
        weapons.Accepted(Left, Task.FromResult(true));
        for (int ms = 200; ms < 1100; ms += 100) Assert.Null(At(ms));
        Assert.Equal(Left, At(1100));
        Assert.Equal(Left, weapons.RetryOffer);
        weapons.Accepted(Left, Task.FromResult(true));
        for (int ms = 1200; ms < 3100; ms += 100) Assert.Null(At(ms));
        Assert.Equal(Left, At(3100));
        weapons.Accepted(Left, Task.FromResult(true));
        Assert.Null(At(7400));
        Assert.Equal(Left, At(7500));
        Assert.Equal(Left, weapons.RetryOffer);
    }

    [Theory]
    [InlineData("cooldown")]
    [InlineData("charged")]
    [InlineData("changed")]
    [InlineData("disabled")]
    [InlineData("no-boss")]
    [InlineData("no-glyph")]
    [InlineData("no-receipt")]
    [InlineData("training")]
    [InlineData("hayabusa")]
    public void AReceiptByItselfNeverAuthorizesAnotherPress(string reason)
    {
        using var hud = Hud();
        using var kernel = new BattleKernel(null, reason == "hayabusa" ? NinjutsuMode.Hayabusa : NinjutsuMode.Bounty,
            trainingWeapons: reason == "training");
        var weapons = kernel.Weapons;
        if (reason == "charged") Charge(hud);
        if (reason == "no-glyph") Cv2.Rectangle(hud, new Rect(355, 603, 51, 51), Scalar.Black, -1);
        long t = Qpc.Now;
        ScreenPoint? At(int ms) => weapons.Observe(hud, null, t + Qpc.Milliseconds(ms), innerY: null);
        Assert.Null(At(0));
        Assert.Equal(Left, At(100));
        weapons.Accepted(Left, reason == "no-receipt" ? null : Task.FromResult(true));
        if (reason == "changed") Cv2.Rectangle(hud, new Rect(355, 603, 51, 51), Scalar.White, -1);
        if (reason == "cooldown") Cv2.Rectangle(hud, new Rect(375, 615, 11, 26), Scalar.White, -1);
        if (reason == "disabled") Cv2.Line(hud, new Point(353, 655), new Point(407, 601), Scalar.White, 5);
        if (reason == "no-boss") Cv2.Rectangle(hud, new Rect(450, 60, 370, 28), Scalar.Black, -1);
        Assert.Null(At(200));
        if (reason == "cooldown") Assert.Equal(Left, weapons.CooldownConfirmed);
        for (int ms = 300; ms <= 5000; ms += 100) Assert.Null(At(ms));
    }

    [Fact]
    public void MultiplayerSnowStartsAtOnceButNeedsFreshEvidenceToRetryAfterAGap()
    {
        using var hud = Hud();
        using var cooling = hud.Clone();
        Cv2.Rectangle(cooling, new Rect(375, 615, 11, 26), Scalar.White, -1);
        using var kernel = new BattleKernel(null, NinjutsuMode.WarmSnow);
        var weapons = kernel.Weapons;
        weapons.RetryUnspent = true;
        long t = Qpc.Now;
        ScreenPoint? At(Mat image, int ms) => weapons.Observe(image, null, t + Qpc.Milliseconds(ms),
            innerY: 618, confirmCooldown: true, singleReadyFrame: true);
        Assert.Equal(Left, At(hud, 0));
        weapons.Accepted(Left, Task.FromResult(true));
        Assert.Null(At(hud, 1600));
        Assert.Equal(Left, At(hud, 1700));
        Assert.Equal(Left, weapons.RetryOffer);
        weapons.Accepted(Left, Task.FromResult(true));
        Assert.Null(At(cooling, 1800));
        Assert.Equal(Left, weapons.CooldownConfirmed);
        Assert.Equal(Left, At(hud, 18000));
        Assert.Null(weapons.RetryOffer);
    }

    [Fact]
    public async Task RetryWaitsForAnActiveUnsuppressedFrameAndReportsOnlyTheSubmittedAttempt()
    {
        using var hud = Hud();
        using var kernel = new BattleKernel(null);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        var weapons = kernel.Weapons;
        long t = Qpc.Now - Qpc.Milliseconds(1600);
        Assert.Null(weapons.Observe(hud, null, t, innerY: null));
        Assert.Equal(Left, weapons.Observe(hud, null, t + Qpc.Milliseconds(100), innerY: null));
        weapons.Accepted(Left, Task.FromResult(true));
        List<string> messages = [];
        bool Try(int sequence, GameScene scene = GameScene.Battle, bool allowed = true, bool suppressed = false)
        {
            Assert.True(touch.TryStamp(sequence, out var frame));
            return kernel.TryWeapon(new(frame, scene), touch, hud, innerY: null, report: messages.Add,
                allowed: allowed, suppressed: suppressed);
        }
        Assert.False(Try(1, GameScene.Unknown));
        Assert.False(Try(2)); // One fresh sample after a gap cannot justify another press.
        Assert.False(Try(3, suppressed: true));
        Assert.Equal(Left, weapons.RetryOffer);
        Assert.False(Try(4, allowed: false));
        Assert.Empty(messages);
        Assert.Empty(device.Presses);
        Assert.True(Try(5));
        Assert.Contains("补按", Assert.Single(messages));
        Assert.True(device.Entered.Wait(1000));
        Assert.Equal(Left, Assert.Single(device.Presses));
    }

    [Fact]
    public void ANewTimerIsASecondStageAndACompletedRecastCannotRetryTheFirst()
    {
        using var hud = Hud();
        using var cue = hud.Clone();
        Charge(cue);
        Cv2.Rectangle(cue, new Rect(345, 562, 70, 6), Scalar.White, -1);
        using var kernel = new BattleKernel(null);
        var weapons = kernel.Weapons;
        long t = Qpc.Now;
        ScreenPoint? At(Mat frame, int ms) => weapons.Observe(frame, null, t + Qpc.Milliseconds(ms), innerY: null);
        Assert.Null(At(hud, 0));
        Assert.Equal(Left, At(hud, 100));
        weapons.Accepted(Left, Task.FromResult(true));
        Assert.Null(At(cue, 400));
        Assert.Equal(Left, At(cue, 1100));
        Assert.Equal(Left, weapons.SecondStageOffer);
        Assert.Null(weapons.RetryOffer);
        weapons.Accepted(Left, Task.FromResult(true));
        for (int ms = 1200; ms <= 5300; ms += 100) Assert.Null(At(hud, ms));
    }

    private static void Charge(Mat frame)
    {
        Cv2.Rectangle(frame, new Rect(401, 647, 24, 29), Scalar.Black, -1);
        Cv2.Rectangle(frame, new Rect(406, 652, 5, 16), Scalar.White, -1);
    }

    [PreparationFrames]
    public void BothPreparationWeaponsGetTheirTurnBeforeEitherCanRetry()
    {
        using var a = Cv2.ImRead(PathTo("084511-152"));
        using var b = Cv2.ImRead(PathTo("084533-367"));
        using var first = a.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var later = b.CvtColor(ColorConversionCodes.BGR2RGBA);
        Assert.False(TeamBattleHud.HasBossBar(first));
        using var kernel = new BattleKernel(null, NinjutsuMode.Abyss, requireBossBar: false);
        var weapons = kernel.Weapons;
        long t = Qpc.Now;
        ScreenPoint? At(Mat frame, int ms) => weapons.Observe(frame, null, t + Qpc.Milliseconds(ms), innerY: null);
        Assert.Null(At(first, 0));
        Assert.Equal(Left, At(first, 100));
        weapons.Accepted(Left, Task.FromResult(true));
        for (int ms = 200; ms < 1100; ms += 100) Assert.Null(At(first, ms));
        Assert.Equal(Right, At(first, 1100));
        Assert.Null(weapons.RetryOffer);
        weapons.Accepted(Right, Task.FromResult(true));
        Assert.Null(At(later, 22215));
        Assert.Equal(Left, At(later, 22315));
        Assert.Equal(Left, weapons.RetryOffer);
    }

    private static string PathTo(string name)
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "worker/Ninja3Worker.csproj")))
                return Path.Combine(dir.FullName, "tests/fixtures/evidence/2026-12-20/abyss-185", name + ".png");
        return "";
    }

    private sealed class PreparationFramesAttribute : FactAttribute
    {
        public PreparationFramesAttribute()
        {
            if (!File.Exists(PathTo("084511-152")) || !File.Exists(PathTo("084533-367")))
                Skip = "需要 185 的两帧家族备战武器实拍。";
        }
    }
}
