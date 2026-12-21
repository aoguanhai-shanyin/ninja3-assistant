using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class FamilyWarLockTests
{
    [Fact]
    public void BrightRoomStillRequiresAVisibleOneToFiveSecondClockAndAnEmptyBlueSlot()
    {
        var folder = Directory.CreateTempSubdirectory("ninja3-war-lock-");
        string assets = Path.Combine(folder.FullName, "family-war");
        Directory.CreateDirectory(assets);
        try
        {
            using var label = new Mat(17, 160, MatType.CV_8UC1, Scalar.All(38));
            Cv2.PutText(label, "ROSTER LOCK", new(1, 14), HersheyFonts.HersheySimplex, .57, Scalar.All(255));
            using var seconds = new Mat(38, 77 * 5, MatType.CV_8UC1, Scalar.All(38));
            for (int i = 0; i < 5; i++)
                Cv2.PutText(seconds, $"{5 - i}s", new(17 + 77 * i, 30), HersheyFonts.HersheySimplex, 1, Scalar.All(255), 2);
            using var slot = new Mat(18, 79, MatType.CV_8UC1, Scalar.All(63));
            Cv2.PutText(slot, "JOIN", new(12, 15), HersheyFonts.HersheySimplex, .55, Scalar.All(255));
            foreach (string name in new[] { "list-back", "list-flag", "all-join", "enter", "battle-chest",
                "empty-slot", "preparation", "single-format", "remaining", "join-slot" })
                Cv2.ImWrite(Path.Combine(assets, name + ".png"), slot);
            Cv2.ImWrite(Path.Combine(assets, "lock-title.png"), label);
            Cv2.ImWrite(Path.Combine(assets, "lock-window.png"), seconds);

            using var screen = new FamilyWarScreen(folder.FullName);
            using var image = new Mat(720, 1280, MatType.CV_8UC4, Scalar.All(40));
            using var plus = new Mat(image, new Rect(266, 453, 79, 18));
            Cv2.CvtColor(slot, plus, ColorConversionCodes.GRAY2RGBA);
            image.Set(478, 305, new Vec4b(35, 72, 117, 255));
            using var clock = new Mat(image, new Rect(440, 159, 332, 60));
            for (int i = -1; i <= 15; i++)
            {
                clock.SetTo(Scalar.All(40));
                Cv2.Rectangle(clock, new Rect(0, 0, 93, 60), Scalar.All(162), -1);
                Cv2.Rectangle(clock, new Rect(255, 0, 39, 60), Scalar.All(157), -1);
                Cv2.PutText(clock, "ROSTER LOCK", new(12, 33), HersheyFonts.HersheySimplex, .57, Scalar.All(255));
                if (i >= 0)
                    Cv2.PutText(clock, $"{i}s", new(i < 10 ? 272 : 262, 39), HersheyFonts.HersheySimplex, 1, Scalar.All(255), 2);
                screen.ReadList(image);
                Assert.Equal(i is > 0 and <= 5, screen.FillVacancy(1).HasValue);
                Assert.Null(screen.FillVacancy(3));
            }
            using var timer = new Mat(clock, new Rect(255, 9, 77, 38));
            timer.SetTo(Scalar.All(255));
            screen.ReadList(image);
            Assert.Null(screen.FillVacancy(1));
            timer.SetTo(Scalar.All(40));
            Cv2.PutText(timer, "5s", new(17, 30), HersheyFonts.HersheySimplex, 1, Scalar.All(255), 2);
            screen.ReadList(image);
            Assert.Equal(new ScreenPoint(305, 462), screen.FillVacancy(1));
            plus.SetTo(Scalar.All(80));
            screen.ReadList(image);
            Assert.Null(screen.FillVacancy(1));
        }
        finally
        {
            foreach (string file in Directory.EnumerateFiles(assets)) File.Delete(file);
            Directory.Delete(assets);
            folder.Delete();
        }
    }
}
