using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Ninja3Worker;

internal sealed class RunDiagnostics(string directory, string assets, Action<string> report) : IAsyncDisposable
{
    internal readonly record struct Match(string Name, double Minimum, double? Score, ScreenPoint? Point);
    private readonly record struct Press(long Sequence, long Generation, int Finger, int X, int Y, long Dispatched);
    private readonly record struct Message(long At, string Text);
    private sealed record Incident(string Profile, object Evidence, List<IncidentReplay.Image> Frames);

    internal sealed class Matches
    {
        private readonly Match[] tail = new Match[16];
        private int count;
        public void Reset() => count = 0;
        public void Record(string name, double minimum, double? score, ScreenPoint? point)
        {
            tail[count++ % tail.Length] = new(name, minimum,
                score is { } value && double.IsFinite(value) ? value : null, point);
        }
        public Match[] Snapshot() => Enumerable.Range(Math.Max(0, count - tail.Length), Math.Min(count, tail.Length))
            .Select(i => tail[i % tail.Length]).ToArray();
    }

    [ThreadStatic] internal static Matches? FrameMatches;
    internal Func<(string? Label, object? Policy, string? Hint)>? Context { get; set; }
    private readonly Queue<Press> presses = new(24);
    private readonly Queue<Message> messages = new(20);
    private string? reason;
    private string? taskLabel;
    private string? version;
    private long lastSample, lastIncident, recoveries, attempts, saved, errors, suppressed;
    private int resolved;
    private IncidentReplay.Image? before;
    private Incident? pending;
    private Task writing = Task.CompletedTask;

