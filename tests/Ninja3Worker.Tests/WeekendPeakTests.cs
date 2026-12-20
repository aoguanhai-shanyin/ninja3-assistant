using System.Numerics;
using Xunit;

namespace Ninja3Worker;

public sealed class WeekendPeakTests
{
    [Fact]
    public void AScoreMustBeatTheThresholdAndTheFirstTiedPeakWins()
    {
        int width = Vector<float>.Count;
        float[] scores = Enumerable.Repeat(.8f, width * 3 + 1).ToArray();
        scores[0] = scores[width + 2] = float.NaN;
        Assert.Equal(-1, WeekendModel.StrongestPeak(scores, .8f));
        scores[^1] = .95f;
        Assert.Equal(scores.Length - 1, WeekendModel.StrongestPeak(scores, .8f));
        scores[width] = scores[width - 1] = .95f;
        Assert.Equal(width - 1, WeekendModel.StrongestPeak(scores, .8f));
        scores[^2] = .96f;
        Assert.Equal(scores.Length - 2, WeekendModel.StrongestPeak(scores, .8f));
    }

    [Fact]
    public void AllOffsetsAndTailSizesAgreeWithAScalarScan()
    {
        var random = new Random(152);
        int lanes = Vector<float>.Count;
        float[] values = new float[lanes * 6];
        for (int offset = 0; offset < lanes; offset++)
        for (int count = 0; count <= lanes * 5; count++)
        {
            var scores = values.AsSpan(offset, count);
            float best = .72f;
            int expected = -1;
            for (int i = 0; i < scores.Length; i++)
            {
                scores[i] = random.Next(-1, 21) * .05f;
                if (scores[i] <= best) continue;
                expected = i;
                best = scores[i];
            }
            Assert.Equal(expected, WeekendModel.StrongestPeak(scores, .72f));
        }
    }
}
