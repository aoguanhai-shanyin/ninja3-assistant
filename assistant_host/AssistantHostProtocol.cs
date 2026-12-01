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
    string Device, string Probe, double? Rate, long? Clicks, double? IntervalMs, string[]? Log, long Revision);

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
