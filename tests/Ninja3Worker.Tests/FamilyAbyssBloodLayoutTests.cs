using Xunit;

namespace Ninja3Worker;

public sealed class FamilyAbyssBloodLayoutTests
{
    [Fact]
    public void RemembersBothBranchesAcrossRestartsAndKeepsInstanceLayoutsSeparate()
    {
        var root = Directory.CreateTempSubdirectory("abyss-blood-layout-");
        try
        {
            string emulator = Path.Combine(root.FullName, "MuMu");
            string profile = Path.Combine(root.FullName, "profiles");
            var firstPair = (First: new ScreenPoint(540, 350), Second: new ScreenPoint(770, 440));
            var secondPair = (First: new ScreenPoint(777, 310), Second: new ScreenPoint(514, 412));
            var otherPair = (First: new ScreenPoint(421, 460), Second: new ScreenPoint(631, 355));

            var first = BloodShadowLayout.ForInstance(emulator, 1, profile);
            Assert.Empty(first.Known);
            first.Remember(firstPair.First, firstPair.Second);
            first.Remember(firstPair.First, firstPair.Second);
            first.Remember(secondPair.First, secondPair.Second);

            var other = BloodShadowLayout.ForInstance(emulator, 2, profile);
            Assert.Empty(other.Known);
            other.Remember(otherPair.First, otherPair.Second);

            var reloaded = BloodShadowLayout.ForInstance(emulator, 1, profile);
            Assert.Equal(2, reloaded.Known.Count);
            Assert.Contains(firstPair, reloaded.Known);
            Assert.Contains(secondPair, reloaded.Known);
            Assert.Equal(otherPair, Assert.Single(BloodShadowLayout.ForInstance(emulator, 2, profile).Known));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
