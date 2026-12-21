using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class FamilyWarGroupScrollTests
{
    [Theory]
    [InlineData("参战阶段", "后结束", "", true)]
    [InlineData("参战阶段", "后开始", "", false)]
    [InlineData("提交成绩阶段", "后结束", "", false)]
    [InlineData("准备阶段", "后结束", "", false)]
    [InlineData("参战阶段", "后结束", "准备阶段", false)]
    [InlineData("参战阶段", "后结束", "参战阶段", false)]
    [InlineData("参战阶段", "", "", false)]
    [InlineData("参战阶段", "后结束", "战斗进行中", false)]
    [InlineData("参战阶段", "后结束", "后结束", false)]
    public void OnlyAnOpenLowerTeamCanOverrideItsOwnCountdown(string phase, string timer, string upper, bool open)
    {
        // Measured on the clipped second team card. Use non-uniform synthetic glyphs
        // to exercise the same OCR evidence/current-frame stability guard.
        using var evidence = new Mat(720, 1280, MatType.CV_8UC4, Scalar.All(20));
        OcrQueue.Word[] words = [new(phase, 451, 530, 116, 32), new(timer, 750, 530, 84, 32),
            new(upper, 451, 180, 116, 32)];
        foreach (var word in words)
            Cv2.Rectangle(evidence, new Rect(word.X + 4, word.Y + 4, 45, 24), Scalar.All(220), -1);
        using var current = evidence.Clone();
        Assert.Equal(open, FamilyWarActivity.OpenGroupBelow(new(648, 622), words, evidence, current));
        Assert.False(FamilyWarActivity.OpenGroupBelow(new(648, 534), words, evidence, current));
        Cv2.Rectangle(current, new Rect(450, 526, 120, 44), Scalar.All(20), -1);
        Assert.False(FamilyWarActivity.OpenGroupBelow(new(648, 622), words, evidence, current));
    }
}
