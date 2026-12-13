using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class HayabusaTrainingSelectionTests
{
    [Fact]
    public void StartsOnlyTheMatchingSsPlusCardOnTheCurrentFrame()
    {
        // The full title and gold start control can appear in any visible card slot.
        OcrQueue.Word grade = new("SS+级", 375, 183, 78, 35);
        OcrQueue.Word boss = new("隼白之影", 466, 183, 115, 35);
        using var frame = new Mat(720, 1280, MatType.CV_8UC4, Scalar.White);
        Cv2.Rectangle(frame, new Rect(380, 191, 65, 12), Scalar.Black, -1);
        Cv2.Rectangle(frame, new Rect(472, 191, 95, 12), Scalar.Black, -1);
        using var source = frame.Clone();
        Assert.Null(Read([grade, boss]));
        Cv2.Rectangle(frame, new Rect(391, 480, 170, 44), new Scalar(250, 196, 80, 255), -1);
        Cv2.Rectangle(frame, new Rect(459, 495, 38, 10), Scalar.Black, -1);
        Assert.Equal(new ScreenPoint(478, 503), Read([grade, boss]));
        Assert.Null(Read([grade with { Text = "SS级" }, boss]));
        Assert.Null(Read([grade with { X = 82 }, boss]));
        Assert.Null(Read([grade, boss with { Text = "隼白之" }]));
        Cv2.Rectangle(frame, new Rect(375, 183, 78, 35), Scalar.White, -1);
        Assert.Null(Read([grade, boss]));

        ScreenPoint? Read(OcrQueue.Word[] words) => TrainingProbe.FindHayabusaTraining(words, source, frame, frame);
    }
}
