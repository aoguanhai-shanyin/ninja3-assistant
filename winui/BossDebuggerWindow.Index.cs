using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace Ninja3Assistant;

public sealed partial class BossDebuggerWindow
{
    private readonly List<int> _detectionFrames = [];
    private readonly List<(int Start, int End)> _detectionRanges = [];
    private readonly List<(double Left, double Right, int Start, int End, int Hits)> _visibleDetectionSegments = [];
    private string _detectionIndexKey = "", _timelineSourceKey = "", _timelineRequestedKey = "", _timelineDrawKey = "", _timelineFollowIdentity = "";
    private bool _detectionIndexActionPending;
    private long _timelineMetadataRequest;
    private double[] _timelineTimes = [];
    private double _timelineDuration = 1, _timelineZoom = 1;

    private bool DetectionSettingsChanged => _modelLoaded && (
        ModelPython.Text.Trim() != Text(_state["model"]?["python"]).Trim() ||
        ModelWeights.Text.Trim() != Text(_state["model"]?["weights"]).Trim() ||
        ModelDevice.Text.Trim() != Text(_state["model"]?["device"]).Trim() ||
        ModelSize.Value != Number(_state["model"]?["imgsz"]) ||
        ModelConfidence.Value != Number(_state["model"]?["conf"]));
    private string TimelineSourceKey => Text(CurrentSource?["path"]) + "|" + FrameCount;
    private bool TimelineReady => HasFrame && _timelineTimes.Length == FrameCount && _timelineSourceKey == TimelineSourceKey;

    private void RenderDetectionIndex(JsonObject state)
    {
        JsonObject index = state["detection_index"] as JsonObject ?? new JsonObject();
        JsonArray frames = index["hit_frames"] as JsonArray ?? new JsonArray();
        string key = TimelineSourceKey + ":" + Text(index["revision"]) + ":" + frames.Count;
        if (_detectionIndexKey != key)
        {
            _detectionIndexKey = key;
            _detectionFrames.Clear();
            _detectionFrames.AddRange(frames.Select(frame => Integer(frame)).Where(frame => frame >= 0));
            _detectionRanges.Clear();
            foreach (int frame in _detectionFrames)
                if (_detectionRanges.Count > 0 && _detectionRanges[^1].End == frame)
                    _detectionRanges[^1] = (_detectionRanges[^1].Start, frame + 1);
                else _detectionRanges.Add((frame, frame + 1));
        }
        EnsureDetectionTimelineInfo();
        UpdateDetectionIndexAvailability();
        DrawDetectionTimeline();
        string identity = TimelineSourceKey + ":" + CurrentFrame;
        MoveDetectionPlayhead(_timelineFollowIdentity != identity);
        _timelineFollowIdentity = identity;
    }

    private void EnsureDetectionTimelineInfo()
    {
        if (!HasFrame || _bridge is null) return;
        string key = TimelineSourceKey;
        if (_timelineSourceKey == key || _timelineRequestedKey == key) return;
        _timelineRequestedKey = key;
        _timelineSourceKey = "";
        _timelineTimes = [];
        _timelineZoom = 1;
        _timelineDrawKey = "";
        DetectionTimelineHint.Text = "正在读取录像时间信息…";
        _ = LoadDetectionTimelineInfoAsync(key, Text(CurrentSource?["path"]), FrameCount, _requestVersion, ++_timelineMetadataRequest);
    }

    private async Task LoadDetectionTimelineInfoAsync(string key, string path, int count, long version, long request)
    {
        try
        {
            JsonObject state = await _bridge!.SendAsync("timeline_info");
            if (_allowClose || request != _timelineMetadataRequest) return;
            JsonObject? info = state["timeline_info"] as JsonObject;
            JsonArray? times = info?["frame_times_ms"] as JsonArray;
            if (version != _requestVersion || key != TimelineSourceKey || times is null || times.Count != count ||
                !string.Equals(Text(info?["source_path"]), path, StringComparison.OrdinalIgnoreCase))
            {
                _timelineRequestedKey = "";
                return;
            }
            _timelineTimes = times.Select(time => Number(time)).ToArray();
            _timelineDuration = Math.Max(1, Math.Max(Number(info?["duration_ms"]), _timelineTimes[^1]));
            _timelineSourceKey = key;
            DetectionTimelineHint.Text = "点击轨道跳转；放大查看检出段，拖动底部滚动条浏览。";
            UpdateDetectionIndexAvailability();
            DrawDetectionTimeline();
            MoveDetectionPlayhead(true);
        }
        catch (Exception error)
        {
            if (!_allowClose && request == _timelineMetadataRequest)
                DetectionTimelineHint.Text = "无法读取录像时间轴：" + error.Message;
        }
    }

