using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class BountyRewardQuotas
{
    internal static readonly Rect RoomRewardArea = new(565, 18, 690, 118);
    internal const string RoomLimit = "已达(?:到)?(?:每日|今日|本日|本级)?(?:S级)?(?:召令|逆袭)?(?:.{0,2}赏)?奖励次数上限";
    private readonly Dictionary<char, DateOnly> exhausted = [];

    public bool IsExhausted(char grade, DateOnly day) => exhausted.TryGetValue(grade, out var observed) && observed == day;

    public void Observe(char grade, DateOnly day, bool atLimit)
    {
        if (atLimit) exhausted[grade] = day;
        else exhausted.Remove(grade);
    }
}