    internal static string PathFor(string folder, int index)
    {
        string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)).ToUpperInvariant())))[..12];
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Ninja3Assistant", "incidents", $"{index}-{id}");
    }

    internal object Metrics() => new
    {
        task = Volatile.Read(ref taskLabel), attempts = Interlocked.Read(ref attempts),
        recoveries = Interlocked.Read(ref recoveries), saved = Interlocked.Read(ref saved),
        errors = Interlocked.Read(ref errors), suppressed = Interlocked.Read(ref suppressed)
    };

    internal void CaptureStatus(string text)
    {
        Status(text);
        report(text);
    }

    internal void Status(string text)
    {
        if (text.Length > 400) text = text[..400];
        lock (messages)
        {
            if (messages.Count == 20) messages.Dequeue();
            messages.Enqueue(new(Qpc.Now, text));
        }
        if (text.StartsWith("自动恢复 · ", StringComparison.Ordinal))
            Interlocked.Increment(ref attempts);
        else if (text.StartsWith("恢复成功 · ", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref recoveries);
            Interlocked.Exchange(ref resolved, 1);
            return;
        }
        else if (!text.StartsWith("恢复失败 · ", StringComparison.Ordinal) &&
            !text.Contains(" · 保留进度，稍后重试", StringComparison.Ordinal) &&
            !text.Contains(" · 本次暂缓，领取进度保留", StringComparison.Ordinal)) return;
        Interlocked.CompareExchange(ref reason, text, null);
    }

    internal void Pressed(FrameStamp frame, int finger, TouchStep step, long dispatched)
    {
        lock (presses)
        {
            if (presses.Count == 24) presses.Dequeue();
            presses.Enqueue(new(frame.Sequence, frame.Generation, finger, step.X, step.Y, dispatched));
        }
    }

    // Called on the recognition thread before returning the frame buffer to its pool.
    // The normal path reuses one 720p buffer. No encoding, disk I/O or unbounded work queue.
    internal void Observe(FrameStamp frame, byte[] pixels, Func<object> metrics, string? fault = null)
    {
        string? trigger = fault ?? Interlocked.Exchange(ref reason, null);
        long now = frame.CapturedAt;
        if (pending is { } open)
        {
            if (trigger is not null || Volatile.Read(ref resolved) != 0 ||
                now - lastIncident >= Qpc.Milliseconds(5_000))
            {
                open.Frames.Add(new("after.png", frame, (byte[])pixels.Clone()));
                Submit(open);
                pending = null;
            }
            return;
        }
        if (trigger is null && before is not null && now - lastSample < Qpc.Milliseconds(2_000)) return;
        var context = Context?.Invoke() ?? default;
        if (context.Label is not null && context.Label != taskLabel)
        {
            Volatile.Write(ref taskLabel, context.Label);
            version = null;
        }
        if (context.Policy is not null) version = ActivityPlugins.VersionOf(context.Policy);

        if (trigger is null)
        {
            byte[] buffer = before?.Pixels ?? GC.AllocateUninitializedArray<byte>(FrameLoop.BufferSize);
            pixels.CopyTo(buffer, 0);
            before = new("before.png", frame, buffer);
            lastSample = now;
            return;
        }
        if (!writing.IsCompleted || fault is null && lastIncident != 0 && now - lastIncident < Qpc.Milliseconds(30_000))
        {
            Interlocked.Increment(ref suppressed);
            return;
        }
        lastIncident = now;
        Interlocked.Exchange(ref resolved, 0);
        Message[] history;
        Press[] touches;
        lock (messages) history = messages.ToArray();
        lock (presses) touches = presses.ToArray();
        var evidence = new
        {
            time = DateTimeOffset.UtcNow.ToString("O"), frequency = Stopwatch.Frequency, reason = trigger,
            task = taskLabel, strategy = version, hint = context.Hint, history, touches,
            matches = FrameMatches?.Snapshot(), metrics = metrics()
        };
        var images = new List<IncidentReplay.Image>(3);
        if (before is { } sample && now - sample.Stamp.CapturedAt <= Qpc.Milliseconds(12_000)) images.Add(sample);
        before = null;
        images.Add(new("trigger.png", frame, (byte[])pixels.Clone()));
        pending = new(IncidentReplay.Profile(taskLabel ?? trigger), evidence, images);
    }

    internal void Fault(string description, Func<object> metrics)
    {
        // After the loops have stopped the last sample can still diagnose device failures.
        if (before is { } sample && pending is null)
        {
            before = null;
            Observe(sample.Stamp, sample.Pixels, metrics, description);
        }
    }

    private void Submit(Incident incident)
    {
        Message[] outcome;
        lock (messages) outcome = messages.ToArray();
        writing = Task.Run(() =>
        {
            try
            {
                Directory.CreateDirectory(directory);
                string path = Path.Combine(directory, $"incident-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}.n3case");
                string temporary = path + ".tmp";
                try
                {
                    using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        IncidentReplay.Write(output, assets, incident.Profile,
                            new { trigger = incident.Evidence, outcome }, incident.Frames);
                    File.Move(temporary, path);
                }
                finally { File.Delete(temporary); }
                Interlocked.Increment(ref saved);
                Trim(directory);
                report("异常回放已保存至 " + path);
            }
            catch (Exception error)
            {
                Interlocked.Increment(ref errors);
                report("异常回放保存失败 · " + error.GetType().Name);
            }
        });
    }

    internal static void Trim(string path, int keep = 10, long bytes = 64L * 1024 * 1024)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return;
        var cases = new DirectoryInfo(path).EnumerateFiles("incident-*.n3case")
            .Where(f => (f.Attributes & FileAttributes.ReparsePoint) == 0 &&
                f.Name.Split('-') is ["incident", { Length: 8 }, { Length: 9 }, var suffix] &&
                Guid.TryParseExact(Path.GetFileNameWithoutExtension(suffix), "N", out _))
            .OrderByDescending(f => f.Name, StringComparer.Ordinal).ToArray();
        long total = 0;
        for (int i = 0; i < cases.Length; i++)
        {
            total += cases[i].Length;
            if (i >= keep || total > bytes) cases[i].Delete();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (pending is { } last) Submit(last);
        await writing.ConfigureAwait(false);
    }
}
