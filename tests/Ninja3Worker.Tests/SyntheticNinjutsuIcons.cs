using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

// The readers load these icons even when the test only supplies a synthetic HUD.
internal static class SyntheticNinjutsuIcons
{
    public static void Write(DirectoryInfo assets)
    {
        assets.CreateSubdirectory("xumi");
        Save("ninjutsu-icon", 92, 70);
        Save("xumi/red-ninjutsu", 56, 46);
        Save("ninjutsu-hand", 88, 85);
        Save("ninjutsu-purple-chain", 42, 42);
        Save("hayabusa-relay-dragon", 80, 54);

        void Save(string name, int width, int height)
        {
            using var icon = new Mat(height, width, MatType.CV_8UC1, Scalar.All(17));
            Cv2.Rectangle(icon, new Rect(5, 7, 9, height - 13), Scalar.All(232), -1);
            Cv2.Circle(icon, new Point(width - 14, 13), 6, Scalar.All(153), -1);
            Assert.True(Cv2.ImWrite(Path.Combine(assets.FullName, name + ".png"), icon));
        }
    }
}
