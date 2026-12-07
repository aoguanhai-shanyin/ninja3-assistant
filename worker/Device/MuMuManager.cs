using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Ninja3.MuMu;

internal sealed class MuMuManager(string folder)
{
    public Task<JsonElement> GetInfoAsync(int? index = null, CancellationToken stop = default) =>
        Call(stop, "info", "--vmindex", index?.ToString(CultureInfo.InvariantCulture) ?? "all");

    public Task SetWindowHiddenAsync(int index, bool hidden, CancellationToken stop = default) =>
        ControlAsync(index, stop, hidden ? "hide_window" : "show_window");

    internal Task<JsonElement> ControlAsync(int index, CancellationToken stop, params string[] command) =>
        Call(stop, ["control", "--vmindex", index.ToString(CultureInfo.InvariantCulture), .. command]);

    private async Task<JsonElement> Call(CancellationToken stop, params string[] args)
    {
        stop.ThrowIfCancellationRequested();
        string file = Path.Combine(folder, "nx_main", "MuMuManager.exe");
        if (!File.Exists(file)) throw new FileNotFoundException("未找到 MuMuManager.exe，请检查安装目录。", file);
        using var manager = new Process
        {
            StartInfo = new(file)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardError = true, RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            }
        };
        foreach (var argument in args)
            manager.StartInfo.ArgumentList.Add(argument);
        if (!manager.Start())
            throw new InvalidOperationException("无法启动 MuMu 管理组件。");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        Task<string> output = manager.StandardOutput.ReadToEndAsync(limit.Token);
        Task<string> error = manager.StandardError.ReadToEndAsync(limit.Token);
        try
        {
            await manager.WaitForExitAsync(limit.Token);
            string response = (await output).TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
            string diagnostics = (await error).Trim();
            if (manager.ExitCode != 0 && !response.StartsWith('{'))
                throw new InvalidOperationException($"MuMu 操作失败。{diagnostics}");
            using var document = JsonDocument.Parse(response);
            JsonElement state = document.RootElement;
            if (manager.ExitCode != 0 || HasError(state, "errcode") || HasError(state, "error_code"))
            {
                string? reason = state.TryGetProperty("errmsg", out var message) && message.ValueKind == JsonValueKind.String
                    ? message.GetString() : null;
                throw new InvalidOperationException($"MuMu 操作失败。{reason ?? diagnostics}");
            }
            return state.Clone();
        }
        catch (OperationCanceledException)
        {
            try { manager.Kill(); }
            catch (InvalidOperationException) { }
            stop.ThrowIfCancellationRequested();
            throw new TimeoutException("MuMu 操作超时，请检查多开器。");
        }
    }

    private static bool HasError(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number && property.GetInt32() != 0;
}
