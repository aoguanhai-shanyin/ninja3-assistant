using System.Collections.Concurrent;

namespace Ninja3Worker;

internal static class RegionalBossSchedulingReplay
{
    public static async Task<object> Verify()
    {
        await WaitForOtherTasks();
        await WaitForRetry();
        await RetryUnopenedActivity();
        await YieldAfterBattle();
        await YieldToNewlyOpenExtra();
        await YieldToUnlimitedWeekend();
        await KeepRegionalBehindBackgroundWeekendRetry();
        await StartWeekendWhileExtraWaitsForRetry();
        await ResetAtFive();
        await RunSnowBeforeRegionalWatch();
        return new { verified = true, cases = 10, noGameInput = true };
    }

    private static async Task RunSnowBeforeRegionalWatch()
    {
        var events = new ConcurrentQueue<string>();
        var snow = new Probe("snow", events);
        using var daily = new DailySequence(_ => { });
        daily.Add("region", () => new Probe("region", events, complete: true, extra: true).Entry,
            extras: true, afterOtherTasks: true, idleObserver: true);
        daily.Add("snow", () => snow.Entry, afterOtherTasks: true, background: true);
        daily.Add("ordinary", () => new Probe("ordinary", events, complete: true).Entry);
        using var replay = new Replay(daily);
        await replay.Until(() => snow.Decisions > 0, "snow should run after ordinary work");
        await replay.Frames(12);
        Check(events.SequenceEqual(["ordinary:start", "ordinary:saved", "snow:start"]),
            "regional watch must not interrupt snow exploration");
        snow.Complete();
        await replay.Until(() => daily.Completion.IsCompleted, "regional watch should run when snow finishes");
        Check(events.SequenceEqual(["ordinary:start", "ordinary:saved", "snow:start", "snow:saved", "region:start", "region:saved"]),
            "unexpected snow / regional watch order");
    }

    private static async Task KeepRegionalBehindBackgroundWeekendRetry()
    {
        var events = new ConcurrentQueue<string>();
        int attempts = 0;
        var later = new Probe("weekend-retry", events);
        using var daily = new DailySequence(message =>
        {
            if (message.Contains("保留进度，稍后重试", StringComparison.Ordinal)) events.Enqueue("retry");
        }, retryDelay: Qpc.Milliseconds(220));
        // Register the observer first to catch registration-order priority bugs.
        daily.Add("region", () => new Probe("region", events, complete: true, extra: true).Entry,
            extras: true, afterOtherTasks: true, idleObserver: true);
        daily.Add("weekend", () => Interlocked.Increment(ref attempts) == 1 ?
            new Probe("weekend-fail", events, complete: true, fail: true).Entry : later.Entry,
            afterOtherTasks: true, background: true);
        using var replay = new Replay(daily);
        await replay.Until(() => later.Decisions > 0, "weekend should retry before starting an idle observer");
        await replay.Frames(12);
        Check(!events.Contains("region:start") && later.Returns == 0,
            "regional listener should not interrupt a ready or retrying weekend activity");
        later.Complete();
        await replay.Until(() => daily.Completion.IsCompleted, "regional listener did not start after weekend completion");
        Check(events.SequenceEqual(["weekend-fail:start", "retry", "weekend-retry:start",
            "weekend-retry:saved", "region:start", "region:saved"]), "unexpected weekend/retry/region order");
    }

    private static async Task StartWeekendWhileExtraWaitsForRetry()
    {
        var events = new ConcurrentQueue<string>();
        using var daily = new DailySequence(_ => { }, retryDelay: Qpc.Milliseconds(60_000));
        daily.Add("weekend", () => new Probe("weekend", events, complete: true) { InBattle = true }.Entry,
            afterOtherTasks: true, background: true);
        daily.Add("family boss", () => new Probe("boss", events, complete: true, fail: true, extra: true).Entry, extras: true);
        using var replay = new Replay(daily);
        await replay.Until(() => events.Contains("weekend:saved"), "weekend should run while an attempted extra waits for retry");
        Check(!daily.Completion.IsCompleted && events.SequenceEqual(["boss:start", "weekend:start", "weekend:saved"]),
            "the failed extra should remain pending and should not block the weekend");
    }

