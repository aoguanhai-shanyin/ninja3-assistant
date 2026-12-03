namespace Ninja3Worker;

internal static class HayabusaTimedTouchReplay
{
    public static async Task<object> Verify()
    {
        var first = HayabusaTeachingDodge.GroundSlam1;
        var second = HayabusaTeachingDodge.GroundSlam2;
        await Run(first, "complete", 23, 4567, [4, 9, 14, 19]);
        await Run(second, "complete", 31, 7817, [2, 4, 8, 13, 17, 21, 25, 30]);
        await Run(HayabusaTeachingDodge.Shuriken4, "complete", 20, 8000, [1, 2, 5, 8, 11, 14, 17, 20]);
        await Run(first, "revoke", 23, 4567, [4, 9, 14, 19]);
        await Run(first, "pause", 23, 4567, [4, 9, 14, 19]);
        return new { passed = true, first = new { spanMs = 4567, presses = 23, releases = 23 },
            second = new { spanMs = 7784, presses = 31, releases = 31 },
            shuriken = new { spanMs = 6450, presses = 20, releases = 20 }, revokedAfterFirst = true, pausedAfterFirst = true };
    }

    private static async Task Run(HayabusaTeachingDodge plan, string scenario, int presses, int lastOffset, int[] leftIndices)
    {
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        var first = Frame();
        var controls = new HayabusaDodgeControls(false);
        var steps = plan.Steps;
        if (steps.Length != presses || steps[^1].OffsetMs != lastOffset)
            throw new InvalidDataException($"按键列表与教学录像不符。{plan.Name}。");

        var dodge = new HayabusaTimedDodge();
        long anchor = Qpc.Now + Qpc.Milliseconds(60);
        dodge.Start(first, 1, anchor, steps);
        var receipts = new List<Task<bool>>();
        var deliveries = new List<(HayabusaTimedTap Tap, TouchDownTiming Down)>();
        while (dodge.Active)
        {
            Check(Qpc.Now < anchor + Qpc.Milliseconds(lastOffset + 500), "timeline did not finish");
            var frame = Frame();
            if (dodge.Next(frame, 1, Qpc.Now) is { } tap)
            {
                var point = controls.DodgeMove(tap.Move).Point!.Value;
                var pressed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var timing = new TouchDownTiming();
                Check(tap.Submit(frame, point, touch, pressed, timing), "touch plan was rejected");
                dodge.Submitted(tap, pressed.Task);
                receipts.Add(pressed.Task);
                deliveries.Add((tap, timing));
                if (receipts.Count == 2 && scenario != "complete")
                {
                    Check(Qpc.Now < tap.Due && receipts[0].IsCompletedSuccessfully && receipts[0].Result,
                        "second press must be pending after the first SDK receipt");
                    if (scenario == "revoke")
                    {
                        dodge.Cancel();
                        Check(touch.Revoke(Frame(), 5), "could not revoke the queued press");
                    }
                    else
                    {
                        await touch.Pause();
                        Check(touch.Resume(), "could not resume after the release barrier");
                        Check(dodge.Next(Frame(), 1, Qpc.Now) is null && !dodge.Active,
                            "resuming revived the previous timeline");
                    }
                    Check(!await pressed.Task.WaitAsync(TimeSpan.FromSeconds(2)), "cancelled press reached SDK");
                    Check(timing.Started == 0, "cancelled press reported a hardware time");
                    Check(!tap.Submit(frame, point, touch, new()), "a cancelled frame was admitted again");
                    await Task.Delay(180); // Covers the entire 100 ms lookahead and 60 ms down/release window.
                    Check(device.Presses.SequenceEqual([new ScreenPoint(1090, 630)]) && device.UpCount == 1,
                        "unexpected contacts after cancellation");
                    return;
                }
            }
            await Task.Delay(6);
        }

        Check(scenario == "complete" && receipts.Count == steps.Length && receipts.All(t => t.IsCompletedSuccessfully && t.Result),
            "the full teaching sequence did not reach the SDK");
        Check(deliveries.All(sample => sample.Down.Started >= sample.Tap.Due && sample.Down.Started <= sample.Tap.Deadline),
            "reported hardware time was outside the press window");
        var expected = Enumerable.Range(1, presses).Select(i => new ScreenPoint(leftIndices.Contains(i) ? 190 : 1090, 630));
        Check(device.Presses.SequenceEqual(expected), "recorded button order disagrees with teaching");
        Check(SpinWait.SpinUntil(() => Volatile.Read(ref device.UpCount) == presses, 1000), "a contact was left held");

        FrameStamp Frame() => touch.TryStamp(++sequence, out var stamp) ? stamp :
            throw new InvalidOperationException("Touch loop is paused.");
        void Check(bool condition, string reason)
        {
            if (!condition) throw new InvalidDataException($"Ground slam replay ({scenario}): {reason} ({device.DownCount} presses, {device.UpCount} releases).");
        }
    }
}
