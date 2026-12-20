using Xunit;

namespace Ninja3Worker;

public sealed class MaintenanceTests
{
    [Theory]
    [InlineData("当前服务器维护中，该活动暂时关闭，请维护结束后尝试", true)]
    [InlineData("当前服务器维护中，该括动暂时关闭，请维护结束后尝试", true)]
    [InlineData("服务器维护期间，部分功能将\n无法使用，敬请谅解。", true)]
    [InlineData("服务器维护期间可正常参加活动", false)]
    [InlineData("服务器维护已结束", false)]
    [InlineData("该活动暂时关闭", false)]
    [InlineData("报名成功，周六20:00开启", false)]
    public void RequiresMaintenanceAndUnavailability(string text, bool expected) =>
        Assert.Equal(expected, MaintenanceNotice.IsClosure(text));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MaintenanceStaysPendingUntilSuccessfulRetry(bool timed)
    {
        var now = new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.FromHours(8));
        int starts = 0, saved = 0, otherSaved = 0, notices = 0;
        bool open = true;
        using var daily = new DailySequence(message =>
        {
            if (message.Contains("维护")) notices++;
        }, retryDelay: 0, clock: () => now);
        daily.Add("受限活动", () =>
        {
            var policy = new Probe();
            var result = ++starts <= 2 ? Task.FromException(new ActivityMaintenanceException()) : Task.CompletedTask;
            return new(policy, policy, result, () => saved++);
        }, eligible: () => open, recheckAt: timed ? now : null);
        daily.Add("其他活动", () =>
        {
            var policy = new Probe();
            return new(policy, policy, Task.CompletedTask, () => otherSaved++);
        }, afterOtherTasks: true, idleObserver: true);

        using var touch = new TouchLoop(new MockTouch());
        await touch.Initialized;
        long index = 0;
        await PumpUntil(() => Volatile.Read(ref otherSaved) == 1);
        Assert.Equal(1, notices);
        Assert.Equal(0, saved);
        now = now.AddSeconds(299);
        for (int i = 0; i < 10; i++) Pump();
        Assert.Equal(1, starts);
        Assert.False(daily.Completion.IsCompleted);

        now = now.AddSeconds(1);
        await PumpUntil(() => notices == 2);
        Assert.Equal(2, starts);
        Assert.Equal(0, saved);
        open = false;
        now = now.AddMinutes(5);
        for (int i = 0; i < 10; i++) Pump();
        Assert.Equal(2, starts);
        Assert.False(daily.Completion.IsCompleted);
        open = true;
        await PumpUntil(() => daily.Completion.IsCompletedSuccessfully);
        Assert.Equal(3, starts);
        Assert.Equal(1, saved);
        Assert.Equal(1, otherSaved);

        async Task PumpUntil(Func<bool> ready)
        {
            long until = Qpc.Now + Qpc.Milliseconds(4000);
            while (!ready() && Qpc.Now < until) { Pump(); await Task.Delay(2); }
            Assert.True(ready());
        }

        void Pump()
        {
            Assert.True(touch.TryStamp(++index, out var frame));
            daily.Recognize(frame, []);
            daily.Decide(frame, touch);
        }
    }

    private sealed class Probe : IFramePolicy, IDisposable
    {
        public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels) { }
        public void Decide(FrameStamp stamp, TouchLoop touch) { }
        public void Dispose() { }
    }
}
