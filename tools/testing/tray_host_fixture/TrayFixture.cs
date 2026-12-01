using System.Text;

namespace Ninja3Assistant;

internal static class TrayFixture
{
    private static async Task<int> Main(string[] args)
    {
        if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "Ninja3Worker", StringComparison.OrdinalIgnoreCase))
            return FakeWorker();
        return await DriveAsync(args);
    }

    private static int FakeWorker()
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.WriteLine("""{"event":"window-ready","value":true}""");
        Console.WriteLine("""{"event":"status","value":"TRAY_FIXTURE_RUNNING"}""");
        Console.WriteLine("""{"event":"metrics","value":{"recognitionHz":19.5,"touch":{"executed":4}}}""");
        using var heartbeat = new CancellationTokenSource();
        var pulse = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            try
            {
                while (await timer.WaitForNextTickAsync(heartbeat.Token))
                    Console.WriteLine("""{"event":"metrics","value":{"recognitionHz":19.5,"touch":{"executed":4}}}""");
            }
            catch (OperationCanceledException) { }
        });
        while (Console.ReadLine() is { } input)
        {
            if (input.Contains("pause", StringComparison.Ordinal))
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
                var unchangedSnapshot = await AssistantHostPipe.CallAsync(new("snapshot"));
                var unchanged = await AssistantHostPipe.CallAsync(new("snapshot", KnownRevision: unchangedSnapshot.Revision));
                if (unchanged.Revision == unchangedSnapshot.Revision && unchanged.Sessions is not null) return 2;
                Console.WriteLine(run.Pid);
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
                if (incremental.Sessions?.Single().Log?.Last().Contains("已暂停") != true || paused.Pid != pid) return 4;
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
