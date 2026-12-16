using System.Text;
using System.Text.Json;

namespace Ninja3Worker;

internal sealed class WorkerCommands : IDisposable
{
    private readonly object gate = new();
    private readonly CancellationTokenSource stopped = new();
    private readonly Action<string, object> publish;
    private Action<string>? active;
    private bool paused;
    private bool closed;
    private bool reportedStopped;
    private Exception? fault;

    public WorkerCommands(Action<string, object> publish)
    {
        this.publish = publish;
        new Thread(Read) { IsBackground = true, Name = "Worker JSON input" }.Start();
    }

    public CancellationToken Stopping => stopped.Token;
    internal Action<JsonElement>? TrainingAction { get; set; }
    internal Action<FrameBudget>? BudgetChanged { get; set; }

    // Control has already paused its touch loop. Only this handoff can enable it.
    public void Activate(Action<string> handle)
    {
        lock (gate)
        {
            ThrowIfStopped();
            active = handle;
            if (!paused) handle("resume");
        }
    }

    public void Detach()
    {
        lock (gate) { closed = true; active = null; }
    }

    public void ThrowIfStopped()
    {
        if (Volatile.Read(ref fault) is { } error)
            throw new IOException("无法读取 Worker 控制命令。", error);
        Stopping.ThrowIfCancellationRequested();
    }

    private void Read()
    {
        try
        {
            using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
            while (true)
            {
                string? line = input.ReadLine();
                lock (gate)
                {
                    if (closed) return;
                    string? command = line is null ? "stop" : Parse(line);
                    if (command is null) continue;
                    if (command is "stop" or "exit")
                    {
                        active?.Invoke("stop");
                        stopped.Cancel();
                        return;
                    }
                    if (active is not null) active(command);
                    else
                    {
                        switch (command)
                        {
                            case "pause":
                            case "resume":
                                paused = command == "pause";
                                publish("state", paused ? "paused" : "starting");
                                break;
                            case "status":
                                publish("status", new { state = paused ? "paused" : "starting" });
                                break;
                            default:
                                publish("command_error", "启动期间支持 pause、resume、status 和 stop。");
                                break;
                        }
                    }
                }
            }
        }
        catch (Exception error)
        {
            lock (gate)
            {
                if (closed) return;
                Volatile.Write(ref fault, error);
                stopped.Cancel();
            }
        }
    }

    private string? Parse(string line)
    {
        try
        {
            using var json = JsonDocument.Parse(line);
            var root = json.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("command", out var command) &&
                command.ValueKind == JsonValueKind.String)
            {
                if (command.GetString() == "frame-budget" && active is not null && BudgetChanged is { } adjust)
                {
                    if (Integer("slot") is { } slot && Integer("count") is { } count && Integer("battles") is { } battles &&
                        new FrameBudget(slot, count, battles) is { IsValid: true } next) adjust(next);
                    else publish("command_error", "多实例帧率分配参数无效。");
                    return null;

                    int? Integer(string key) => root.TryGetProperty(key, out var node) && node.ValueKind == JsonValueKind.Number &&
                        node.TryGetInt32(out var value) ? value : null;
                }
                if (command.GetString() == "hayabusa_action" && active is not null && TrainingAction is { } receive)
                {
                    receive(root);
                    return null;
                }
                return command.GetString();
            }
            publish("command_error", "命令需要字符串 command 字段。");
        }
        catch (JsonException) { publish("command_error", "无效的 JSON 命令。"); }
        return null;
    }

    public void Dispose()
    {
        Detach();
        stopped.Dispose();
        ReportStopped();
    }

    public void ReportStopped()
    {
        lock (gate)
        {
            if (reportedStopped) return;
            reportedStopped = true;
            publish("state", "stopped");
        }
    }
}
