using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace Ninja3Assistant;

public sealed class BossDebuggerBridge : IAsyncDisposable
{
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> _pending = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _logLock = new();
    private Process? _process;
    private Task[] _readers = [];
    private Exception? _failure;
    private string _errorLog = "";
    private long _nextId;
    private int _disposed;

    public string Repo { get; }
    public string Python { get; }
    public string LastErrorLog
    {
        get { lock (_logLock) return _errorLog; }
    }

    public BossDebuggerBridge(string repo)
    {
        Repo = Path.GetFullPath(repo);
        Python = Path.Combine(Repo, ".venv", "Scripts", "python.exe");
    }

    public static string FindRepository()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "pyproject.toml")) &&
                    File.Exists(Path.Combine(directory.FullName, "tools", "replay", "hayabusa_editor", "debugger.py")))
                    return directory.FullName;
            }
        }
        throw new DirectoryNotFoundException("找不到 Boss 调试器源码目录，请从项目内启动助手。");
    }

    public async Task<JsonObject> SendAsync(
        string command, JsonObject? args = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        cancellationToken.ThrowIfCancellationRequested();
        var id = Interlocked.Increment(ref _nextId);
        var request = args?.DeepClone().AsObject() ?? new JsonObject();
        request["id"] = id;
        request["command"] = command;
        var completion = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_failure is { } failure) throw new InvalidOperationException("Boss 调试服务已断开。", failure);
            await EnsureStartedAsync().ConfigureAwait(false);
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            cancellationToken.ThrowIfCancellationRequested();
            _pending[id] = completion;
            if (_failure is { } startFailure) throw new InvalidOperationException("Boss 调试服务已断开。", startFailure);
            await _process!.StandardInput.WriteLineAsync(request.ToJsonString()).ConfigureAwait(false);
            await _process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _pending.TryRemove(id, out _);
            throw;
        }
        finally { _writeGate.Release(); }

        using var registration = cancellationToken.Register(() =>
        {
            if (_pending.TryRemove(id, out var pending)) pending.TrySetCanceled(cancellationToken);
        });
        return await completion.Task.ConfigureAwait(false);
    }

    private async Task EnsureStartedAsync()
    {
        if (_process is not null)
        {
            if (_process.HasExited) throw new InvalidOperationException("Boss 调试服务已退出。" + ErrorDetails());
            return;
        }
        if (!File.Exists(Python)) throw new FileNotFoundException("请先在项目中准备 .venv Python 环境。", Python);
        var info = new ProcessStartInfo(Python)
        {
            WorkingDirectory = Repo,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        info.ArgumentList.Add("-u");
        info.ArgumentList.Add("-m");
        info.ArgumentList.Add("tools.replay.hayabusa_editor.winui_bridge");
        var process = new Process { StartInfo = info };
        try
        {
            await Task.Run(() =>
            {
                if (!process.Start()) throw new InvalidOperationException("无法启动 Boss 调试服务。");
            }).ConfigureAwait(false);
        }
        catch { process.Dispose(); throw; }
        _process = process;
        var output = ReadOutputAsync(process);
        _readers = [output, ReadErrorsAsync(process), ObserveExitAsync(process, output)];
    }

    private async Task ReadOutputAsync(Process process)
    {
        try
        {
            while (await process.StandardOutput.ReadLineAsync(_lifetime.Token).ConfigureAwait(false) is { } line)
            {
                var response = JsonNode.Parse(line) as JsonObject
                    ?? throw new InvalidDataException("调试服务返回了无效 JSON。");
                var id = response["id"]?.GetValue<long>()
                    ?? throw new InvalidDataException("调试服务响应缺少请求编号。");
                var ok = response["ok"]?.GetValue<bool>()
                    ?? throw new InvalidDataException("调试服务响应缺少结果状态。");
                var state = response["state"] as JsonObject;
                var error = response["error"]?.GetValue<string>() ?? "调试服务未返回有效状态。";
                if (!_pending.TryRemove(id, out var pending)) continue;
                if (ok && state is not null)
                    pending.TrySetResult(state);
                else
                    pending.TrySetException(new InvalidOperationException(error));
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) { FailPending(error); }
        finally { FailPending(new IOException("Boss 调试服务输出已关闭。" + ErrorDetails())); }
    }

    private async Task ReadErrorsAsync(Process process)
    {
        try
        {
            while (await process.StandardError.ReadLineAsync(_lifetime.Token).ConfigureAwait(false) is { } line)
            {
                lock (_logLock)
                {
                    _errorLog += line + Environment.NewLine;
                    if (_errorLog.Length > 16000) _errorLog = _errorLog[^16000..];
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (IOException) { }
    }

    private async Task ObserveExitAsync(Process process, Task output)
    {
        try
        {
            await process.WaitForExitAsync(_lifetime.Token).ConfigureAwait(false);
            // A final response can still be buffered when the process exits.
            try { await output.WaitAsync(TimeSpan.FromSeconds(1), _lifetime.Token).ConfigureAwait(false); }
            catch (TimeoutException) { }
            FailPending(new IOException($"Boss 调试服务已退出（{process.ExitCode}）。" + ErrorDetails()));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    private string ErrorDetails() => LastErrorLog is { Length: > 0 } log ? Environment.NewLine + log : "";

    private void FailPending(Exception error)
    {
        Interlocked.CompareExchange(ref _failure, error, null);
        foreach (var id in _pending.Keys)
            if (_pending.TryRemove(id, out var pending)) pending.TrySetException(error);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        var process = _process;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var acquired = false;
        try
        {
            await _writeGate.WaitAsync(timeout.Token).ConfigureAwait(false);
            acquired = true;
            process = _process;
            if (process is not null && !process.HasExited)
            {
                var request = new JsonObject { ["id"] = Interlocked.Increment(ref _nextId), ["command"] = "exit" };
                await process.StandardInput.WriteLineAsync(request.ToJsonString().AsMemory(), timeout.Token).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(timeout.Token).ConfigureAwait(false);
                process.StandardInput.Close();
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or InvalidOperationException) { }
        finally
        {
            if (acquired) _writeGate.Release();
            if (process is not null && !process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                    using var killedTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await process.WaitForExitAsync(killedTimeout.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is InvalidOperationException or OperationCanceledException) { }
            }
            _lifetime.Cancel();
            FailPending(new ObjectDisposedException(nameof(BossDebuggerBridge)));
            await Task.WhenAll(_readers).ConfigureAwait(false);
            process?.Dispose();
        }
    }
}
