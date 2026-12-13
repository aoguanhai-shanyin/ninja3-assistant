using System.Text.Json;
using Ninja3.MuMu;

namespace Ninja3Worker;

internal sealed class MuMuStartup(string folder, int index)
{
    private const string PackageFamily = "com.pandadastudio.ninjamustdie3";
    private readonly MuMuManager manager = new(folder);

    public async Task<string> FindGamePackage(CancellationToken stop = default) =>
        SelectInstalledGame(await manager.ControlAsync(index, stop, "app", "info", "--installed"));

    public async Task<MuMuCapture> OpenCapture(CancellationToken stop = default) =>
        new(folder, index, await FindGamePackage(stop), stop);

    internal static string SelectInstalledGame(JsonElement apps)
    {
        string[] candidates = apps.EnumerateObject()
            .Where(app => app.Value.ValueKind == JsonValueKind.Object &&
                (app.Name == PackageFamily || app.Name.StartsWith(PackageFamily + ".", StringComparison.Ordinal)))
            .Select(app => app.Name).ToArray();
        if (candidates.Length == 1)
            return candidates[0];
        if (candidates.Length == 0)
            throw new InvalidOperationException("所选模拟器未安装支持的忍者必须死3 Android 客户端。");
        if (apps.TryGetProperty("active", out var foreground) && foreground.ValueKind == JsonValueKind.String &&
            foreground.GetString() is { } package && candidates.Contains(package, StringComparer.Ordinal))
            return package;
        throw new InvalidOperationException("所选模拟器安装了多个忍者必须死3渠道包，请先打开要使用的渠道。");
    }

    public async Task<string> Prepare(bool hide, Action<string> status, CancellationToken stop = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        bool launched = false;
        while (true)
        {
            var info = await manager.GetInfoAsync(index, deadline.Token);
            bool started = Flag(info, "is_process_started"), android = Flag(info, "is_android_started");
            if (started && android)
                break;
            if (!started && !launched)
            {
                status("正在启动所选模拟器。");
                await manager.ControlAsync(index, deadline.Token, "launch");
                launched = true;
            }
            await Task.Delay(500, deadline.Token);
        }
        string package = await FindGamePackage(deadline.Token);
        var state = await manager.ControlAsync(index, deadline.Token, "app", "info", "--package", package);
        string? current = state.TryGetProperty("state", out var value) ? value.GetString() : null;
        if (current == "stopped")
        {
            status("正在打开忍者必须死3。");
            await manager.ControlAsync(index, deadline.Token, "app", "launch", "--package", package);
        }
        else if (current != "running")
            throw new InvalidOperationException("无法确认当前游戏是否已启动。");
        await manager.SetWindowHiddenAsync(index, hide, deadline.Token);
        return package;
    }

    internal async Task RelaunchGame(string package, CancellationToken stop)
    {
        await manager.ControlAsync(index, stop, "app", "close", "--package", package);
        await Task.Delay(800, stop);
        await manager.ControlAsync(index, stop, "app", "launch", "--package", package);
    }

    private static bool Flag(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.True;
}
