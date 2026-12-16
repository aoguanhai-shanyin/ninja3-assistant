using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Ninja3Assistant;

// Only this process owns the worker pipes. Closing WinUI never closes a Worker's stdin.
internal sealed class WorkerSupervisor
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Session> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _executable;
    private readonly string _workingDirectory;
    private bool _exiting;
    private long _revision;
    private static readonly ConditionalWeakTable<Process, SemaphoreSlim> InputLocks = new();
    private readonly record struct Share(int Slot, int Count, int Battles);

    internal WorkerSupervisor(string executable, string workingDirectory)
    {
        _executable = executable;
        _workingDirectory = workingDirectory;
    }

    private sealed class Session(string key, string folder, int index, string name)
    {
        internal Process? Process;
        internal string Mode = "", State = "未运行", Status = "可以启动当前实例。", Device = "识别设备：尚未检测", Probe = "";
        internal bool Paused, Stopping, Waiting;
        internal int Completed;
        internal double? Rate, Interval;
        internal long? Clicks = 0;
        internal RuntimeStats? Performance;
        internal Share Assigned = new(0, 1, 0);
        internal long Revision, LogRevision;
        internal bool LogDirty;
        internal readonly Queue<string> Log = new(100);

        internal AssistantSession Snapshot(long knownRevision) => new(key, folder, index, name, Process?.Id ?? 0, Mode,
            Paused, Stopping, Waiting, Completed, State, Status, Device, Probe, Rate, Clicks, Interval,
            LogRevision > knownRevision ? Log.ToArray() : null, Revision, Performance);

        internal void Message(string text)
        {
            Status = text;
            AddLog(text);
        }

        internal void AddLog(string text)
        {
            LogDirty = true;
            if (Log.Count == 100) Log.Dequeue();
            Log.Enqueue(DateTime.Now.ToString("HH:mm:ss") + "  " + (text.Length > 1024 ? text[..1024] + "…" : text));
        }
    }

    internal AssistantResponse Snapshot(long knownRevision)
    {
        lock (_gate) return new(Sessions: _revision == knownRevision ? null :
            _sessions.Values.Where(s => s.Revision > knownRevision).Select(s => s.Snapshot(knownRevision)).ToArray(), Revision: _revision);
    }

    internal AssistantResponse Start(AssistantRequest request)
    {
        if (request is not { Key: { Length: > 0 } key, Folder: { Length: > 0 } folder,
                             Name: { } name, Arguments: { Length: > 0 and <= 128 } args } ||
            request.Mode is not ("run" or "probe" or "hayabusa-debug"))
            return new("启动参数不完整。");
        Session session;
        Process process;
        lock (_gate)
        {
            if (_exiting) return new("助手正在退出。");
            if (!_sessions.TryGetValue(key, out var found))
                _sessions[key] = found = new Session(key, folder, request.Index, name) { Completed = Math.Max(0, request.InitialCompleted) };
            session = found;
            if (session.Process is not null) return new("此实例的任务尚未退出。");
            var info = new ProcessStartInfo(_executable)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = _workingDirectory,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            foreach (string arg in args) info.ArgumentList.Add(arg);
            process = Process.Start(info) ?? throw new InvalidOperationException("无法启动运行组件。");
            session.Process = process;
            session.Mode = request.Mode;
            session.Waiting = request.Mode == "run";
            session.Stopping = session.Paused = false;
            session.Rate = session.Interval = null;
            session.Performance = null;
            session.Assigned = new(0, 1, 0);
            session.Clicks = 0;
            session.State = request.Mode == "probe" ? "正在检测" : "正在启动";
            if (request.Mode == "probe") session.Probe = "正在检查连接…";
            session.Message(request.Mode switch
            {
                "probe" => "正在检查模拟器连接和识别设备…",
                "hayabusa-debug" => "场景调试：仅观察所选实例，不发送战斗动作…",
                _ => "正在连接模拟器并初始化识别…"
            });
            Commit(session);
        }
        _ = ObserveAsync(session, process);
        return new();
    }

    private async Task ObserveAsync(Session session, Process process)
    {
        async Task ReadAsync(StreamReader reader, bool stderr)
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                lock (_gate)
                {
                    if (!ReferenceEquals(session.Process, process)) return;
                    var previous = session.Performance;
                    bool paused = session.Paused;
                    if (stderr) session.AddLog("运行组件：" + line);
                    else if (!Apply(session, line)) continue;
                    Commit(session);
                    if (paused != session.Paused || previous?.Context != session.Performance?.Context ||
                        session.Assigned == default && !ReferenceEquals(previous, session.Performance))
                        Balance();
                }
            }
        }

        int code = -1;
        Task stdout = ReadAsync(process.StandardOutput, false), stderr = ReadAsync(process.StandardError, true);
        try
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            code = process.ExitCode;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
            lock (_gate) session.AddLog("运行组件已中断：" + error.Message);
        }
        finally
        {
            lock (_gate)
            {
                session.Process = null;
                session.Stopping = session.Paused = session.Waiting = false;
                session.State = code == 0 ? "未运行" : "异常退出";
                if (code != 0)
                {
                    if (session.Mode == "probe") session.Probe = "连接检查组件已退出，代码：" + code;
                    session.Message("运行组件已退出，代码：" + code);
                }
                else if (session.Mode is "run" or "hayabusa-debug") session.Message("任务已结束。");
                Commit(session);
                Balance();
                process.Dispose();
            }
        }
    }

    // Stable slots spread slow work frames across the interval instead of waking
    // every emulator together. Never send the extension to a legacy Worker.
    private void Balance()
    {
        if (_exiting) return;
        var active = _sessions.Values.Where(s => s is
            { Process: not null, Mode: "run", Paused: false, Stopping: false, Performance.Context: not null }).ToArray();
        int battles = active.Length > 1 ? active.Count(s => s.Performance!.Context == "combat") : 0;
        for (int i = 0; i < active.Length; i++)
        {
            var session = active[i];
            var next = new Share(i, active.Length, battles);
            if (session.Assigned == next) continue;
            session.Assigned = next;
            _ = AllocateAsync(session, session.Process!, next);
        }
    }

    private async Task AllocateAsync(Session session, Process process, Share share)
    {
        await Task.Yield();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            string line = FormattableString.Invariant(
                $"{{\"command\":\"frame-budget\",\"slot\":{share.Slot},\"count\":{share.Count},\"battles\":{share.Battles}}}");
            await WriteLineAsync(process, line, timeout.Token, StillCurrent).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException)
        {
            lock (_gate)
            {
                if (!StillCurrent()) return;
                session.Assigned = default;
                session.AddLog("多实例采集分配未送达，下次上报时重试。");
                Commit(session);
            }
        }

        bool StillCurrent()
        {
            lock (_gate) return !_exiting && ReferenceEquals(session.Process, process) &&
                session.Assigned == share && !session.Stopping;
        }
    }

    private void Commit(Session session)
    {
        session.Revision = ++_revision;
        if (session.LogDirty)
        {
            session.LogRevision = session.Revision;
            session.LogDirty = false;
        }
    }

    private static bool Apply(Session s, string line)
    {
        if (!line.AsSpan().TrimStart().StartsWith("{", StringComparison.Ordinal)) return false;
        try
        {
            using var json = JsonDocument.Parse(line);
            var root = json.RootElement;
            var value = root.GetProperty("value");
            switch (root.GetProperty("event").GetString())
            {
                case "window-ready": s.Waiting = false; break;
                case "backend": s.Device = "识别设备：" + value.GetString(); break;
                case "diagnostic": s.AddLog(value.GetString() ?? ""); break;
                case "status":
                    if (s.State == "正在启动") s.State = "运行中";
                    if (value.ValueKind == JsonValueKind.String) s.Message(value.GetString() ?? "");
                    break;
                case "hayabusa_hit":
                    if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("message", out var hit) &&
                        hit.GetString() is { } damage) s.AddLog(damage);
                    break;
                case "state":
                    string? state = value.GetString();
                    bool wasPaused = s.Paused;
                    s.Paused = state == "paused";
                    if (!s.Stopping) s.State = state switch { "paused" => "已暂停", "stopped" => "已停止", _ => "运行中" };
                    if (s.Paused && !wasPaused) s.Message("已暂停，继续后会重新识别当前画面。");
                    else if (!s.Paused && wasPaused) s.Message("正在继续，重新识别当前画面…");
                    break;
                case "metrics":
                    s.Performance = RuntimeStats.Read(value);
                    if (value.TryGetProperty("recognitionHz", out var rate))
                    {
                        s.Rate = s.Performance?.RecognitionHz ?? rate.GetDouble();
                        s.Clicks = value.GetProperty("touch").GetProperty("executed").GetInt64();
                    }
                    else
                    {
                        s.Rate = value.GetProperty("fps").GetDouble();
                        s.Clicks = value.TryGetProperty("clicks", out var clicks) ? clicks.GetInt64() : null;
                    }
                    if (value.TryGetProperty("join_interval_ms", out var ms) && ms.ValueKind == JsonValueKind.Number)
                        s.Interval = ms.GetDouble();
                    break;
                case "kill":
                    s.Completed += value.GetInt32();
                    s.AddLog("已确认结算，累计 " + s.Completed + " 次。");
                    break;
                case "probe":
                    s.Device = "识别设备：" + value.GetProperty("backend").GetString();
                    s.Probe = "连接成功：实例画面 " + value.GetProperty("width").GetInt32() + " × " +
                        value.GetProperty("height").GetInt32() + "，" + value.GetProperty("page").GetString() + "。";
                    s.Message(s.Probe);
                    break;
                case "error":
                    if (s.Mode == "probe") s.Probe = "连接检查失败：" + value.GetString();
                    s.Message(s.Mode == "probe" ? s.Probe : "任务异常：" + value.GetString());
                    break;
                default: return false;
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            s.AddLog("无法读取运行状态：" + error.Message);
        }
        return true;
    }

    internal async Task<AssistantResponse> CommandAsync(AssistantRequest request)
    {
        string? command = request.Command;
        if (command is not ("stop" or "pause" or "resume")) return new("未知的任务命令。");
        Session session;
        Process process;
        lock (_gate)
        {
            if (_exiting || request.Key is not { } key || !_sessions.TryGetValue(key, out var found) ||
                found.Process is not { } running || running.Id != request.ExpectedPid || found.Stopping || found.Mode == "probe")
                return new("当前实例没有可控制的任务。");
            session = found;
            process = running;
            if (command == "stop")
            {
                session.Stopping = true;
                session.State = "正在停止";
                session.Message("正在停止任务…");
                Commit(session);
            }
        }
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await WriteCommandAsync(process, command, timeout.Token).ConfigureAwait(false);
            return new();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException)
        {
            lock (_gate)
            {
                if (ReferenceEquals(session.Process, process))
                {
                    session.Stopping = false;
                    session.State = session.Paused ? "已暂停" : "运行中";
                    session.Message("无法控制任务：" + error.Message);
                    Commit(session);
                }
            }
            return new("无法控制任务：" + error.Message);
        }
    }

    internal async Task<bool> StopAllAsync()
    {
        Process[] processes;
        lock (_gate)
        {
            if (_exiting) return false;
            _exiting = true;
            processes = _sessions.Values.Select(s => s.Process).OfType<Process>().ToArray();
        }
        bool success = (await Task.WhenAll(processes.Select(StopAsync)).ConfigureAwait(false)).All(x => x);
        if (!success) lock (_gate) _exiting = false;
        return success;
    }

    private static Task WriteCommandAsync(Process process, string command, CancellationToken stop) =>
        WriteLineAsync(process, "{\"command\":\"" + command + "\"}", stop);

    private static async Task WriteLineAsync(Process process, string line, CancellationToken stop, Func<bool>? current = null)
    {
        var gate = InputLocks.GetValue(process, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            if (current?.Invoke() is false) return;
            await process.StandardInput.WriteLineAsync(line.AsMemory(), stop).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(stop).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    private static async Task<bool> StopAsync(Process process)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            if (process.HasExited) return true;
            try
            {
                await WriteCommandAsync(process, "stop", timeout.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException) { }
            try { process.StandardInput.Close(); }
            catch (Exception error) when (error is IOException or InvalidOperationException) { }
            try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                using var killTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await process.WaitForExitAsync(killTimeout.Token).ConfigureAwait(false);
            }
            return true;
        }
        catch (InvalidOperationException) { return true; }
        catch (Exception error) when (error is Win32Exception or OperationCanceledException) { return false; }
    }
}