    private void UpdateDetectionIndexAvailability()
    {
        bool running = Text(_state["detection_index"]?["state"]) == "running";
        bool ready = HasFrame && !LivePreviewActive && !FrameNavigationPending && !_detectionIndexActionPending;
        bool settingsChanged = DetectionSettingsChanged;
        bool canNavigate = ready && !settingsChanged;
        bool training = Text(_state["job"]?["state"]) is "running" or "starting";
        ScanDetectionIndexButton.Content = running ? "停止扫描" : "扫描整段录像";
        ScanDetectionIndexButton.IsEnabled = !_detectionIndexActionPending && (running || ready && !training);
        int position = _detectionFrames.BinarySearch(CurrentFrame);
        PreviousDetectionButton.IsEnabled = canNavigate && (position >= 0 ? position - 1 : ~position - 1) >= 0;
        NextDetectionButton.IsEnabled = canNavigate && (position >= 0 ? position + 1 : ~position) < _detectionFrames.Count;
        DetectionTimelineCanvas.IsHitTestVisible = canNavigate && TimelineReady;
        DetectionTimelineMarks.Opacity = settingsChanged ? .3 : 1;
        DetectionZoomInButton.IsEnabled = TimelineReady && _timelineZoom < 256;
        DetectionZoomOutButton.IsEnabled = TimelineReady && _timelineZoom > 1;
        DetectionZoomFitButton.IsEnabled = TimelineReady && (_timelineZoom > 1 || DetectionTimelineScroll.HorizontalOffset > 0);
        JsonObject index = _state["detection_index"] as JsonObject ?? new JsonObject();
        string count = $"检出 {_detectionFrames.Count:N0} 帧";
        DetectionIndexStatus.Text = settingsChanged ? "检测设置已更改，请重新扫描" : Text(index["state"], "idle") switch
        {
            "running" => $"扫描中 {Integer(index["processed"]):N0}/{Integer(index["total"]):N0} · {count}",
            "completed" => $"扫描完成 · {count}",
            "cancelled" => $"已停止 {Integer(index["processed"]):N0}/{Integer(index["total"]):N0} · {count}",
            "failed" => "扫描失败：" + Text(index["error"], "请重试"),
            _ => "尚未扫描"
        };
    }

    private Brush TimelineBrush(string key) => Application.Current.Resources.TryGetValue(key, out object? resource) && resource is Brush brush
        ? brush : OverlayBrush(false);
    private double TimelineViewport => Math.Max(1, DetectionTimelineScroll.ViewportWidth > 0
        ? DetectionTimelineScroll.ViewportWidth : DetectionTimelineScroll.ActualWidth);
    private double TimelineX(double ms) => 8 + Math.Clamp(ms / _timelineDuration, 0, 1) * Math.Max(1, DetectionTimelineCanvas.Width - 16);
    private double TimelineMilliseconds(double x) => Math.Clamp((x - 8) / Math.Max(1, DetectionTimelineCanvas.Width - 16), 0, 1) * _timelineDuration;
    private double FrameMilliseconds(int frame) => _timelineTimes[Math.Clamp(frame, 0, _timelineTimes.Length - 1)];

    private static string TimelineTime(double milliseconds, bool precise = false)
    {
        TimeSpan time = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
        string result = time.TotalHours >= 1 ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{(int)time.TotalMinutes:00}:{time.Seconds:00}";
        return precise ? result + $".{time.Milliseconds:000}" : result;
    }

