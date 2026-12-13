using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Ninja3Assistant;

public sealed partial class MainWindow
{
    private NativeTrayIcon? _trayIcon;
    private bool _closeToTray = true;
    private bool _rememberCloseAction;
    private bool _loadingCloseBehavior;
    private bool _hiddenInTray;
    private bool _exiting;
    private bool _allowWindowClose;
    private ContentDialog? _closeDialog;

    private void InitializeTrayIntegration()
    {
        string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Ninja3Icon.ico");
        try
        {
            if (File.Exists(iconPath)) AppWindow.SetIcon(iconPath);
        }
        catch (Exception error) when (error is IOException or ArgumentException or COMException)
        {
            AddLog("窗口图标加载失败，将使用默认图标：" + error.Message);
        }
        try
        {
            _trayIcon = new NativeTrayIcon(WinRT.Interop.WindowNative.GetWindowHandle(this), iconPath, ownsTray: !Hosted);
            _trayIcon.Minimized += () => DispatcherQueue.TryEnqueue(() =>
            {
                if (!_exiting && !_hiddenInTray && !_allowWindowClose) HideToTray();
            });
            _trayIcon.RestoreRequested += () => DispatcherQueue.TryEnqueue(RestoreFromTray);
            _trayIcon.ExitRequested += () => DispatcherQueue.TryEnqueue(async () => await ExitApplicationAsync());
            _trayIcon.Unavailable += () => DispatcherQueue.TryEnqueue(() =>
            {
                RestoreFromTray();
                ShowMessage("托盘暂不可用，已保留主窗口。");
            });
        }
        catch (Win32Exception error)
        {
            AddLog("托盘初始化失败，将保留主窗口：" + error.Message);
        }
        AppWindow.Closing += AppWindow_Closing;
        AppWindow.Changed += AppWindow_Changed;
    }

    private void LoadCloseBehaviorSettings(Settings settings)
    {
        SetCloseBehavior(settings.CloseToTray, settings.RememberCloseAction);
    }

    private void SetCloseBehavior(bool closeToTray, bool remember)
    {
        _loadingCloseBehavior = true;
        _closeToTray = closeToTray;
        _rememberCloseAction = remember;
        CloseToTraySwitch.IsOn = closeToTray;
        RememberCloseActionSwitch.IsOn = remember;
        _loadingCloseBehavior = false;
    }

    private bool SaveCloseBehavior() => UpdateSettingsDocument((_, settings) =>
        {
            settings[nameof(Settings.CloseToTray)] = _closeToTray;
            settings[nameof(Settings.RememberCloseAction)] = _rememberCloseAction;
        }, "保存关闭偏好失败");

