using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ninja3Assistant;

internal sealed record AssistantRequest(string Action, string? Key = null, string? Mode = null,
    string[]? Arguments = null, string? Folder = null, int Index = 0, string? Name = null,
    string? Command = null, long Window = 0, long KnownRevision = -1, int ExpectedPid = 0, int InitialCompleted = 0, string? ViewDraft = null);
internal sealed record AssistantResponse(string? Error = null, AssistantSession[]? Sessions = null, long Revision = 0, string? ViewDraft = null);
internal sealed record AssistantSession(string Key, string Folder, int Index, string Name, int Pid, string Mode,
    bool Paused, bool Stopping, bool WaitingForGameWindow, int Completed, string State, string Status,
    string Device, string Probe, double? Rate, long? Clicks, double? IntervalMs, string[]? Log, long Revision,
    RuntimeStats? Performance = null);

// An absent sample denotes a legacy Worker. Durations are cumulative percentiles;
// frequencies, CPU and resident memory are from the latest reporting interval.
internal sealed record RuntimeStats(string? TaskName, string? Context, int Active, int TargetHz,
    double? CaptureHz, double? RecognitionHz, double? Cpu, long MemoryMiB,
    int? Capture, int? Queue, int? Recognition, int? Decision, int? Sdk, int? Input95, int? Input99,
    long Replaced, long CaptureFailures, long Expired, long Attempts, long Recovered, long Saved, long SaveErrors)
{
    internal static RuntimeStats? Read(JsonElement source)
    {
        var live = Field(source, "live");
        if (live.ValueKind != JsonValueKind.Object) return null;
        var touch = Field(source, "touch");
        var diagnostics = Field(source, "diagnostics");
        return new(Text(diagnostics, "task"), Text(live, "context"), (int)Count(live, "count"),
            (int)Count(source, "targetCaptureHz"), Number(live, "captureHz"), Number(live, "recognitionHz"),
            Number(live, "cpuPercent"), Count(live, "memoryMiB"), Delay(source, "capture"),
            Delay(source, "inferenceWait"), Delay(source, "inference"), Delay(source, "decision"),
            Delay(touch, "sdk"), Delay(touch, "immediateLatency"), Delay(touch, "immediateLatency", "p99Ms"),
            Count(source, "replaced"), Count(source, "captureFailures"), Count(touch, "expired"),
            Count(diagnostics, "attempts"), Count(diagnostics, "recoveries"),
            Count(diagnostics, "saved"), Count(diagnostics, "errors"));

        static JsonElement Field(JsonElement node, string name) =>
            node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var field) ? field : default;
        static long Count(JsonElement node, string name) =>
            Field(node, name) is { ValueKind: JsonValueKind.Number } field && field.TryGetInt64(out var n) ? n : 0;
        static double? Number(JsonElement node, string name) =>
            Field(node, name) is { ValueKind: JsonValueKind.Number } field && field.TryGetDouble(out var n) && double.IsFinite(n) ? n : null;
        static string? Text(JsonElement node, string name) =>
            Field(node, name) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;
        static int? Delay(JsonElement node, string step, string key = "p95Ms")
        {
            var timing = Field(node, step);
            if (Field(timing, key) is { ValueKind: JsonValueKind.Number } field && field.TryGetInt32(out var ms)) return ms;
            return Count(timing, "over1000Ms") > 0 ? 1001 : null;
        }
    }
}

[JsonSerializable(typeof(AssistantRequest))]
[JsonSerializable(typeof(AssistantResponse))]
internal partial class AssistantWireJson : JsonSerializerContext;

internal static class AssistantHostPipe
{
    // The same installation in two interactive logon sessions owns two different tray icons.
    internal static readonly string Name = "Ninja3Assistant." + Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory).ToUpperInvariant() +
        "|" + System.Diagnostics.Process.GetCurrentProcess().SessionId)))[..24];

    internal static async Task<AssistantResponse> CallAsync(AssistantRequest request, int timeoutMs = 2500)
    {
        using var timeout = new CancellationTokenSource(timeoutMs);
        using var pipe = new NamedPipeClientStream(".", Name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
        using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true);
        await writer.WriteLineAsync(JsonSerializer.Serialize(request, AssistantWireJson.Default.AssistantRequest)
            .AsMemory(), timeout.Token).ConfigureAwait(false);
        await writer.FlushAsync(timeout.Token).ConfigureAwait(false);
        string line = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false) ??
            throw new IOException("托盘进程关闭了连接。");
        var reply = JsonSerializer.Deserialize(line, AssistantWireJson.Default.AssistantResponse) ??
            throw new IOException("托盘进程返回了空响应。");
        if (reply.Error is { } error) throw new IOException(error);
        return reply;
    }
}
