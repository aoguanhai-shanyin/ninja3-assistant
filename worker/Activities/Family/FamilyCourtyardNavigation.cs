using OpenCvSharp;

namespace Ninja3Worker;

internal static class FamilyCourtyardNavigation
{
    public static bool IsAbyssAdventure(OcrQueue.Word[] words, Mat evidence, Mat current) =>
        OcrLabels.FindStable(words, evidence, current, "深[渊淵]冒[险險]", new(100, 10, 280, 85)) is not null &&
        OcrLabels.FindStable(words, evidence, current, "备战副本", new(315, 526, 207, 85)) is not null;

    public static bool AbyssPortalVisible(Mat rgba) =>
        WeekendVision.Share(rgba, new(1037, 342, 64, 168), static p =>
            p.Item2 > 135 && p.Item2 > p.Item0 + 95 && p.Item2 > p.Item1 + 45, step: 2) >= .20 &&
        WeekendVision.Share(rgba, new(1120, 342, 81, 168), static p =>
            WeekendVision.Maximum(p) < 40, step: 2) >= .45;
}
