using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class BattleCardBeltTests
{
    [Fact]
    public async Task KnownEquippedGuardStillCastsAfterTheConfirmedFamilyAbyssRelay()
    {
        var assets = Directory.CreateTempSubdirectory("abyss-guard-");
        try
        {
            SyntheticNinjutsuIcons.Write(assets);
            await FamilyAbyssBattleReplay.Replay(assets.FullName, guardOnly: true, new GuardFrames(assets).Read);
        }
        finally
        {
            assets.Delete(recursive: true);
        }

        // A release check must also exercise the original images with the installed assets.
        string? repository = Environment.GetEnvironmentVariable("NINJA3_REPO");
        if (!string.IsNullOrEmpty(repository))
            await FamilyAbyssBattleReplay.Verify(repository, Path.Combine(repository, "dist", "Ninja3Assistant", "worker", "assets"),
                guardOnly: true);
    }

    // Use a synthetic card and HUD with the captured relay price and remaining-tries fields.
    // The normal replay still runs every guard, duplicate-purchase and price assertion.
    private sealed class GuardFrames(DirectoryInfo assets)
    {
        private readonly Random random = new(20261127);

        public Mat Read(string file)
        {
            if (file == FamilyAbyssBattleReplay.FirstRelay)
                return TestFrames.Read("AbyssCards", "guard-relay",
                    new Rect(500, 44, 268, 86), new Rect(250, 425, 780, 52), new Rect(586, 688, 84, 31));

            using var art = new Mat(70, 70, MatType.CV_8UC4, new Scalar(25, 32, 47, 255));
            Cv2.Circle(art, new Point(26, 31), 19, Scalar.White, -1);
            Cv2.Rectangle(art, new Rect(26, 30, 36, 27), new Scalar(58, 155, 230, 255), -1);
            if (file == FamilyAbyssBattleReplay.EquippedCards)
            {
                var selection = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
                using var slot = selection.SubMat(new Rect(294, 170, 70, 70));
                art.CopyTo(slot);
                return selection;
            }

            Assert.Equal(FamilyAbyssBattleReplay.BossWithCards, file);
            var boss = Belt("expanded");
            using var equipped = boss.SubMat(new Rect(499, 545, 48, 48));
            Cv2.Resize(art, equipped, equipped.Size(), interpolation: InterpolationFlags.Area);
            Cv2.Rectangle(boss, new Rect(448, 47, 24, 10), Scalar.White, -1);
            Cv2.Rectangle(boss, new Rect(460, 67, 318, 12), new Scalar(220, 28, 20, 255), -1);

            // The battle reader loads the other bosses and controls eagerly.
            assets.CreateSubdirectory("bounty-combat");
            Save("battle-slide", x: 152);
            Save("battle-jump", x: 1072);
            Save("battle-up");
            Save("battle-down");
            Save("bounty-combat/boss-level-label");
            Save("bounty-combat/boss-portrait-frame", 72);
            foreach (string prefix in new[] { "hayabusa", "hayabusa-shadow" })
            {
                Save(prefix + "-name");
                Save(prefix + "-portrait", 64);
            }
            return boss;

            void Save(string name, int size = 24, int x = 0)
            {
                byte[] data = new byte[size * size];
                random.NextBytes(data);
                using var icon = Mat.FromPixelData(size, size, MatType.CV_8UC1, data);
                Assert.True(Cv2.ImWrite(Path.Combine(assets.FullName, name + ".png"), icon));
                if (x == 0) return;
                using var button = boss.SubMat(new Rect(x, 620, size, size));
                Cv2.CvtColor(icon, button, ColorConversionCodes.GRAY2RGBA);
            }
        }
    }

    [Fact]
    public async Task ReadyCardIsPressedOnlyOnceForTheSameChargeBadge()
    {
        using var rgba = Belt("expanded");
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized.WaitAsync(TimeSpan.FromSeconds(3));
        var cards = new DungeonChargeCards();
        Assert.False(Observe(1));
        await Task.Delay(105);
        Assert.True(Observe(2));
        await Task.Delay(205);
        Observe(3);
        await Task.Delay(105);
        Assert.Single(device.Presses, point => point.X == 522 && point.Y == 568);

        bool Observe(long sequence)
        {
            Assert.True(touch.TryStamp(sequence, out var stamp));
            return cards.TryCast(new(stamp, GameScene.Battle), rgba, touch);
        }
    }

    [Fact]
    public void RecognizesARealExpandedAbyssBeltWithoutMistakingWeaponsOrSpentCards()
    {
        using var active = Belt("expanded");
        using var collapsed = Belt("collapsed");
        Assert.True(BattleCardBelt.AbyssExpanded(active));
        Assert.False(BattleCardBelt.AbyssExpanded(collapsed));
        Assert.NotNull(BattleCardBelt.ReadCharge(active, new(522, 568)));
        Assert.NotNull(BattleCardBelt.ReadCharge(active, new(746, 668)));
        Assert.Null(BattleCardBelt.ReadCharge(active, new(522, 668)));
    }

    private static Mat Belt(string state) => TestFrames.Read("AbyssCards", state, new Rect(486, 463, 360, 257));
}
