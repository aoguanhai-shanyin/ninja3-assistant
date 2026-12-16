using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Dispatching;

namespace Ninja3Assistant;

public sealed partial class MainWindow
{
    private static readonly bool Hosted = Environment.GetCommandLineArgs().Contains("--tray-host", StringComparer.Ordinal);
    private DispatcherQueueTimer? _hostTimer;
    private bool _hostReady, _hostInitialized, _receivingHostState, _closingToHost, _hostErrorShown;
    private int _hostRequests;
    private long _hostRevision = -1;

    private async Task InitializeHostAsync()
    {
        if (!Hosted || _hostTimer is not null) return;
        _hostTimer = DispatcherQueue.CreateTimer();
        _hostTimer.Interval = TimeSpan.FromSeconds(1);
        _hostTimer.Tick += HostTimer_Tick;
        await ReceiveHostStateAsync();
        if (!_closingToHost && !_allowWindowClose) _hostTimer.Start();
    }

    private async void HostTimer_Tick(DispatcherQueueTimer sender, object args) => await ReceiveHostStateAsync();

    private void AddHostedInstances(List<InstanceOption> instances)
    {
        foreach (var session in _sessions.Values)
        {
            if (session.HostSnapshot is not { Pid: > 0 } active || instances.Any(item =>
                StringComparer.OrdinalIgnoreCase.Equals(item.Key, active.Key))) continue;
            instances.Add(new InstanceOption { Folder = active.Folder, Key = active.Key, Index = active.Index,
                InstanceName = active.Name, Started = true, Session = session });
        }
    }

    private async Task ReceiveHostStateAsync()
    {
        if (!Hosted || _receivingHostState || _closingToHost || _exiting || _hostRequests != 0) return;
        _receivingHostState = true;
        try
        {
            if (!_hostReady)
            {
                var attach = await AssistantHostPipe.CallAsync(new("attach", Window: WinRT.Interop.WindowNative.GetWindowHandle(this).ToInt64()));
                if (!_hostInitialized && !_closingToHost && !_allowWindowClose)
                {
                    _hostInitialized = true;
                    RestoreHostDraft(attach.ViewDraft);
                }
            }
            var response = await AssistantHostPipe.CallAsync(new("snapshot", KnownRevision: _hostRevision));
            if (_closingToHost || _exiting || _allowWindowClose || _hostRequests != 0) return;
            if (!_hostReady) { _hostReady = true; _hostErrorShown = false; UpdateControls(); }
            if (response.Sessions is not { } snapshots) return;
            _hostRevision = response.Revision;
            bool bindingChanged = false;
            bool controlsChanged = false;
            foreach (var snapshot in snapshots)
            {
                if (!_sessions.TryGetValue(snapshot.Key, out var session))
                    _sessions[snapshot.Key] = session = new WorkerSession();
                if (session.HostSnapshot?.Revision == snapshot.Revision) continue;
                bool stateChanged = session.Running != (snapshot.Pid != 0) || session.Mode != snapshot.Mode ||
                    session.Paused != snapshot.Paused || session.Stopping != snapshot.Stopping ||
                    session.WaitingForGameWindow != snapshot.WaitingForGameWindow || session.State != snapshot.State;
                bool statusChanged = session.Status != snapshot.Status || session.Probe != snapshot.Probe || session.Device != snapshot.Device;
                bool logsChanged = snapshot.Log is { };
                session.HostSnapshot = snapshot;
                session.Paused = snapshot.Paused;
                session.Stopping = snapshot.Stopping;
                session.WaitingForGameWindow = snapshot.WaitingForGameWindow;
                session.Completed = snapshot.Completed;
                session.Mode = snapshot.Mode;
                session.State = snapshot.State;
                session.Status = snapshot.Status;
                session.Device = snapshot.Device;
                session.Probe = snapshot.Probe;
                session.Rate = snapshot.Rate;
                session.Performance = snapshot.Performance;
                session.Clicks = snapshot.Clicks;
                session.IntervalMs = snapshot.IntervalMs;
                if (logsChanged)
                {
                    session.Log.Clear();
                    foreach (string line in snapshot.Log!) session.Log.Enqueue(line);
                    if (ReferenceEquals(session, SelectedSession)) _logChanged = true;
                }
                if (stateChanged)
                {
                    bool present = false;
                    foreach (var item in InstanceBox.Items)
                        if (item is InstanceOption instance && ReferenceEquals(instance.Session, session))
                        {
                            present = true;
                            instance.Refresh();
                        }
                    bindingChanged |= !present && session.Running && _scannedFolder is not null;
                    controlsChanged = true;
                }
                if (ReferenceEquals(session, SelectedSession))
                {
                    if (stateChanged || statusChanged) RenderSelectedSession();
                    else
                    {
                        RenderMetrics(session);
                        if (logsChanged) RenderLog(session);
                    }
                }
            }
            if (bindingChanged && !_scanning) await ScanInstancesAsync();
            if (controlsChanged) UpdateControls();
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or UnauthorizedAccessException or JsonException)
        {
            if (_closingToHost || _exiting || _allowWindowClose) return;
            if (!_hostErrorShown) ShowMessage("无法读取托盘状态：" + error.Message);
            _hostErrorShown = true;
            _hostReady = false;
            UpdateControls();
        }
        finally { _receivingHostState = false; }
    }

