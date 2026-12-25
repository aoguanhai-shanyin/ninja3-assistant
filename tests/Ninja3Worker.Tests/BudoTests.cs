using Xunit;

namespace Ninja3Worker;

public sealed class BudoTests
{
    private static readonly DateTimeOffset Opening = new(2026, 12, 28, 20, 0, 0, TimeSpan.FromHours(8));
    private static BudoWindow Points => BudoSchedule.Current(Opening)!;
    private static BudoWindow Knockout => BudoSchedule.Current(Opening.AddDays(1))!;
    private static readonly ScreenPoint Back = new(51, 46);

    [Theory]
    [InlineData(0, "天枢", "星闪·小椒", "冰羽·兮兰")]
    [InlineData(2, "天璇", "月晖·小夜", "樱火·荧")]
    [InlineData(7, "天玑", "乘霄·戌时", "奔雷·银枭")]
    [InlineData(9, "天权", "夜叉·隼白", "风铭·戌时")]
    public void FourGroupsHaveEightExclusiveWindowEndsAndCorrectRosters(int offset, string group, string allowed, string other)
    {
        var start = Opening.AddDays(offset).ToUniversalTime();
        for (int day = 0; day < 2; day++, start = start.AddDays(1))
        {
            var before = start.AddTicks(-1);
            Assert.Null(BudoSchedule.Current(before));
            var window = BudoSchedule.Current(start)!;
            Assert.Equal(window, BudoSchedule.ActiveOrNext(before));
            Assert.Equal(group, window.Group);
            Assert.Equal(day == 0, window.Points);
            Assert.True(window.Allows(allowed));
            Assert.False(window.Allows(other));
            var end = start.AddMinutes(day == 0 ? 90 : 140);
            Assert.Equal(window, BudoSchedule.Current(end.AddTicks(-1)));
            Assert.Null(BudoSchedule.Current(end));
        }
        Assert.Null(BudoSchedule.ActiveOrNext(new(2027, 1, 7, 22, 20, 0, TimeSpan.FromHours(8))));
    }

    [Fact]
    public void PreferClaimOverOutstandingParticipationAndIgnoreWinOrRankingRows()
    {
        var view = Read(Points, [.. Header, W("参与积分赛", 160, 212), W("1/3", 638, 212),
            W("参与本组比赛", 160, 345), W("1/1", 638, 345), W("领取", 900, 345), Start]);
        Assert.Equal(BudoAction.Claim, view.Action);
        Assert.Equal(new ScreenPoint(920, 355), view.Point);
        foreach (string task in new[] { "累计获胜", "参加积分赛获胜", "竞猜冠军", "参加不同组别", "排名进入前5名", "参与4组" })
            Assert.Equal(BudoAction.Wait, Read(Points, [.. Header, W(task, 150, 258), Count, Start]).Action);
    }

    [Fact]
    public void RequireCurrentProgressAndBlockStaleResultsAcrossRetries()
    {
        var run = new BudoProgress(Points);
        var goal = Read(Points, [.. Header, TaskLabel, Count, Start]);
        Assert.Equal(new BudoView(BudoAction.Match, Start.Center, new("场次", 1, 3)), goal);
        Assert.True(run.CanStart("场次", 1));
        run.Started("场次", 1);
        Assert.False(run.CanStart("场次", 1));
        Assert.False(run.CanStart("场次", 0));
        Assert.True(run.CanStart("场次", 2));
        Assert.True(new BudoProgress(Points).CanStart("场次", 1));
        foreach (string text in new[] { "1/0", "4/3", "3/3", "1/3 2/4", "1/?", "已领取", "已完成" })
            Assert.Equal(BudoAction.Wait, Read(Points, [.. Header, TaskLabel, Count with { Text = text }, Start]).Action);
        Assert.Equal(BudoAction.Complete, Read(Points, [.. Header, W("参与奖励已全部领取", 386, 348), Start]).Action);
    }

