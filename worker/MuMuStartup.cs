using System.Text.Json;
using Ninja3.MuMu;

namespace Ninja3Worker;

internal sealed class MuMuStartup(string folder, int index)
{
    private readonly MuMuManager manager = new(folder);

    public async Task Prepare(bool hide, Action<string> status, CancellationToken stop = default)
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
        var state = await manager.ControlAsync(index, deadline.Token, "app", "info", "--package", MuMuCapture.Game);
        string? current = state.TryGetProperty("state", out var value) ? value.GetString() : null;
        if (current == "not_installed")
            throw new InvalidOperationException("所选模拟器未安装当前版本的忍者必须死3。");
        if (current == "stopped")
        {
            status("正在打开忍者必须死3。");
            await manager.ControlAsync(index, deadline.Token, "app", "launch", "--package", MuMuCapture.Game);
        }
        else if (current != "running")
            throw new InvalidOperationException("无法确认当前游戏是否已启动。");
        await manager.SetWindowHiddenAsync(index, hide, deadline.Token);
    }

    private static bool Flag(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.True;
}