    private void CloseBehavior_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingCloseBehavior || CloseToTraySwitch is null || RememberCloseActionSwitch is null) return;
        _closeToTray = CloseToTraySwitch.IsOn;
        _rememberCloseAction = RememberCloseActionSwitch.IsOn;
        SaveCloseBehavior();
    }

    private void ResetCloseBehavior_Click(object sender, RoutedEventArgs e)
    {
        SetCloseBehavior(true, false);
        if (SaveCloseBehavior()) ShowMessage("已恢复每次关闭时询问，默认最小化到托盘。");
    }

    private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!_exiting && !_hiddenInTray && !_allowWindowClose && sender.Presenter is OverlappedPresenter presenter &&
            presenter.State == OverlappedPresenterState.Minimized)
            HideToTray();
    }

    private bool HideToTray()
    {
        if (Hosted)
        {
            _ = HideHostedWindowAsync();
            return true;
        }
        if (_trayIcon?.EnsureRegistered() != true)
        {
            RestoreFromTray();
            ShowMessage("托盘暂不可用，主窗口将保持显示。");
            return false;
        }
        _closeDialog?.Hide();
        _hiddenInTray = true;
        AppWindow.Hide();
        // Keep the bounded per-session history, not its rendered TextBox copy.
        if (_shownLog is not null)
        {
            LogBox.Text = "";
            _shownLog = null;
            _logChanged = true;
        }
        return true;
    }

    private void RestoreFromTray()
    {
        if (_allowWindowClose) return;
        bool wasHidden = _hiddenInTray;
        _hiddenInTray = false;
        if (AppWindow.Presenter is OverlappedPresenter presenter &&
            presenter.State == OverlappedPresenterState.Minimized)
            presenter.Restore();
        AppWindow.Show();
        if (wasHidden)
        {
            if (_instanceLabelsDirty)
            {
                foreach (var item in InstanceBox.Items)
                    if (item is InstanceOption instance) instance.Refresh();
                _instanceLabelsDirty = false;
            }
            if (SelectedSession is not null || _hiddenGlobalMessage is not null)
                RenderSelectedSession();
            else
                RenderLog(SelectedSession);
            if (SelectedSession is null && _hiddenGlobalMessage is { } message) StatusText.Text = message;
            _hiddenGlobalMessage = null;
            UpdateControls();
        }
        Activate();
    }

    private async void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowWindowClose) return;
        args.Cancel = true;
        if (_exiting || _closeDialog is not null) return;
        if (_rememberCloseAction)
        {
            if (_closeToTray) HideToTray();
            else await ExitApplicationAsync();
            return;
        }
        if (Content is not FrameworkElement root || root.XamlRoot is null) return;
        var remember = new CheckBox { Content = "记住本次选择，以后不再询问" };
        var content = new StackPanel { Spacing = 16 };
        content.Children.Add(new TextBlock
        {
            Text = "最小化到托盘后，任务会继续运行。退出助手会停止任务。",
            TextWrapping = TextWrapping.Wrap
        });
        content.Children.Add(remember);
        _closeDialog = new ContentDialog
        {
            XamlRoot = root.XamlRoot,
            RequestedTheme = root.ActualTheme,
            Title = "关闭助手",
            Content = content,
            PrimaryButtonText = "最小化到托盘",
            SecondaryButtonText = "退出助手",
            CloseButtonText = "取消",
            DefaultButton = _closeToTray ? ContentDialogButton.Primary : ContentDialogButton.Secondary
        };
        ContentDialogResult result;
        try
        {
            result = await _closeDialog.ShowAsync();
        }
        catch (Exception error) when (error is InvalidOperationException or COMException)
        {
            ShowMessage("暂时无法显示关闭选项，请完成当前对话框后重试：" + error.Message);
            return;
        }
        finally
        {
            _closeDialog = null;
        }
        if (_exiting || result == ContentDialogResult.None) return;
        bool closeToTray = result == ContentDialogResult.Primary;
        if (remember.IsChecked == true)
        {
            SetCloseBehavior(closeToTray, true);
            SaveCloseBehavior();
        }
        if (closeToTray) HideToTray();
        else await ExitApplicationAsync();
    }

    private async void ExitAssistant_Click(object sender, RoutedEventArgs e) => await ExitApplicationAsync();

    private async Task ExitApplicationAsync()
    {
        if (_exiting) return;
        _exiting = true;
        _closeDialog?.Hide();
        UpdateControls();
        PauseButton.IsEnabled = StopButton.IsEnabled = false;
        DebugPauseButton.IsEnabled = DebugStopButton.IsEnabled = false;
        ShowMessage("正在停止任务并退出助手…");
        if (Hosted)
        {
            try
            {
                await AssistantHostPipe.CallAsync(new("exit"), timeoutMs: 19000);
                _allowWindowClose = true;
                Close();
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or UnauthorizedAccessException)
            {
                _exiting = false;
                RestoreFromTray();
                UpdateControls();
                ShowMessage("退出未完成：" + error.Message);
            }
            return;
        }
        var workers = _sessions.Values.Select(session => session.Process).ToArray();
        var results = await Task.WhenAll(workers.Select(StopProcessForExitAsync));
        if (results.Any(success => !success))
        {
            _exiting = false;
            RestoreFromTray();
            UpdateControls();
            ShowMessage("退出未完成，运行组件仍在停止中，请稍后重试。");
            return;
        }
        _allowWindowClose = true;
        Close();
    }

    private static async Task<bool> StopProcessForExitAsync(Process? process)
    {
        if (process is null) return true;
        try
        {
            if (process.HasExited) return true;
            try
            {
                await process.StandardInput.WriteLineAsync("{\"command\":\"stop\"}");
                await process.StandardInput.FlushAsync();
                process.StandardInput.Close();
            }
            catch (Exception error) when (error is IOException or InvalidOperationException) { }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(true);
                await process.WaitForExitAsync();
            }
            return true;
        }
        catch (InvalidOperationException) { return true; } // Already disposed by the normal exit observer.
        catch (Win32Exception) { return false; }
    }

    private void DisposeTrayIntegration()
    {
        AppWindow.Closing -= AppWindow_Closing;
        AppWindow.Changed -= AppWindow_Changed;
        _trayIcon?.Dispose();
        _trayIcon = null;
    }
}