    private static async Task YieldToUnlimitedWeekend()
    {
        var events = new ConcurrentQueue<string>();
        int open = 0;
        using var daily = new DailySequence(_ => { });
        var regional = new Probe("region", events, extra: true);
        daily.Add("weekend", () => new Probe("weekend", events, complete: true) { InBattle = true }.Entry,
            eligible: () => Volatile.Read(ref open) != 0, afterOtherTasks: true, background: true);
        daily.Add("region", () => regional.Entry, extras: true, afterOtherTasks: true, idleObserver: true);
        daily.Add("ordinary", () => new Probe("ordinary", events, complete: true).Entry);
        using var replay = new Replay(daily);
        await replay.Until(() => regional.Decisions > 0, "regional watch should start while the weekend is closed");
        Volatile.Write(ref open, 1);
        await replay.Until(() => events.Contains("weekend:saved"), "an idle regional watch should not block unlimited weekend");
        Check(regional.Returns == 1 && events.Take(7).SequenceEqual(["ordinary:start", "ordinary:saved",
            "region:start", "region:leave", "region:home", "weekend:start", "weekend:saved"]),
            $"unexpected regional/watch order: {string.Join(", ", events)}");
        await replay.Until(() => regional.Resumes == 1, "regional watch should resume after the weekend returns");
        regional.Complete();
        await replay.Until(() => daily.Completion.IsCompleted, "resumed regional watch did not finish");
    }

    private static async Task WaitForOtherTasks()
    {
        var events = new ConcurrentQueue<string>();
        Probe? extra = null;
        int regionStarts = 0;
        using var daily = new DailySequence(_ => { });
        daily.Add("region", () =>
        {
            Interlocked.Increment(ref regionStarts);
            return new Probe("region", events, complete: true, extra: true).Entry;
        }, extras: true, afterOtherTasks: true);
        daily.Add("extra", () =>
        {
            var activity = new Probe("extra", events, extra: true);
            Volatile.Write(ref extra, activity);
            return activity.Entry;
        }, extras: true);
        daily.Add("ordinary", () => new Probe("ordinary", events, complete: true).Entry);
        using var replay = new Replay(daily);
        await replay.Until(() => Volatile.Read(ref extra)?.Decisions > 0, "extra did not start after ordinary work");
        await replay.Frames(8);
        Check(regionStarts == 0 && extra!.Returns == 0,
            "regional boss started before a continuous extra completed or preempted that extra");
        extra!.Complete();
        await replay.Until(() => daily.Completion.IsCompleted, "regional boss did not start after other work finished");
        await daily.Completion;
        Check(events.SequenceEqual(["ordinary:start", "ordinary:saved", "extra:start", "extra:saved",
            "region:start", "region:saved"]), $"unexpected background order: {string.Join(", ", events)}");
    }

    private static async Task WaitForRetry()
    {
        var events = new ConcurrentQueue<string>();
        int attempts = 0, regionStarts = 0;
        using var daily = new DailySequence(message =>
        {
            if (message.Contains("保留进度，稍后重试", StringComparison.Ordinal)) events.Enqueue("retry");
        }, retryDelay: Qpc.Milliseconds(250));
        daily.Add("region", () =>
        {
            Interlocked.Increment(ref regionStarts);
            return new Probe("region", events, complete: true, extra: true).Entry;
        }, extras: true, afterOtherTasks: true);
        daily.Add("ordinary", () =>
        {
            bool first = Interlocked.Increment(ref attempts) == 1;
            return new Probe(first ? "failed" : "retried", events, complete: true, fail: first).Entry;
        });
        using var replay = new Replay(daily);
        await replay.Until(() => events.Contains("retry"), "ordinary failure was not scheduled for retry");
        await replay.Frames(8);
        Check(regionStarts == 0 || events.Contains("retried:saved"),
            "regional boss bypassed an ordinary task waiting to retry");
        await replay.Until(() => daily.Completion.IsCompleted, "ordinary retry did not unblock regional boss");
        await daily.Completion;
        Check(attempts == 2 && events.SequenceEqual(["failed:start", "retry", "retried:start", "retried:saved",
            "region:start", "region:saved"]), $"unexpected retry order: {string.Join(", ", events)}");
    }

