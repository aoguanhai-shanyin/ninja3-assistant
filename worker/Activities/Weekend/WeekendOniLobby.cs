using OpenCvSharp;

namespace Ninja3Worker;

internal static class WeekendOniLobby
{
    private static readonly Rect[] RewardCounters =
    [new(60, 311, 185, 40), new(277, 417, 188, 43), new(490, 306, 185, 42)];
    private static readonly int[] ContributionBags = [328, 530, 746, 965];

    // An unlocked contribution bag is bright until collected, independently of star quotas.
    internal static ScreenPoint? NextContributionReward(Mat rgba, int contribution = int.MaxValue)
    {
        for (int i = 0; i < ContributionBags.Length && (i + 1) * 50 <= contribution; i++)
        {
            int x = ContributionBags[i];
            if (WeekendVision.Share(rgba, new(x - 22, 641, 43, 34),
                static p => WeekendVision.Minimum(p) > 190) >= .12)
                return new(x, 649);
        }
        return null;
    }

    // A lower star must be confirmed exhausted before selecting a higher star.
    internal static int? NextStar(OcrQueue.Word[] words, Mat evidence, Mat current)
    {
        for (int i = 0; i < RewardCounters.Length; i++)
        {
            int limit = 4 - i;
            var matches = OcrLabels.Find(words, $"今日奖[励勵]次数[:：]?[0-9]/{limit}(?![0-9])", RewardCounters[i]);
            if (matches.Length != 1) return null;

            var counter = matches[0];
            if (!OcrLabels.SameGlyphs(evidence, current, counter.Bounds)) return null;
            int used = counter.Text[^3] - '0';
            if (used > limit) return null;
            if (used < limit) return i + 1;
        }
        return 0;
    }
}
