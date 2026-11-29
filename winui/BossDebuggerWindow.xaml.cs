using System.Runtime.InteropServices;
using System.Diagnostics;
using Path = System.IO.Path;
using System.Text.Json.Nodes;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.Graphics;
using Microsoft.Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.System;

namespace Ninja3Assistant;

public sealed partial class BossDebuggerWindow : Window
{
    private BossDebuggerBridge? _bridge;
    private JsonObject _state = new();
    private readonly DispatcherTimer _pollTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly DispatcherTimer _seekTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private CancellationTokenSource? _playback;
    private long _requestVersion;
    private bool _loaded, _updating, _polling, _closing, _allowClose, _modelLoaded, _modelDirty;
    private bool _drawing;
    private Point _drawStart, _drawEnd;
    private int _pendingFrame;
    private int _navigationPending;
    private string _displayedFrame = "", _selectedAnnotationId = "";
    private string _lastPredictionError = "";
    private string _overlaySignature = "", _classesSignature = "";
    private int _selectedPrediction = -1;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);

    public BossDebuggerWindow()
    {
        InitializeComponent();
        Title = "攻击调试工具";
        string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AttackDebugger", "AttackDebugger.ico");
        if (File.Exists(iconPath)) AppWindow.SetIcon(iconPath);
        nint handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        double scale = GetDpiForWindow(handle) / 96.0;
        AppWindow.Resize(new SizeInt32((int)(1280 * scale), (int)(840 * scale)));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = (int)(1100 * scale);
            presenter.PreferredMinimumHeight = (int)(760 * scale);
        }
        AppWindow.Closing += Window_Closing;
        RootShell.KeyDown += Shell_KeyDown;
        foreach (TextBox input in new[] { ModelPython, ModelWeights, ModelDevice })
            input.TextChanged += (_, _) =>
            {
                if (_updating) return;
                _modelDirty = true;
                UpdateDetectionIndexAvailability();
            };
        foreach (NumberBox input in new[] { ModelSize, ModelEpochs, ModelBatch, ModelConfidence })
            input.ValueChanged += (_, _) =>
            {
                if (_updating) return;
                _modelDirty = true;
                if (ReferenceEquals(input, ModelSize) || ReferenceEquals(input, ModelConfidence)) UpdateDetectionIndexAvailability();
            };
        foreach (TextBox input in new[] { MuMuFolder, LiveWorker, RecordRoot })
            input.TextChanged += (_, _) => { if (!_updating) _modelDirty = true; };
        foreach (NumberBox input in new[] { MuMuIndex, RecordFps })
            input.ValueChanged += (_, _) => { if (!_updating) _modelDirty = true; };
        RecordCodec.SelectionChanged += (_, _) => { if (!_updating) _modelDirty = true; };
        _pollTimer.Tick += PollTimer_Tick;
        _seekTimer.Tick += async (_, _) =>
        {
            _seekTimer.Stop();
            await RunAsync(() => SeekAsync(_pendingFrame));
        };
    }

    private async void Shell_Loaded(object sender, RoutedEventArgs e)
    {
        if (_loaded) return;
        _loaded = true;
        await RunAsync(async () =>
        {
            _bridge = new BossDebuggerBridge(BossDebuggerBridge.FindRepository());
            await CommandAsync("init", loadModel: true);
            string[] arguments = Environment.GetCommandLineArgs();
            string? project = Argument(arguments, "--project");
            string? video = Argument(arguments, "--video");
            if (!string.IsNullOrWhiteSpace(project))
                await CommandAsync("open_project", new JsonObject { ["path"] = project }, loadModel: true);
            if (!string.IsNullOrWhiteSpace(video))
                await CommandAsync("open_video", new JsonObject { ["path"] = video });
            _pollTimer.Start();
            ShowNotice("人工标注和显式无目标帧会纳入下轮训练；回放修正后可继续重训。", InfoBarSeverity.Informational);
        });
    }

    private static string? Argument(string[] values, string name)
    {
        int index = Array.IndexOf(values, name);
        return index >= 0 && index + 1 < values.Length ? values[index + 1] : null;
    }

    private async Task RunAsync(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            StopPlayback();
            if (!_allowClose) ShowNotice(error.Message, InfoBarSeverity.Error);
        }
    }

    private async Task<JsonObject> CommandAsync(string command, JsonObject? arguments = null,
        bool loadModel = false, CancellationToken cancellationToken = default)
    {
        if (_bridge is null) throw new InvalidOperationException("视频组件尚未就绪。");
        cancellationToken.ThrowIfCancellationRequested();
        if (IsFrameWrite(command))
        {
            if (!CanEditFrame) throw new InvalidOperationException(FrameNavigationPending
                ? "正在切换画面，请等待后再修改当前帧。" : "当前帧不属于标注片段，仅可预览。请先选择标注片段。");
            StopPlayback();
            arguments = arguments?.DeepClone().AsObject() ?? new JsonObject();
            arguments["expected_source_id"] ??= _state["source_id"]?.DeepClone();
            arguments["expected_frame_index"] ??= CurrentFrame;
        }
        bool navigation = command is "frame" or "select_source" or "open_video" or "open_project" or "split";
        long version = ++_requestVersion;
        if (navigation)
        {
            ++_navigationPending;
            _drawing = false;
            _attackPick = "";
            VideoCanvas.ReleasePointerCaptures();
            UpdateFrameEditingAvailability();
            RenderOverlay();
        }
        try
        {
            // A sent navigation still changes backend state after playback is stopped.
            // Keep editing blocked until its response arrives, even if playback was cancelled.
            JsonObject state = await _bridge.SendAsync(command, arguments, navigation ? CancellationToken.None : cancellationToken);
            if (version == _requestVersion && !_allowClose)
                await RenderAsync(state, version, loadModel);
            return state;
        }
        finally
        {
            if (navigation)
            {
                --_navigationPending;
                if (!_allowClose) UpdateFrameEditingAvailability();
            }
        }
    }

    private static bool IsFrameWrite(string command) => command is "add_box" or "edit_box" or "delete_box"
        or "accept_prediction" or "review" or "split" or "anchor" or "set_origin" or "observe_point"
        or "delete_observation" or "add_step" or "edit_step" or "delete_step" or "set_motion" or "fit_motion";

    private async void PollTimer_Tick(object? sender, object e)
    {
        if (_bridge is null || _polling || _closing || _drawing || _playback is not null || FrameNavigationPending) return;
        _polling = true;
        long version = _requestVersion;
        try
        {
            JsonObject state = await _bridge.SendAsync("status", null, CancellationToken.None);
            if (version == _requestVersion && !_allowClose) await RenderAsync(state, version);
        }
        catch (Exception error)
        {
            _pollTimer.Stop();
            ShowNotice(error.Message, InfoBarSeverity.Error);
        }
        finally { _polling = false; }
    }

    private static string Text(JsonNode? node, string fallback = "") => node?.ToString() ?? fallback;
    private static int Integer(JsonNode? node, int fallback = 0) =>
        int.TryParse(Text(node), out int result) ? result : fallback;
    private static double Number(JsonNode? node, double fallback = 0) =>
        double.TryParse(Text(node), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out double result) ? result : fallback;
    private static bool Flag(JsonNode? node) => bool.TryParse(Text(node), out bool value) && value;
    private JsonArray Annotations => _state["annotations"] as JsonArray ?? new JsonArray();
    private JsonArray Predictions => _state["predictions"] as JsonArray ?? new JsonArray();
    private int CurrentFrame => Integer(_state["frame_index"]);
    private int FrameCount => Integer(_state["frame_count"]);
    private JsonObject? CurrentSource => (_state["sources"] as JsonArray)?.OfType<JsonObject>()
        .FirstOrDefault(source => Text(source["id"]) == Text(_state["source_id"]));
    private int SourceStart => Integer(CurrentSource?["start_frame"]);
    private int SourceEnd => Integer(CurrentSource?["end_frame_exclusive"], FrameCount) - 1;
    private bool HasFrame => FrameCount > 0 && Integer(_state["width"]) > 0;
    private bool LivePreviewActive => Flag(_state["live_preview"]?["running"]);
    private bool FrameNavigationPending => _navigationPending > 0 || _seekTimer.IsEnabled;
    private bool FrameInSource => _state["frame_in_source"] is not null ? Flag(_state["frame_in_source"])
        : HasFrame && CurrentFrame >= SourceStart && CurrentFrame <= SourceEnd;
    private bool CanEditFrame => HasFrame && !LivePreviewActive && !FrameNavigationPending && FrameInSource;
    private string FrameIdentity(JsonObject state) => Text(state["source_id"]) + ":" + Text(state["frame_index"]);

    private void UpdateFrameEditingAvailability()
    {
        bool editable = CanEditFrame;
        DrawToggle.IsEnabled = AnnotationsList.IsEnabled = editable;
        RelabelButton.IsEnabled = DeleteBoxButton.IsEnabled = AcceptPredictionButton.IsEnabled = editable;
        SplitButton.IsEnabled = editable;
        ReviewButton.IsEnabled = ReviewNextButton.IsEnabled = editable && Annotations.Count == 0;
        AttackTools.IsEnabled = editable;
        SplitChoice.IsEnabled = !LivePreviewActive && !FrameNavigationPending;
        UpdateDetectionIndexAvailability();
    }

    private async Task RenderAsync(JsonObject state, long version, bool loadModel = false)
    {
        bool live = Flag(state["live_preview"]?["running"]);
        bool frameChanged = FrameIdentity(state) != FrameIdentity(_state) || live != LivePreviewActive;
        string framePath = Text(live ? state["live_preview"]?["frame_path"] : state["frame_path"]);
        BitmapImage? bitmap = null;
        if (!string.IsNullOrEmpty(framePath) && framePath != _displayedFrame)
        {
            byte[] bytes = await File.ReadAllBytesAsync(framePath);
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                writer.DetachStream();
            }
            stream.Seek(0);
            bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);
        }
        if (version != _requestVersion || _allowClose) return;
        string previousWeights = Text(_state["model"]?["weights"]);
        _state = state;
        if (live) StopPlayback();
        if (frameChanged)
        {
            _selectedAnnotationId = "";
            _selectedPrediction = -1;
            _drawing = false;
        }
        if (bitmap is not null) { VideoImage.Source = bitmap; _displayedFrame = framePath; }
        else if (string.IsNullOrEmpty(framePath)) { VideoImage.Source = null; _displayedFrame = ""; }
        _updating = true;
        try
        {
            EmptyVideo.Visibility = live || HasFrame ? Visibility.Collapsed : Visibility.Visible;
            string path = Text(state["path"]);
            FileTitle.Text = string.IsNullOrEmpty(path) ? "未命名工程" : Path.GetFileName(path);
            if (Flag(state["dirty"]) || _modelDirty) FileTitle.Text += " · 未保存";
            Title = "攻击调试工具 · " + FileTitle.Text;
            double seconds = Number(state["time_ms"]) / 1000;
            FrameInfo.Text = live
                ? string.IsNullOrEmpty(framePath) ? "实机录像 · 等待首帧"
                    : $"实机录像 · 帧 {Text(state["live_preview"]?["index"])} / 最新 {Text(state["live_preview"]?["latest_index"])} · {Integer(state["live_preview"]?["width"])} × {Integer(state["live_preview"]?["height"])}"
                : HasFrame
                ? $"帧 {CurrentFrame + 1:N0} / {FrameCount:N0} · {seconds:F3} 秒 · {Integer(state["width"])} × {Integer(state["height"])}"
                : "尚未导入视频";
            if (HasFrame && !live && !FrameInSource) FrameInfo.Text += " · 片段外，仅预览";
            Timeline.Maximum = FrameNumber.Maximum = Math.Max(0, FrameCount - 1);
            Timeline.Minimum = FrameNumber.Minimum = 0;
            Timeline.Value = FrameNumber.Value = CurrentFrame;
            Timeline.IsEnabled = FrameNumber.IsEnabled = PlayButton.IsEnabled = HasFrame && !live;
            PreviousButton.IsEnabled = NextButton.IsEnabled = HasFrame && !live;
            SourceChoice.IsEnabled = AnnotationTab.IsEnabled = !live;
            UpdateFrameEditingAvailability();
            OpenVideoButton.IsEnabled = OpenProjectButton.IsEnabled = !live;
            JsonObject stats = state["stats"] as JsonObject ?? new JsonObject();
            int annotatedFrames = Integer(stats["reviewed_frames"], Integer(stats["positive_frames"]) + Integer(stats["negative_frames"]));
            SummaryText.Text = stats["reviewed_frames"] is not null || stats["positive_frames"] is not null
                ? $"已标注 {annotatedFrames} 帧（无目标 {Integer(stats["negative_frames"])}）· 人工框 {Integer(stats["total_boxes"])}"
                : $"人工框 {Integer(stats["total_boxes"])}";
            RenderSources();
            RenderAnnotations();
            string split = Text(state["split"], CurrentSourceSplit());
            foreach (ComboBoxItem item in SplitChoice.Items.OfType<ComboBoxItem>())
                if (TextTag(item) == split) SplitChoice.SelectedItem = item;
            RenderAnnotationNames();
            if (loadModel || !_modelLoaded)
            {
                RenderModel();
                RenderLiveSettings(state);
                _modelLoaded = true;
                _modelDirty = false;
            }
            else if (previousWeights != Text(state["model"]?["weights"]))
                ModelWeights.Text = Text(state["model"]?["weights"]);
            JsonObject job = state["job"] as JsonObject ?? new JsonObject();
            string jobState = Text(job["state"], "idle");
            TrainStatus.Text = jobState switch
            {
                "running" => "正在训练本轮人工标注和无目标帧；回放修正将在下次训练生效", "completed" => "训练完成，可回放检查并继续修正",
                "failed" => "训练失败，请查看日志", "cancelled" => "训练已取消",
                _ => File.Exists(ModelWeights.Text) ? "已载入检测权重，可回放检查" : "尚未训练"
            };
            JobProgress.IsIndeterminate = jobState == "running";
            string log = job["log"] is JsonArray lines ? string.Join(Environment.NewLine, lines.Select(line => Text(line))) : Text(job["log"]);
            if (TrainingLog.Text != log) TrainingLog.Text = log;
            if (jobState == "failed" && !string.IsNullOrWhiteSpace(Text(job["error"])))
                TrainStatus.Text = "训练失败：" + Text(job["error"]);
            string predictionError = Text(state["prediction_error"]);
            if (predictionError.Length > 0 && predictionError != _lastPredictionError)
                ShowNotice("模型检测失败：" + predictionError, InfoBarSeverity.Error);
            _lastPredictionError = predictionError;
        }
        finally { _updating = false; }
        RenderAttackState(state);
        RenderDetectionIndex(state);
        RenderOverlay();
    }

    private static string TextTag(ComboBoxItem item) => item.Tag?.ToString() ?? "";

    private string CurrentSourceSplit() => Text(CurrentSource?["split"], "train");

    private void RenderSources()
    {
        string selectedId = Text(_state["source_id"]);
        string signature = string.Join("|", (_state["sources"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
            .Select(source => source.ToJsonString()));
        if (SourceChoice.Tag?.ToString() != signature)
        {
            SourceChoice.Items.Clear();
            foreach (JsonObject source in (_state["sources"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                SourceChoice.Items.Add(new ComboBoxItem
                {
                    Content = $"{Text(source["name"])} · 第 {Integer(source["start_frame"]) + 1}–{Integer(source["end_frame_exclusive"])} 帧",
                    Tag = Text(source["id"])
                });
            SourceChoice.Tag = signature;
        }
        SourceChoice.SelectedItem = SourceChoice.Items.OfType<ComboBoxItem>().FirstOrDefault(item => TextTag(item) == selectedId);
    }

    private void RenderAnnotations() => RenderFrameAnnotations();

    private void RenderModel()
    {
        JsonObject model = _state["model"] as JsonObject ?? new JsonObject();
        ModelPython.Text = Text(model["python"], _bridge?.Python ?? "");
        ModelWeights.Text = Text(model["weights"]);
        ModelDevice.Text = Text(model["device"], "cpu");
        ModelSize.Value = Number(model["imgsz"], 640);
        ModelEpochs.Value = Number(model["epochs"], 50);
        ModelBatch.Value = Number(model["batch"], 8);
        ModelConfidence.Value = Number(model["conf"], 0.25);
    }

    private void ShowNotice(string message, InfoBarSeverity severity)
    {
        Notice.Message = message;
        Notice.Severity = severity;
        Notice.IsOpen = true;
    }

    private async Task<string?> PickFileAsync(params string[] extensions)
    {
        var picker = new FileOpenPicker(AppWindow.Id);
        foreach (string extension in extensions) picker.FileTypeFilter.Add(extension);
        return (await picker.PickSingleFileAsync())?.Path;
    }

    private async void OpenVideo_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        StopPlayback();
        string? path = await PickFileAsync(".mp4", ".m4s", ".mkv", ".avi", ".mov", ".webm");
        if (path is not null) await CommandAsync("open_video", new JsonObject { ["path"] = path });
    });

    private async void OpenProject_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        StopPlayback();
        if (!await ConfirmSaveAsync()) return;
        string? path = await PickFileAsync(".json");
        if (path is not null) await CommandAsync("open_project", new JsonObject { ["path"] = path }, loadModel: true);
    });

    private async Task<bool> SaveProjectAsync()
    {
        if (_modelDirty) await CommandAsync("settings", ModelSettings(), loadModel: true);
        string path = Text(_state["path"]);
        if (string.IsNullOrWhiteSpace(path))
        {
            var picker = new FileSavePicker(AppWindow.Id) { SuggestedFileName = "boss-project" };
            picker.FileTypeChoices.Add("调试项目", new List<string> { ".json" });
            var file = await picker.PickSaveFileAsync();
            if (file is null) return false;
            path = file.Path;
        }
        await CommandAsync("save", new JsonObject { ["path"] = path });
        ShowNotice("项目已保存。", InfoBarSeverity.Success);
        return true;
    }

    private async void Save_Click(object sender, RoutedEventArgs e) => await RunAsync(async () => { await SaveProjectAsync(); });

    private async Task<bool> ConfirmSaveAsync()
    {
        if (!Flag(_state["dirty"]) && !_modelDirty) return true;
        var dialog = new ContentDialog
        {
            XamlRoot = RootShell.XamlRoot, Title = "保存当前项目？", Content = "当前标注有未保存的修改。",
            PrimaryButtonText = "保存", SecondaryButtonText = "不保存", CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        ContentDialogResult result = await dialog.ShowAsync();
        return result == ContentDialogResult.Secondary || result == ContentDialogResult.Primary && await SaveProjectAsync();
    }

    private async void AddName_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        string name = NameInput.Text.Trim();
        if (name.Length == 0) { ShowNotice("输入一个名称，例如玩家、Boss 或攻击特效。", InfoBarSeverity.Informational); return; }
        await CommandAsync("add_class", new JsonObject { ["name"] = name });
    });

    private void NameInput_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (_updating || args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        sender.ItemsSource = AnnotationNames()
            .Where(name => name.Contains(sender.Text, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    private void NameInput_SuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args) => sender.Text = args.SelectedItem?.ToString() ?? "";

    private void Timeline_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_updating || !HasFrame) return;
        StopPlayback();
        _pendingFrame = (int)Math.Round(e.NewValue);
        ++_requestVersion;
        _seekTimer.Stop();
        _seekTimer.Start();
        UpdateFrameEditingAvailability();
    }

    private async void FrameNumber_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_updating || !HasFrame || double.IsNaN(args.NewValue)) return;
        await RunAsync(() => SeekAsync((int)Math.Round(args.NewValue)));
    }

    private async Task SeekAsync(int frame)
    {
        StopPlayback();
        _seekTimer.Stop();
        await LoadFrameAsync(frame);
    }

    private async Task LoadFrameAsync(int frame, CancellationToken token = default)
    {
        if (!HasFrame || LivePreviewActive) return;
        _selectedAnnotationId = "";
        _selectedPrediction = -1;
        _drawing = false;
        await CommandAsync("frame", new JsonObject { ["index"] = Math.Clamp(frame, 0, FrameCount - 1) }, cancellationToken: token);
    }

    private async void Previous_Click(object sender, RoutedEventArgs e) => await RunAsync(() => SeekAsync(CurrentFrame - 1));
    private async void Next_Click(object sender, RoutedEventArgs e) => await RunAsync(() => SeekAsync(CurrentFrame + 1));

    private void StopPlayback()
    {
        _playback?.Cancel();
        _playback = null;
        PlayButton.Content = "播放";
    }

    private async void Play_Click(object sender, RoutedEventArgs e) => await PlayAsync();

    private async Task PlayAsync()
    {
        if (_playback is not null) { StopPlayback(); return; }
        if (!HasFrame || LivePreviewActive || FrameNavigationPending) return;
        _seekTimer.Stop();
        var playback = new CancellationTokenSource();
        _playback = playback;
        PlayButton.Content = "暂停";
        await RunAsync(async () =>
        {
            while (!playback.IsCancellationRequested)
            {
                double previousTime = Number(_state["time_ms"]);
                var elapsed = Stopwatch.StartNew();
                while (Flag(_state["prediction_pending"]))
                {
                    await Task.Delay(15, playback.Token);
                    await CommandAsync("status", cancellationToken: playback.Token);
                }
                playback.Token.ThrowIfCancellationRequested();
                if (CurrentFrame >= FrameCount - 1) break;
                await LoadFrameAsync(CurrentFrame + 1, playback.Token);
                double remaining = Number(_state["time_ms"]) - previousTime - elapsed.Elapsed.TotalMilliseconds;
                if (remaining > 0) await Task.Delay(TimeSpan.FromMilliseconds(remaining), playback.Token);
            }
        });
        if (ReferenceEquals(_playback, playback)) StopPlayback();
        playback.Dispose();
    }

    private async void Review_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (!CanEditFrame || Annotations.Count > 0) return;
        StopPlayback();
        await CommandAsync("review");
    });
    private async void ReviewNext_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (!CanEditFrame || Annotations.Count > 0) return;
        StopPlayback();
        await CommandAsync("review");
        await LoadFrameAsync(CurrentFrame + 1);
    });

    private async void SourceChoice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || SourceChoice.SelectedItem is not ComboBoxItem item) return;
        await RunAsync(async () =>
        {
            StopPlayback();
            await CommandAsync("select_source", new JsonObject { ["source_id"] = TextTag(item) });
        });
    }

    private async void SplitChoice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || !HasFrame || LivePreviewActive || FrameNavigationPending || SplitChoice.SelectedItem is not ComboBoxItem item) return;
        await RunAsync(() => CommandAsync("set_split", new JsonObject { ["split"] = TextTag(item) }));
    }

    private async void Split_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        StopPlayback();
        if (!CanEditFrame) return;
        string split = SplitChoice.SelectedItem is ComboBoxItem item ? TextTag(item) : "train";
        await CommandAsync("split", new JsonObject { ["frame"] = CurrentFrame, ["split"] = split });
    });

    private JsonObject? SelectedAnnotation => Annotations.OfType<JsonObject>()
        .FirstOrDefault(item => Text(item["id"]) == _selectedAnnotationId);

    private void AnnotationsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || !CanEditFrame) return;
        SelectFrameAnnotation((AnnotationsList.SelectedItem as ListViewItem)?.Tag?.ToString());
    }

    private async void DeleteBox_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (!CanEditFrame) return;
        if (SelectedAnnotation is not JsonObject annotation)
        {
            ShowNotice("删除只处理人工标注。误检目标请不标注；整帧没有需要识别的目标时，点击“标记无目标帧”。", InfoBarSeverity.Informational);
            return;
        }
        await CommandAsync("delete_box", new JsonObject { ["annotation_id"] = annotation["id"]?.DeepClone() });
        _selectedAnnotationId = "";
        RenderAnnotations();
        RenderOverlay();
    });

    private async void Relabel_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (!CanEditFrame) return;
        string name = NameInput.Text.Trim();
        if (name.Length == 0)
        { ShowNotice("先输入正确名称，再应用到选中的框。", InfoBarSeverity.Informational); return; }
        if (SelectedAnnotation is JsonObject annotation)
            await CommandAsync("edit_box", new JsonObject { ["annotation_id"] = annotation["id"]?.DeepClone(), ["name"] = name });
        else if (_selectedPrediction >= 0 && _selectedPrediction < Predictions.Count)
        {
            await CommandAsync("accept_prediction", new JsonObject { ["index"] = _selectedPrediction, ["name"] = name, ["correct_prediction"] = true });
            _selectedPrediction = -1;
            RenderAnnotations();
            RenderOverlay();
            ShowNotice($"已保存为“{name}”人工修正，原始预测保留对照。重新训练后再检查模型结果。", InfoBarSeverity.Informational);
        }
        else ShowNotice("先点击一个虚线预测框或人工标注框，再应用名称。", InfoBarSeverity.Informational);
    });

    private async void AcceptPrediction_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (!CanEditFrame) return;
        StopPlayback();
        if (_selectedPrediction < 0 || _selectedPrediction >= Predictions.Count)
        { ShowNotice("先点击一个虚线预测框，再接纳为标注。", InfoBarSeverity.Informational); return; }
        string identity = FrameIdentity(_state);
        int predictionIndex = _selectedPrediction;
        string suggested = Text(Predictions[_selectedPrediction]?["class_name"]);
        string current = NameInput.Text.Trim();
        string chosen = suggested;
        if (current.Length > 0 && current != suggested)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = RootShell.XamlRoot, Title = "选择标注名称", Content = $"预测名称：{suggested}\n当前输入：{current}",
                PrimaryButtonText = "使用当前输入", SecondaryButtonText = "使用预测名称", CloseButtonText = "取消"
            };
            var answer = await dialog.ShowAsync();
            if (answer == ContentDialogResult.None) return;
            chosen = answer == ContentDialogResult.Primary ? current : suggested;
        }
        if (identity != FrameIdentity(_state) || predictionIndex != _selectedPrediction) return;
        await CommandAsync("accept_prediction", new JsonObject { ["index"] = predictionIndex, ["name"] = chosen });
        _selectedPrediction = -1;
        RenderOverlay();
    });

    private JsonObject ModelSettings() => new()
    {
        ["python"] = ModelPython.Text.Trim(), ["weights"] = ModelWeights.Text.Trim(), ["device"] = ModelDevice.Text.Trim(),
        ["imgsz"] = (int)ModelSize.Value, ["epochs"] = (int)ModelEpochs.Value,
        ["batch"] = (int)ModelBatch.Value, ["conf"] = ModelConfidence.Value,
        ["settings"] = new JsonObject
        {
            ["mumu_folder"] = MuMuFolder.Text.Trim(), ["mumu_index"] = (int)MuMuIndex.Value,
            ["worker"] = LiveWorker.Text.Trim(), ["record_root"] = RecordRoot.Text.Trim(),
            ["record_fps"] = RecordFps.Value,
            ["record_codec"] = (RecordCodec.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "FFV1"
        }
    };

    private async void Train_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        StopPlayback();
        await CommandAsync("settings", ModelSettings(), loadModel: true);
        if (!await SaveProjectAsync()) return;
        await CommandAsync("train");
    });

    private async void Replay_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        StopPlayback();
        await CommandAsync("settings", ModelSettings(), loadModel: true);
        await CommandAsync("detect", new JsonObject { ["enabled"] = true });
        ShowDetections.IsOn = true;
        if (CurrentFrame >= FrameCount - 1) await LoadFrameAsync(0);
        ShowNotice("回放检查识别结果；修正后保存并训练即可更新模型。", InfoBarSeverity.Informational);
        await PlayAsync();
    });

    private void ShowDetections_Toggled(object sender, RoutedEventArgs e)
    {
        if (_updating || _bridge is null) return;
        RenderOverlay();
    }

    private async void CancelJob_Click(object sender, RoutedEventArgs e) => await RunAsync(() => CommandAsync("cancel"));
    private async void ChooseWeights_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    { string? path = await PickFileAsync(".pt", ".onnx"); if (path is not null) ModelWeights.Text = path; });
    private async void ChoosePython_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    { string? path = await PickFileAsync(".exe"); if (path is not null) ModelPython.Text = path; });

    private static double[] Coordinates(JsonObject annotation) => (annotation["xyxy"] as JsonArray ?? new JsonArray())
        .Select(item => Number(item)).Concat(new double[4]).Take(4).ToArray();

    private (double Scale, double X, double Y) ImageTransform()
    {
        JsonNode dimensions = LivePreviewActive ? _state["live_preview"]! : _state;
        int width = Integer(dimensions["width"]), height = Integer(dimensions["height"]);
        if (width <= 0 || height <= 0) return (0, 0, 0);
        double scale = Math.Min(VideoCanvas.ActualWidth / width, VideoCanvas.ActualHeight / height);
        return (scale, (VideoCanvas.ActualWidth - width * scale) / 2, (VideoCanvas.ActualHeight - height * scale) / 2);
    }

    private Point? ImagePoint(Point point, bool clamp = false)
    {
        var transform = ImageTransform();
        if (transform.Scale <= 0) return null;
        double x = (point.X - transform.X) / transform.Scale, y = (point.Y - transform.Y) / transform.Scale;
        int width = Integer(_state["width"]), height = Integer(_state["height"]);
        if (!clamp && (x < 0 || y < 0 || x > width || y > height)) return null;
        return new Point(Math.Clamp(x, 0, width), Math.Clamp(y, 0, height));
    }

    private Brush OverlayBrush(bool prediction, bool selected = false)
    {
        string key = selected ? "SystemControlForegroundBaseHighBrush" : prediction ? "SystemFillColorCautionBrush" : "SystemControlHighlightAccentBrush";
        return Application.Current.Resources.TryGetValue(key, out object? resource) && resource is Brush brush
            ? brush : new SolidColorBrush(Colors.White);
    }

    private void RenderOverlay()
    {
        string signature = string.Join("|", FrameIdentity(_state), Integer(_state["width"]), Integer(_state["height"]),
            HasFrame, LivePreviewActive, ShowDetections?.IsOn == true, _selectedAnnotationId, _selectedPrediction,
            VideoCanvas.ActualWidth, VideoCanvas.ActualHeight, Annotations.ToJsonString(), Predictions.ToJsonString(),
            _drawing, _drawStart, _drawEnd, _drawing ? NameInput.Text : "", TimeSpread?.IsOn,
            _state["motion_plan"]?.ToJsonString(), _state["motion_rows"]?.ToJsonString(), Text(_state["motion_time_ms"]),
            _state["flash_band"]?.ToJsonString());
        if (_overlaySignature == signature) return;
        _overlaySignature = signature;
        VideoCanvas.Children.Clear();
        if (!HasFrame || LivePreviewActive) return;
        foreach (JsonObject annotation in Annotations.OfType<JsonObject>())
            DrawBox(Coordinates(annotation), Text(annotation["class_name"]), false, Text(annotation["id"]) == _selectedAnnotationId);
        if (ShowDetections?.IsOn == true)
            for (int index = 0; index < Predictions.Count; index++)
                if (Predictions[index] is JsonObject prediction)
                    DrawBox(Coordinates(prediction), $"{Text(prediction["class_name"])} {Number(prediction["confidence"]):P0}", true, index == _selectedPrediction);
        if (_drawing)
            DrawBox(new[] { Math.Min(_drawStart.X, _drawEnd.X), Math.Min(_drawStart.Y, _drawEnd.Y),
                Math.Max(_drawStart.X, _drawEnd.X), Math.Max(_drawStart.Y, _drawEnd.Y) }, NameInput.Text.Trim(), false, true);
        DrawAttackOverlay();
    }

    private void DrawBox(double[] box, string label, bool prediction, bool selected)
    {
        var transform = ImageTransform();
        double left = transform.X + box[0] * transform.Scale, top = transform.Y + box[1] * transform.Scale;
        Brush brush = OverlayBrush(prediction, selected);
        var rectangle = new Rectangle
        {
            Width = Math.Max(1, (box[2] - box[0]) * transform.Scale), Height = Math.Max(1, (box[3] - box[1]) * transform.Scale),
            Stroke = brush, StrokeThickness = selected ? 3 : 2, IsHitTestVisible = false
        };
        if (prediction) rectangle.StrokeDashArray = new DoubleCollection { 4, 3 };
        Canvas.SetLeft(rectangle, left);
        Canvas.SetTop(rectangle, top);
        VideoCanvas.Children.Add(rectangle);
        var text = new TextBlock { Text = label, Foreground = brush, FontSize = 13, IsHitTestVisible = false };
        Canvas.SetLeft(text, left + 3);
        Canvas.SetTop(text, Math.Max(0, top - 19));
        VideoCanvas.Children.Add(text);
    }

    private static bool Contains(double[] box, Point point) => point.X >= box[0] && point.X <= box[2] && point.Y >= box[1] && point.Y <= box[3];

    private void VideoCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => RenderOverlay();

    private void VideoCanvas_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!CanEditFrame || !e.GetCurrentPoint(VideoCanvas).Properties.IsLeftButtonPressed) return;
        Point? point = ImagePoint(e.GetCurrentPoint(VideoCanvas).Position);
        if (point is null) return;
        if (HandleAttackPoint(point.Value)) { e.Handled = true; return; }
        StopPlayback();
        _seekTimer.Stop();
        if (DrawToggle.IsChecked == true)
        {
            _selectedAnnotationId = "";
            _selectedPrediction = -1;
            _drawStart = _drawEnd = point.Value;
            _drawing = VideoCanvas.CapturePointer(e.Pointer);
            RenderAnnotations();
            RenderOverlay();
            e.Handled = true;
            return;
        }
        foreach (JsonObject annotation in Annotations.OfType<JsonObject>().Reverse())
            if (Contains(Coordinates(annotation), point.Value))
            {
                SelectFrameAnnotation("manual:" + Text(annotation["id"]));
                e.Handled = true;
                return;
            }
        if (ShowDetections.IsOn)
            for (int index = Predictions.Count - 1; index >= 0; index--)
                if (Predictions[index] is JsonObject prediction && Contains(Coordinates(prediction), point.Value))
                {
                    SelectFrameAnnotation("prediction:" + index);
                    e.Handled = true;
                    return;
                }
        SelectFrameAnnotation(null);
        e.Handled = true;
    }

    private void VideoCanvas_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_drawing || !CanEditFrame) return;
        _drawEnd = ImagePoint(e.GetCurrentPoint(VideoCanvas).Position, true) ?? _drawEnd;
        RenderOverlay();
        e.Handled = true;
    }

    private async void VideoCanvas_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_drawing || !CanEditFrame) return;
        _drawEnd = ImagePoint(e.GetCurrentPoint(VideoCanvas).Position, true) ?? _drawEnd;
        _drawing = false;
        VideoCanvas.ReleasePointerCapture(e.Pointer);
        double x1 = Math.Min(_drawStart.X, _drawEnd.X), y1 = Math.Min(_drawStart.Y, _drawEnd.Y);
        double x2 = Math.Max(_drawStart.X, _drawEnd.X), y2 = Math.Max(_drawStart.Y, _drawEnd.Y);
        RenderOverlay();
        e.Handled = true;
        if (x2 - x1 < 2 || y2 - y1 < 2) return;
        string identity = FrameIdentity(_state);
        await RunAsync(async () =>
        {
            string name = NameInput.Text.Trim();
            if (name.Length == 0)
            {
                var input = new TextBox { Header = "名称", PlaceholderText = "例如玩家、Boss、攻击特效" };
                var dialog = new ContentDialog
                {
                    XamlRoot = RootShell.XamlRoot, Title = "为这个框命名", Content = input,
                    PrimaryButtonText = "添加标注", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
                name = input.Text.Trim();
                if (name.Length == 0) { ShowNotice("名称不能为空，请重新画框。", InfoBarSeverity.Informational); return; }
                NameInput.Text = name;
            }
            if (identity != FrameIdentity(_state)) return;
            await CommandAsync("add_box", new JsonObject { ["name"] = name, ["xyxy"] = new JsonArray(x1, y1, x2, y2) });
        });
    }

    private void VideoCanvas_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        _drawing = false;
        VideoCanvas.ReleasePointerCaptures();
        RenderOverlay();
    }

    private async void Shell_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            DrawToggle.IsChecked = false;
            e.Handled = true;
            return;
        }
        if (e.OriginalSource is TextBox or AutoSuggestBox or NumberBox || !HasFrame || LivePreviewActive) return;
        if (e.Key is VirtualKey.Left or VirtualKey.Right)
        {
            e.Handled = true;
            await RunAsync(() => SeekAsync(CurrentFrame + (e.Key == VirtualKey.Left ? -1 : 1)));
        }
    }

    private async void Window_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose) return;
        args.Cancel = true;
        if (_closing) return;
        _closing = true;
        StopPlayback();
        _seekTimer.Stop();
        _pollTimer.Stop();
        bool close = false;
        await RunAsync(async () =>
        {
            if (!await ConfirmSaveAsync()) return;
            if (_bridge is not null) await _bridge.DisposeAsync();
            close = true;
        });
        if (close)
        {
            _allowClose = true;
            Close();
        }
        else
        {
            _closing = false;
            _pollTimer.Start();
        }
    }
}