    private static async Task RetryUnopenedActivity()
    {
        var events = new ConcurrentQueue<string>();
        int attempts = 0, regionStarts = 0;
        using var daily = new DailySequence(message =>
        {
            if (message.Contains("保留进度，稍后重试", StringComparison.Ordinal)) events.Enqueue("retry");
        }, retryDelay: Qpc.Milliseconds(250));
        daily.Add("region", () =>
        {
            Interlocked.Increment(ref regionStarts);
            return new Probe("region", events, complete: true, extra: true).Entry;
        }, extras: true, afterOtherTasks: true);
        daily.Add("closed", () =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                events.Enqueue("closed:failed");
                throw new TimeoutException("simulated pre-opening check failure");
            }
            events.Enqueue("closed:checked");
            return null;
        }, eligible: () => false, checkDailyBeforeOpening: true);
        using var replay = new Replay(daily);
        await replay.Until(() => events.Contains("retry"), "pre-opening factory failure was not retried");
        await replay.Frames(8);
        Check(regionStarts == 0 || events.Contains("closed:checked"),
            "regional boss treated a failed pre-opening check as completed");
        await replay.Until(() => daily.Completion.IsCompleted,
            "the unopened activity did not retry before regional boss");
        await daily.Completion;
        Check(attempts == 2 && events.SequenceEqual(["closed:failed", "retry", "closed:checked",
            "region:start", "region:saved"]), $"invalid pre-opening retry order: {string.Join(", ", events)}");
    }

    private static async Task YieldAfterBattle()
    {
        var events = new ConcurrentQueue<string>();
        var start = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.FromHours(8));
        DateTimeOffset now = start;
        Probe? region = null;
        int houseRuns = 0;
        using var daily = new DailySequence(_ => { }, clock: () => now);
        daily.Add("house", () =>
        {
            Interlocked.Increment(ref houseRuns);
            return new Probe("house", events, complete: true).Entry;
        }, recheckAt: start.AddMinutes(1));
        daily.Add("region", () =>
        {
            var activity = new Probe("region", events, extra: true) { InBattle = true };
            Volatile.Write(ref region, activity);
            return activity.Entry;
        }, extras: true, afterOtherTasks: true);
        using var replay = new Replay(daily);
        await replay.Until(() => Volatile.Read(ref region)?.Decisions > 0,
            "a future house deadline blocked regional boss");
        now = start.AddMinutes(1);
        await replay.Frames(12);
        Check(houseRuns == 0 && region!.Returns == 0 && !region.Parked,
            "an expired house deadline interrupted regional boss in battle");
        region!.InBattle = false;
        await replay.Until(() => houseRuns == 1 && region.Resumes == 1,
            "regional boss did not return home, service the deadline and resume");
        region.Complete();
        await replay.Until(() => daily.Completion.IsCompleted, "regional boss did not finish after resuming");
        await daily.Completion;
        Check(events.SequenceEqual(["region:start", "region:leave", "region:home", "house:start", "house:saved",
            "region:resume", "region:saved"]), $"unsafe deadline handoff: {string.Join(", ", events)}");
    }

    private static async Task YieldToNewlyOpenExtra()
    {
        var events = new ConcurrentQueue<string>();
        bool open = false;
        Probe? region = null;
        int extraRuns = 0;
        using var daily = new DailySequence(_ => { });
        daily.Add("extra", () =>
        {
            Interlocked.Increment(ref extraRuns);
            return new Probe("extra", events, complete: true, extra: true).Entry;
        }, extras: true, eligible: () => open);
        daily.Add("region", () =>
        {
            var activity = new Probe("region", events, extra: true) { InBattle = true };
            Volatile.Write(ref region, activity);
            return activity.Entry;
        }, extras: true, afterOtherTasks: true);
        using var replay = new Replay(daily);
        await replay.Until(() => Volatile.Read(ref region)?.Decisions > 0,
            "an unopened extra blocked regional boss");
        open = true;
        await replay.Frames(12);
        Check(extraRuns == 0 && region!.Returns == 0 && !region.Parked,
            "a newly opened extra interrupted regional boss in battle");
        region!.InBattle = false;
        await replay.Until(() => extraRuns == 1 && region.Resumes == 1,
            "regional boss did not yield to a newly opened extra and resume");
        region.Complete();
        await replay.Until(() => daily.Completion.IsCompleted, "regional boss did not finish after the extra");
        await daily.Completion;
        Check(events.SequenceEqual(["region:start", "region:leave", "region:home", "extra:start", "extra:saved",
            "region:resume", "region:saved"]), $"unsafe extra handoff: {string.Join(", ", events)}");
    }

    private static async Task ResetAtFive()
    {
        var events = new ConcurrentQueue<string>();
        var reset = new DateTimeOffset(2026, 11, 28, 5, 0, 0, TimeSpan.FromHours(8));
        DateTimeOffset now = reset.AddSeconds(-1);
        Probe? region = null;
        int dailyRuns = 0, closedChecks = 0, regionStarts = 0;
        using var daily = new DailySequence(_ => { }, clock: () => now, stayOnline: true);
        daily.Add("ordinary", () =>
        {
            Interlocked.Increment(ref dailyRuns);
            return new Probe("ordinary", events, complete: true).Entry;
        });
        daily.Add("closed", () =>
        {
            Interlocked.Increment(ref closedChecks);
            return new Probe("closed", events, park: true).Entry;
        }, eligible: () => false, checkDailyBeforeOpening: true);
        daily.Add("region", () =>
        {
            Interlocked.Increment(ref regionStarts);
            var activity = new Probe("region", events, extra: true) { InBattle = true };
            Volatile.Write(ref region, activity);
            return activity.Entry;
        }, extras: true, afterOtherTasks: true);
        using var replay = new Replay(daily);
        await replay.Until(() => Volatile.Read(ref region)?.Decisions > 0,
            "regional boss did not start after an unopened activity's daily check");
        Probe yesterday = region!;
        Check(dailyRuns == 1 && closedChecks == 1 && regionStarts == 1,
            "regional boss bypassed or repeated the unopened activity's daily check");
        now = reset;
        await replay.Frames(12);
        Check(dailyRuns == 1 && regionStarts == 1 && !yesterday.Disposed && yesterday.Returns == 0,
            "05:00 interrupted an active regional boss battle");
        yesterday.InBattle = false;
        await replay.Until(() => regionStarts == 2 && Volatile.Read(ref region) is { Decisions: > 0 } current &&
            !ReferenceEquals(current, yesterday),
            "05:00 did not rerun daily checks before restarting regional boss");
        await replay.Frames(8);
        Check(yesterday.Disposed && dailyRuns == 2 && closedChecks == 2 && regionStarts == 2 &&
            !daily.Completion.IsCompleted && events.SequenceEqual([
                "ordinary:start", "ordinary:saved", "closed:start", "closed:checked", "region:start",
                "ordinary:start", "ordinary:saved", "closed:start", "closed:checked", "region:start"]),
            $"unexpected daily reset: {string.Join(", ", events)}");
    }

    private sealed class Probe(string name, ConcurrentQueue<string> events, bool complete = false,
        bool fail = false, bool extra = false, bool park = false) : IFramePolicy, IActivityCheckpoint, IDisposable
    {
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool leaving;
        public bool InBattle { get; set; }
        public bool Disposed { get; private set; }
        public int Decisions { get; private set; }
        public int Returns { get; private set; }
        public int Resumes { get; private set; }
        public bool CanYield => !InBattle && !leaving && !Parked;
        public bool IsExtra => extra;
        public bool Parked { get; private set; }
        public DailySequence.Entry Entry
        {
            get
            {
                events.Enqueue(name + ":start");
                return new(this, this, completion.Task, () => events.Enqueue(name + ":saved"));
            }
        }
        public void Complete() => completion.TrySetResult();
        public void ReturnToHome()
        {
            Check(!InBattle, "regional boss was asked to yield in battle");
            Returns++;
            leaving = true;
            events.Enqueue(name + ":leave");
        }
        public void Resume()
        {
            Parked = leaving = false;
            Resumes++;
            events.Enqueue(name + ":resume");
        }
        public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels) { }
        public void Decide(FrameStamp stamp, TouchLoop touch)
        {
            Decisions++;
            if (leaving && !Parked)
            {
                Parked = true;
                events.Enqueue(name + ":home");
            }
            else if (park && !Parked)
            {
                Parked = true;
                events.Enqueue(name + ":checked");
            }
            else if (complete)
            {
                if (fail) completion.TrySetException(new TimeoutException("simulated daily failure"));
                else Complete();
            }
        }
        public void Dispose() => Disposed = true;
    }

    private sealed class Replay(DailySequence daily) : IDisposable
    {
        private sealed class NoInput : ITouchDevice
        {
            public bool TryDown(int finger, int x, int y, long deadline, out long started) =>
                throw new InvalidOperationException("Scheduling replay must not send game input.");
            public void Up(int finger) { }
        }
        private readonly TouchLoop touch = new(new NoInput());
        private long sequence;
        public async Task Until(Func<bool> condition, string message)
        {
            long deadline = Qpc.Now + Qpc.Milliseconds(4000);
            while (!condition() && Qpc.Now < deadline) await Frames(1);
            Check(condition(), message);
        }
        public async Task Frames(int count)
        {
            await touch.Initialized.WaitAsync(TimeSpan.FromSeconds(2));
            for (int i = 0; i < count; i++)
            {
                Check(touch.TryStamp(++sequence, out var frame), "scheduling replay was paused");
                daily.Recognize(frame, ReadOnlySpan<byte>.Empty);
                if (touch.IsCurrent(frame)) daily.Decide(frame, touch);
                Check(touch.Fault is null, $"scheduling replay input fault: {touch.Fault}");
                await Task.Delay(2);
            }
        }
        public void Dispose() => touch.Dispose();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