    [Fact]
    public void RewardPanelCanProvideTheGoalButNeverTheMatchButtonOfAnotherGroup()
    {
        var open = Read(Points, [.. Header, W("参与奖励", 980, 425), Start]);
        Assert.Equal(BudoAction.Rewards, open.Action);
        var tasks = Read(Points, [.. Header, W("参与奖励", 460, 112), TaskLabel, Count]);
        Assert.Equal(new BudoView(BudoAction.Back, Back, new("场次", 1, 3)), tasks);
        Assert.Equal(BudoAction.Match, Read(Points, [.. Header, Start], goal: tasks.Goal).Action);
        Assert.Equal(BudoAction.Wait, Read(Points, [.. Header, Start, W("天权组", 430, 125)], goal: tasks.Goal).Action);
        Assert.Equal(BudoAction.Wait, Read(Points, [.. Header, TaskLabel, Count, Start, W("首发：奔雷·银枭", 405, 401)]).Action);
        Assert.Equal(BudoAction.Wait, Read(Points, [TaskLabel, Count, Start]).Action);
    }

    [Theory]
    [InlineData("花费20勾玉")]
    [InlineData("购买次数")]
    [InlineData("比赛未开放")]
    [InlineData("无参赛资格")]
    [InlineData("活动已结束")]
    public void PaidClosedAndUnqualifiedStatesHaveNoAction(string obstacle)
    {
        var decision = Read(Points, [.. Header, TaskLabel, Count, Start, W(obstacle, 400, 320)]);
        Assert.Equal(BudoAction.Blocked, decision.Action);
        Assert.NotEqual(Start.Center, decision.Point);
    }

    [Fact]
    public void KnockoutDoesNotLaunchGamesEvenWithQualifiedRoster()
    {
        OcrQueue.Word[] labels = [Header[0], Header[1], W("淘汰赛", 430, 96), TaskLabel, Count, Start];
        Assert.Equal(BudoAction.ClaimOnly, Read(Knockout, labels).Action);
        Assert.Equal(BudoAction.Wait, Read(Knockout, [.. labels, W("领取", 920, 258)]).Action);
        Assert.Equal(BudoAction.Claim, Read(Knockout, [.. labels[..4], W("3/3", 638, 258), W("领取", 920, 258)]).Action);
    }

    [Fact]
    public void RelayIsFreeInGroupAndOnceOnlyAndResultsNeedBattleEvidence()
    {
        OcrQueue.Word[] relay = [W("选择忍者接力", 480, 60), W("樱火·荧", 480, 450), W("免费接力", 480, 540)];
        Assert.Equal(BudoAction.Relay, Read(Points, relay, true, true).Action);
        Assert.Equal(BudoAction.Wait, Read(Points, relay, true, true, true).Action);
        Assert.Equal(BudoAction.Wait, Read(Points, relay, true, false).Action);
        Assert.Equal(BudoAction.Wait, Read(Points, [relay[0], W("冰羽·兮兰", 480, 450), relay[2]], true, true).Action);
        Assert.Equal(BudoAction.Blocked, Read(Points, [.. relay, W("10勾玉", 510, 580)], true, true).Action);
        OcrQueue.Word[] result = [W("比赛结算", 220, 52), W("本场积分", 500, 410), W("返回大厅", 500, 580)];
        Assert.Equal(BudoAction.Wait, Read(Points, result, true, false).Action);
        Assert.Equal(BudoAction.Result, Read(Points, result, true, true).Action);
        Assert.Equal(BudoAction.Wait, Read(Points, [result[0], result[2]], true, true).Action);
    }

    private static readonly OcrQueue.Word[] Header = [W("忍界第一武道大会", 105, 25), W("天枢组", 186, 94), W("积分赛", 430, 96)];
    private static readonly OcrQueue.Word Start = W("开始匹配", 916, 586);
    private static readonly OcrQueue.Word TaskLabel = W("参与本组比赛", 150, 258);
    private static readonly OcrQueue.Word Count = W("1/3", 638, 258);
    private static OcrQueue.Word W(string text, int x, int y) => new(text, x, y, text.Length * 20, 20);

    private static BudoView Read(BudoWindow window, OcrQueue.Word[] words, bool queued = false, bool fought = false,
        bool relayed = false, BudoGoal? goal = null)
    {
        var tokens = words.SelectMany(w => w.Text.Select((c, i) => W(c.ToString(), w.X + i * 20, w.Y)));
        return BudoPage.Read(BudoPage.Labels(tokens), window, queued, fought, relayed, goal, Back);
    }
}