    private void DrawDetectionTimeline()
    {
        double width = Math.Max(32, TimelineViewport * _timelineZoom);
        if (DetectionTimelineCanvas.Width != width) DetectionTimelineCanvas.Width = width;
        string key = $"{_timelineSourceKey}|{_detectionIndexKey}|{width:R}|{DetectionTimelineScroll.HorizontalOffset:R}|{TimelineViewport:R}";
        if (_timelineDrawKey == key) return;
        _timelineDrawKey = key;
        DetectionTimelineMarks.Children.Clear();
        _visibleDetectionSegments.Clear();
        if (!TimelineReady) return;
        double left = DetectionTimelineScroll.HorizontalOffset, right = left + TimelineViewport;
        double firstMs = TimelineMilliseconds(left), lastMs = TimelineMilliseconds(right);
        double ideal = 90 * _timelineDuration / Math.Max(1, width - 16);
        double magnitude = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(1, ideal))));
        double unit = ideal / magnitude;
        double tick = (unit <= 1 ? 1 : unit <= 2 ? 2 : unit <= 5 ? 5 : 10) * magnitude;
        Brush grid = TimelineBrush("CardStrokeColorDefaultBrush"), secondary = TimelineBrush("TextFillColorSecondaryBrush");
        for (double ms = Math.Floor(firstMs / tick) * tick; ms <= lastMs && ms <= _timelineDuration; ms += tick)
        {
            double x = TimelineX(ms);
            DetectionTimelineMarks.Children.Add(new Line { X1 = x, X2 = x, Y1 = 16, Y2 = 60, Stroke = grid, StrokeThickness = 1 });
            var label = new TextBlock { Text = TimelineTime(ms, tick < 1000), FontSize = 10, Foreground = secondary };
            Canvas.SetLeft(label, x + 3); Canvas.SetTop(label, 0);
            DetectionTimelineMarks.Children.Add(label);
        }
        int low = 0, high = _detectionRanges.Count;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (FrameMilliseconds(_detectionRanges[middle].End) < firstMs) low = middle + 1;
            else high = middle;
        }
        double mergeGap = Math.Max(2, TimelineViewport / 300);
        for (int i = low; i < _detectionRanges.Count; i++)
        {
            var range = _detectionRanges[i];
            double start = TimelineX(FrameMilliseconds(range.Start));
            if (start > right) break;
            double end = Math.Max(start + 2, TimelineX(FrameMilliseconds(range.End)));
            start = Math.Max(start, left); end = Math.Min(end, right);
            if (end <= start) continue;
            if (_visibleDetectionSegments.Count > 0 && start <= _visibleDetectionSegments[^1].Right + mergeGap)
            {
                var previous = _visibleDetectionSegments[^1];
                _visibleDetectionSegments[^1] = (previous.Left, Math.Max(previous.Right, end), previous.Start, range.End - 1,
                    previous.Hits + range.End - range.Start);
            }
            else _visibleDetectionSegments.Add((start, end, range.Start, range.End - 1, range.End - range.Start));
        }
        Brush fill = TimelineBrush("AccentFillColorDefaultBrush"), foreground = TimelineBrush("TextOnAccentFillColorPrimaryBrush");
        foreach (var segment in _visibleDetectionSegments)
        {
            var block = new Rectangle { Width = segment.Right - segment.Left, Height = 28, Fill = fill };
            Canvas.SetLeft(block, segment.Left); Canvas.SetTop(block, 24);
            DetectionTimelineMarks.Children.Add(block);
            if (block.Width >= 96)
            {
                var label = new TextBlock { Text = $"检出 {segment.Hits} 帧", Foreground = foreground, FontSize = 11 };
                Canvas.SetLeft(label, segment.Left + 6); Canvas.SetTop(label, 29);
                DetectionTimelineMarks.Children.Add(label);
            }
        }
    }

    private void MoveDetectionPlayhead(bool follow)
    {
        DetectionPlayhead.Visibility = TimelineReady ? Visibility.Visible : Visibility.Collapsed;
        if (!TimelineReady) return;
        double x = TimelineX(FrameMilliseconds(CurrentFrame));
        DetectionPlayhead.X1 = DetectionPlayhead.X2 = x;
        double offset = DetectionTimelineScroll.HorizontalOffset;
        if (follow && (x < offset + 12 || x > offset + TimelineViewport - 12))
            DetectionTimelineScroll.ChangeView(Math.Clamp(x - TimelineViewport / 2, 0, Math.Max(0, DetectionTimelineCanvas.Width - TimelineViewport)), null, null, true);
    }

    private int TimelineFrame(double x, double y)
    {
        double ms = TimelineMilliseconds(x);
        int found = Array.BinarySearch(_timelineTimes, ms);
        int insertion = found >= 0 ? found : ~found;
        int before = Math.Clamp(insertion - 1, 0, _timelineTimes.Length - 1), after = Math.Clamp(insertion, 0, _timelineTimes.Length - 1);
        int frame = found >= 0 ? found : ms - FrameMilliseconds(before) <= FrameMilliseconds(after) - ms ? before : after;
        if (y >= 24 && y <= 52)
            foreach (var segment in _visibleDetectionSegments)
                if (x >= segment.Left && x <= segment.Right)
                {
                    int position = _detectionFrames.BinarySearch(frame);
                    int next = position >= 0 ? position : ~position;
                    int a = Math.Clamp(_detectionFrames[Math.Clamp(next - 1, 0, _detectionFrames.Count - 1)], segment.Start, segment.End);
                    int b = Math.Clamp(_detectionFrames[Math.Clamp(next, 0, _detectionFrames.Count - 1)], segment.Start, segment.End);
                    return Math.Abs(FrameMilliseconds(a) - ms) <= Math.Abs(FrameMilliseconds(b) - ms) ? a : b;
                }
        return frame;
    }

    private async void DetectionTimeline_PointerPressed(object sender, PointerRoutedEventArgs e) => await RunAsync(async () =>
    {
        if (!TimelineReady || FrameNavigationPending || LivePreviewActive || DetectionSettingsChanged ||
            !e.GetCurrentPoint(DetectionTimelineCanvas).Properties.IsLeftButtonPressed) return;
        var point = e.GetCurrentPoint(DetectionTimelineCanvas).Position;
        e.Handled = true;
        await SeekAsync(TimelineFrame(point.X, point.Y));
    });

    private void DetectionTimeline_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!TimelineReady) return;
        var point = e.GetCurrentPoint(DetectionTimelineCanvas).Position;
        int frame = TimelineFrame(point.X, point.Y);
        var range = _detectionRanges.FirstOrDefault(range => frame >= range.Start && frame < range.End);
        string hit = range.End > range.Start ? $"检出段 {range.Start + 1}–{range.End}"
            : frame < Integer(_state["detection_index"]?["processed"]) ? "未检出" : "尚未扫描";
        DetectionTimelineHint.Text = $"{TimelineTime(FrameMilliseconds(frame), true)} · 第 {frame + 1} 帧 · {hit}";
    }

    private void DetectionTimeline_PointerExited(object sender, PointerRoutedEventArgs e) =>
        DetectionTimelineHint.Text = "点击轨道跳转；放大查看检出段，拖动底部滚动条浏览。";
    private void DetectionTimeline_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (!_loaded) return;
        DrawDetectionTimeline();
        UpdateDetectionIndexAvailability();
    }
    private void DetectionTimeline_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_loaded) return;
        DrawDetectionTimeline();
        MoveDetectionPlayhead(false);
    }
    private void DetectionTimelineCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_loaded) return;
        DispatcherQueue.TryEnqueue(() => { if (!_allowClose) { DrawDetectionTimeline(); MoveDetectionPlayhead(true); } });
    }
    private void SetDetectionTimelineZoom(double zoom)
    {
        if (!TimelineReady) return;
        _timelineZoom = Math.Clamp(zoom, 1, 256);
        DrawDetectionTimeline();
        MoveDetectionPlayhead(true);
        UpdateDetectionIndexAvailability();
    }
    private void DetectionZoomIn_Click(object sender, RoutedEventArgs e) => SetDetectionTimelineZoom(_timelineZoom * 2);
    private void DetectionZoomOut_Click(object sender, RoutedEventArgs e) => SetDetectionTimelineZoom(_timelineZoom / 2);
    private void DetectionZoomFit_Click(object sender, RoutedEventArgs e) => SetDetectionTimelineZoom(1);

    private async void ScanDetectionIndex_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (_detectionIndexActionPending) return;
        StopPlayback();
        bool running = Text(_state["detection_index"]?["state"]) == "running";
        if (!running && (!HasFrame || LivePreviewActive || FrameNavigationPending)) return;
        _detectionIndexActionPending = true;
        UpdateDetectionIndexAvailability();
        try
        {
            if (running) await CommandAsync("cancel_detection_index");
            else
            {
                await CommandAsync("settings", ModelSettings(), loadModel: true);
                await CommandAsync("scan_detection_index");
            }
        }
        finally { _detectionIndexActionPending = false; UpdateDetectionIndexAvailability(); }
    });
    private async void PreviousDetection_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (FrameNavigationPending || LivePreviewActive || DetectionSettingsChanged) return;
        int position = _detectionFrames.BinarySearch(CurrentFrame);
        int previous = position >= 0 ? position - 1 : ~position - 1;
        if (previous >= 0) await SeekAsync(_detectionFrames[previous]);
    });
    private async void NextDetection_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (FrameNavigationPending || LivePreviewActive || DetectionSettingsChanged) return;
        int position = _detectionFrames.BinarySearch(CurrentFrame);
        int next = position >= 0 ? position + 1 : ~position;
        if (next < _detectionFrames.Count) await SeekAsync(_detectionFrames[next]);
    });
}
