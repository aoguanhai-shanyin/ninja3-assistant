using System.Text;
using System.Text.Json;

namespace Ninja3Worker;

internal static class ProtocolOutputReplay
{
    private sealed class StalledWriter : StringWriter
    {
        public readonly ManualResetEventSlim Entered = new();
        public readonly ManualResetEventSlim Release = new();
        public int Flushes;
        public override void WriteLine(string? value)
        {
            Entered.Set();
            Release.Wait();
            base.WriteLine(value);
        }
        public override void Flush() => Flushes++;
    }

    private sealed class ClosedPipe : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
        public override void WriteLine(string? value) => throw new IOException("closed pipe");
    }

    private static void VerifyDroppedDebugHits()
    {
        var stalled = new StalledWriter();
        var output = new ProtocolWriter(stalled);
        output.Publish("state", "running");
        try
        {
            if (!stalled.Entered.Wait(3000)) throw new TimeoutException("The writer did not start.");
            for (int i = 0; i < 32; i++) output.Publish("count", i);
            var debug = Task.Run(() =>
            {
                for (int i = 0; i < 1000; i++)
                {
                    output.Publish("hayabusa_hit", i);
                    output.Publish("boss_profile_timing", i);
                }
            });
            if (!debug.Wait(2000) || output.Queued != 32)
                throw new InvalidDataException("Optional hit events blocked or displaced mandatory replies.");
        }
        finally
        {
            stalled.Release.Set();
            output.Complete();
        }
        if (stalled.ToString().Contains("hayabusa_hit", StringComparison.Ordinal) ||
            stalled.ToString().Contains("boss_profile_timing", StringComparison.Ordinal))
            throw new InvalidDataException("Hit events must be dropped when mandatory replies fill the queue.");
    }

    public static object Verify()
    {
        var stalled = new StalledWriter();
        var output = new ProtocolWriter(stalled);
        output.Publish("screenshot", new string('x', 1024 * 1024));
        int queued;
        try
        {
            if (!stalled.Entered.Wait(3000)) throw new TimeoutException("The writer did not start.");
            var producers = Task.Run(() =>
            {
                FrameEvents(2000);
                output.Publish("count", 2000);
                output.Publish("state", "paused");
                FrameEvents(3000);
                output.Publish("combat-timing", 1);
                output.Publish("error", "test");
                output.Publish("state", "stopped");
                output.Publish("finished", "");
            });
            if (!producers.Wait(2000)) throw new TimeoutException("The frame producer waited for stdout.");
            queued = output.Queued;
            if (queued > 33) throw new InvalidDataException($"Unbounded protocol queue: {queued}.");
        }
        finally
        {
            stalled.Release.Set();
            output.Complete();
        }
        using var lines = new StringReader(stalled.ToString());
        List<string> reliable = [];
        long kills = 0;
        while (lines.ReadLine() is { } line)
        {
            using var doc = JsonDocument.Parse(line);
            string name = doc.RootElement.GetProperty("event").GetString()!;
            var value = doc.RootElement.GetProperty("value");
            if (name == "kill") kills += value.GetInt32();
            else if (name == "state") reliable.Add($"{value.GetString()}:{kills}");
            else if (name is not ("status" or "training" or "metrics"))
                reliable.Add($"{name}:{kills}");
        }
        if (!reliable.SequenceEqual(["screenshot:0", "count:2000", "paused:2000", "combat-timing:5000",
            "error:5000", "stopped:5000", "finished:5000"]) || stalled.Flushes == 0)
            throw new InvalidDataException($"Protocol ordering or flush failed: {string.Join(", ", reliable)}.");
        VerifyDroppedDebugHits();
        var broken = new ProtocolWriter(new ClosedPipe());
        broken.Publish("finished", "");
        try { broken.Complete(); }
        catch (IOException error) when (error.InnerException is IOException)
        {
            return new { verified = true, kills, queued, stalled.Flushes, reliable, hitBackpressure = true,
                bossProfileTimingBackpressure = true, brokenPipe = true };
        }
        throw new InvalidDataException("Protocol writer did not report its broken pipe.");

        void FrameEvents(int count)
        {
            for (int i = 0; i < count; i++)
            {
                output.Publish("status", i.ToString());
                output.Publish("kill", 1);
                output.Publish("training", "battle");
            }
        }
    }
}
