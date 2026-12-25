using System.Text;
using System.Text.Json;

namespace Ninja3Assistant;

internal static class TrayFixture
{
    private const string TouchInput = "x: 60, y: 50, width: 1280, height: 720, rotation: 90.000000, product_major: 0";
    private const string TouchOutput = "after convert, x_point: 670, y_point: 60";
    private const string RawMessage = "TRAY_FIXTURE_NATIVE_ONLY";

    private static async Task<int> Main(string[] args)
    {
        if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "Ninja3Worker", StringComparison.OrdinalIgnoreCase))
            return FakeWorker(args.Contains("--fixture-combat"));
        return await DriveAsync(args);
    }

    private static int FakeWorker(bool combat)
    {
        int count = 1, target = 60;
        void Sample()
        {
            string mode = combat ? "combat" : "work";
            const string sample =
                """{"event":"metrics","value":{"recognitionHz":12,"targetCaptureHz":TARGET,""" +
                """ "live":{"captureHz":20,"recognitionHz":19.5,"cpuPercent":3.4,"memoryMiB":286,"count":COUNT,"context":"MODE"},""" +
                """ "diagnostics":{"task":"模拟任务","attempts":2,"recoveries":1,"saved":2},"capture":{"p95Ms":3},""" +
                """ "inferenceWait":{"p95Ms":1},"inference":{"p95Ms":5},"decision":{"p95Ms":2},""" +
                """ "touch":{"executed":4,"sdk":{"p95Ms":2},"immediateLatency":{"p95Ms":11,"p99Ms":16}}}}""";
            string json = sample.Replace("MODE", mode).Replace("TARGET", target.ToString()).Replace("COUNT", count.ToString());
            Console.WriteLine(json);
        }
        Console.OutputEncoding = Encoding.UTF8;
        Console.Error.WriteLine(TouchInput);
        Console.Error.WriteLine(TouchOutput);
        Console.Error.WriteLine(RawMessage);
        Console.Error.WriteLine("""{"event":"status","value":"TRAY_FIXTURE_STDERR_JSON"}""");
        Console.WriteLine("""{"event":"window-ready","value":true}""");
        Console.WriteLine("""{"event":"diagnostic","value":"TRAY_FIXTURE_RECOVERY"}""");
        Console.WriteLine("""{"event":"error","value":"TRAY_FIXTURE_ERROR"}""");
        Console.WriteLine("""{"event":"status","value":"TRAY_FIXTURE_RUNNING"}""");
        Sample();
        using var heartbeat = new CancellationTokenSource();
        var pulse = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            try
            {
                while (await timer.WaitForNextTickAsync(heartbeat.Token))
                    Sample();
            }
            catch (OperationCanceledException) { }
        });
        while (Console.ReadLine() is { } input)
        {
            if (input.Contains("frame-budget", StringComparison.Ordinal))
            {
                using var command = JsonDocument.Parse(input);
                count = command.RootElement.GetProperty("count").GetInt32();
                int battles = command.RootElement.GetProperty("battles").GetInt32();
                target = combat ? 60 : 60 / (count + battles);
                Sample();
            }
            else if (input.Contains("pause", StringComparison.Ordinal))
                Console.WriteLine("""{"event":"state","value":"paused"}""");
            else if (input.Contains("resume", StringComparison.Ordinal))
                Console.WriteLine("""{"event":"state","value":"running"}""");
            else if (input.Contains("stop", StringComparison.Ordinal))
            {
                heartbeat.Cancel();
                pulse.GetAwaiter().GetResult();
                Console.WriteLine("""{"event":"kill","value":7}""");
                Console.WriteLine("""{"event":"metrics","value":{"recognitionHz":11.25,"touch":{"executed":9}}}""");
                Console.WriteLine("""{"event":"state","value":"stopped"}""");
                return 0;
            }
        }
        heartbeat.Cancel();
        pulse.GetAwaiter().GetResult();
        return 99;
    }

    private static async Task<int> DriveAsync(string[] args)
    {
        // Never send even a test start/stop to a real Worker installation.
        using var original = File.OpenRead(Environment.ProcessPath!);
        using var fake = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "worker", "Ninja3Worker.exe"));
        if (!System.Security.Cryptography.SHA256.HashData(original).AsSpan()
            .SequenceEqual(System.Security.Cryptography.SHA256.HashData(fake)))
            throw new InvalidOperationException("Use a disposable package with the fake Worker.");
        const string key = "tray-fixture|9000";
        async Task<AssistantSession> WaitForAsync(Func<AssistantSession, bool> test)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            while (!timeout.IsCancellationRequested)
            {
                var result = await AssistantHostPipe.CallAsync(new("snapshot"));
                AssistantSession? session = result.Sessions?.SingleOrDefault(s => s.Key == key);
                if (session is not null && test(session)) return session;
                await Task.Delay(40, timeout.Token);
            }
            throw new InvalidOperationException("Fixture state not reached.");
        }
        switch (args.Single())
        {
            case "start":
                await AssistantHostPipe.CallAsync(new("start", key, "run", ["--mode", "run"],
                    Path.Combine(AppContext.BaseDirectory, "no-mumu"), 9000, "Tray fixture", InitialCompleted: 2));
                var run = await WaitForAsync(s => s.Pid > 0 && !s.WaitingForGameWindow && s.Rate == 19.5 && s.Completed == 2);
                if (run.Performance is not { Input95: 11, Input99: 16, MemoryMiB: 286, Recovered: 1 }) return 7;
                var unchangedSnapshot = await AssistantHostPipe.CallAsync(new("snapshot"));
                var unchanged = await AssistantHostPipe.CallAsync(new("snapshot", KnownRevision: unchangedSnapshot.Revision));
                if (unchanged.Revision == unchangedSnapshot.Revision && unchanged.Sessions is not null) return 2;
                Console.WriteLine(run.Pid);
                break;
            case "multiple":
                const string otherKey = "tray-fixture|9001";
                await AssistantHostPipe.CallAsync(new("start", otherKey, "run", ["--mode", "run", "--fixture-combat"],
                    Path.Combine(AppContext.BaseDirectory, "no-mumu"), 9001, "Tray fixture 2"));
                try
                {
                    await WaitForAsync(s => s.Performance is { Active: 2, TargetHz: 20 });
                    var other = (await AssistantHostPipe.CallAsync(new("snapshot"))).Sessions!.Single(s => s.Key == otherKey);
                    if (other.Performance is not { Context: "combat", TargetHz: 60 }) return 8;
                    await AssistantHostPipe.CallAsync(new("command", Key: otherKey, Command: "pause", ExpectedPid: other.Pid));
                    await WaitForAsync(s => s.Performance is { Active: 1, TargetHz: 60 });
                    await AssistantHostPipe.CallAsync(new("command", Key: otherKey, Command: "resume", ExpectedPid: other.Pid));
                    await WaitForAsync(s => s.Performance is { Active: 2, TargetHz: 20 });
                }
                finally
                {
                    var second = (await AssistantHostPipe.CallAsync(new("snapshot"))).Sessions!.Single(s => s.Key == otherKey);
                    await AssistantHostPipe.CallAsync(new("command", Key: otherKey, Command: "stop", ExpectedPid: second.Pid));
                }
                await WaitForAsync(s => s.Performance is { Active: 1, TargetHz: 60 });
                Console.WriteLine("multi-instance-ok");
                break;
            case "pause-resume":
                var existing = await WaitForAsync(s => s.Pid > 0);
                int pid = existing.Pid;
                try
                {
                    await AssistantHostPipe.CallAsync(new("command", Key: key, Command: "pause", ExpectedPid: pid + 1));
                    return 3;
                }
                catch (IOException) { }
                await AssistantHostPipe.CallAsync(new("command", Key: key, Command: "pause", ExpectedPid: pid));
                var paused = await WaitForAsync(s => s.Paused);
                var incremental = await AssistantHostPipe.CallAsync(new("snapshot", KnownRevision: existing.Revision));
                if (incremental.Sessions?.Single(s => s.Key == key).Log?.Last().Contains("已暂停") != true || paused.Pid != pid) return 4;
                await AssistantHostPipe.CallAsync(new("command", Key: key, Command: "resume", ExpectedPid: pid));
                var resumed = await WaitForAsync(s => !s.Paused && s.Pid == pid && s.Revision > paused.Revision);
                Console.WriteLine(resumed.Pid);
                break;
            case "stop":
                var running = await WaitForAsync(s => s.Pid > 0);
                await AssistantHostPipe.CallAsync(new("command", Key: key, Command: "stop", ExpectedPid: running.Pid));
                var stopped = await WaitForAsync(s => s.Pid == 0 && s.State == "未运行");
                if (stopped.Rate != 11.25 || stopped.Clicks != 9 || stopped.Completed != 9 ||
                    stopped.Log?.Last().Contains("任务已结束") != true) return 5;
                // Both pipes have reached EOF. Even a JSON-looking line on stderr must stay out of the UI.
                string log = string.Join('\n', stopped.Log);
                if (log.Contains(TouchInput) || log.Contains(TouchOutput) || log.Contains(RawMessage) ||
                    log.Contains("TRAY_FIXTURE_STDERR_JSON") || !log.Contains("TRAY_FIXTURE_RECOVERY") ||
                    !log.Contains("任务异常：TRAY_FIXTURE_ERROR") || !log.Contains("TRAY_FIXTURE_RUNNING")) return 9;
                Console.WriteLine("terminal-state-ok");
                break;
            case "exit":
                await AssistantHostPipe.CallAsync(new("exit"), timeoutMs: 19000);
                break;
            default: return 6;
        }
        return 0;
    }
}