    private async Task StartHostedWorkerAsync(WorkerSession session, ProcessStartInfo info, string mode)
    {
        if (SelectedSession != session || _selectedInstance is not { } instance || !_hostReady || _hostRequests != 0) return;
        _hostRequests++;
        UpdateControls();
        try
        {
            await AssistantHostPipe.CallAsync(new("start", instance.Key, mode, info.ArgumentList.ToArray(),
                instance.Folder, instance.Index, instance.InstanceName,
                InitialCompleted: session.HostSnapshot is null ? session.Completed : 0));
        }
        finally { _hostRequests--; UpdateControls(); }
        await ReceiveHostStateAsync();
    }

    private async Task SendHostedCommandAsync(WorkerSession session, string command)
    {
        if (session.HostSnapshot is not { Pid: > 0 } snapshot || !_hostReady || _hostRequests != 0) return;
        session.CommandPending = true;
        _hostRequests++;
        UpdateControls();
        try { await AssistantHostPipe.CallAsync(new("command", Key: snapshot.Key, Command: command, ExpectedPid: snapshot.Pid)); }
        catch (Exception error) when (error is IOException or OperationCanceledException or UnauthorizedAccessException or JsonException)
        {
            ShowMessage("无法控制任务：" + error.Message, session);
        }
        finally { _hostRequests--; session.CommandPending = false; UpdateControls(); }
        await ReceiveHostStateAsync();
    }

    private sealed record TrayViewDraft(string Folder, Dictionary<string, Settings> Profiles, bool SettingsShown);

    private string? CaptureHostDraft()
    {
        if (_selectedInstance is { } instance) _profiles[instance.Key] = ReadOptions(instance);
        string draft = JsonSerializer.Serialize(new TrayViewDraft(FolderBox.Text, _profiles, SettingsNav.IsChecked == true),
            AssistantJson.Default.TrayViewDraft);
        return draft.Length <= 8_000 ? draft : null;
    }

    private void RestoreHostDraft(string? draft)
    {
        if (draft is null) return;
        var view = JsonSerializer.Deserialize(draft, AssistantJson.Default.TrayViewDraft);
        if (view is null) return;
        FolderBox.Text = view.Folder;
        foreach (var (key, profile) in view.Profiles) _profiles[key] = profile;
        if (view.SettingsShown)
        {
            AssistantPanels.SelectedItem = null;
            ShowPage(settings: true);
        }
    }

    private async Task HideHostedWindowAsync()
    {
        if (_closingToHost || _exiting || _allowWindowClose) return;
        if (_hostRequests != 0)
        {
            RestoreFromTray();
            return;
        }
        _closingToHost = true;
        try
        {
            await AssistantHostPipe.CallAsync(new("hide", ViewDraft: CaptureHostDraft()));
            _hostTimer?.Stop();
            _allowWindowClose = true;
            Close();
            Microsoft.UI.Xaml.Application.Current.Exit();
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or UnauthorizedAccessException or JsonException)
        {
            _closingToHost = false;
            _hostReady = false;
            RestoreFromTray();
            UpdateControls();
            ShowMessage("未能缩到托盘：" + error.Message);
        }
    }
}
