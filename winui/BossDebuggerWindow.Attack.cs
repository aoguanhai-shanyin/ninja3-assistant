using System.Text.Json.Nodes;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Path = System.IO.Path;

namespace Ninja3Assistant;

public sealed partial class BossDebuggerWindow
{
    private string _attackBossId = "", _attackMoveId = "", _attackPlanKey = "", _attackParameters = "", _attackPick = "";
    private string _attackFlashGeometry = "";
    private bool _renderingAttack, _liveEventsAttached, _liveActionPending;

    private JsonObject? AttackPlan => _state["motion_plan"] as JsonObject;
    private JsonObject? SelectedAttackMove => (_state["moves"] as JsonArray)?.OfType<JsonObject>()
        .FirstOrDefault(move => Text(move["id"]) == _attackMoveId);

    private void RenderAttackState(JsonObject state)
    {
        _renderingAttack = true;
        try
        {
            var bosses = (state["bosses"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToArray();
            var moves = (state["moves"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToArray();
            var plan = state["motion_plan"] as JsonObject;
            string planKey = Text(state["source_id"]) + ":" + Text(plan?["move_id"]) + ":" + Text(plan?["anchor_frame"]);
            if (_attackPlanKey != planKey)
            {
                _attackPlanKey = planKey;
                _attackPick = "";
                if (moves.FirstOrDefault(move => Text(move["id"]) == Text(plan?["move_id"])) is { } move)
                {
                    _attackBossId = Text(move["boss_id"]);
                    _attackMoveId = Text(move["id"]);
                }
            }
            _attackBossId = SyncAttackChoice(BossChoice, bosses, _attackBossId);
            _attackMoveId = SyncAttackChoice(MoveChoice, moves.Where(move => Text(move["boss_id"]) == _attackBossId), _attackMoveId);
            var steps = SelectedAttackMove?["steps"] as JsonArray ?? new JsonArray();
            bool dynamicFlash = steps.OfType<JsonObject>().Any(step => Text(step["action"]) == "DodgeFlash");
            FlashGeometryTools.Visibility = dynamicFlash ? Visibility.Visible : Visibility.Collapsed;
            JsonObject? flashGeometry = SelectedAttackMove?["flash_geometry"] as JsonObject;
            string flashKey = _attackMoveId + ":" + flashGeometry?.ToJsonString();
            if (_attackFlashGeometry != flashKey)
            {
                _attackFlashGeometry = flashKey;
                FlashOffsetY.Value = Number(flashGeometry?["offset_y"], 20);
                FlashHalfHeight.Value = Number(flashGeometry?["half_height"], 45);
            }
            string stepsKey = _attackMoveId + ":" + steps.ToJsonString();
            if (StepsList.Tag?.ToString() != stepsKey)
            {
                int selected = StepsList.SelectedIndex;
                StepsList.Items.Clear();
                foreach (JsonObject step in steps.OfType<JsonObject>())
                    StepsList.Items.Add($"{Integer(step["offset_ms"]),5} ms  {AttackActionName(Text(step["action"]))}  · 按住 {Integer(step["hold_ms"])} ms");
                StepsList.Tag = stepsKey;
                StepsList.SelectedIndex = selected >= 0 && selected < steps.Count ? selected : -1;
            }
            string parametersKey = plan?["parameters"]?.ToJsonString() ?? "";
            if (_attackParameters != parametersKey)
            {
                _attackParameters = parametersKey;
                RopeY.Value = Number(plan?["parameters"]?["rope_y"]);
                JumpSpeed.Value = Number(plan?["parameters"]?["jump_speed"]);
                Gravity.Value = Number(plan?["parameters"]?["gravity"]);
                FlipTime.Value = Number(plan?["parameters"]?["flip_ms"]);
                Reaction.Value = Number(plan?["parameters"]?["reaction_ms"]);
            }
            int observations = (plan?["observations"] as JsonArray)?.Count ?? 0;
            AttackInfo.Text = plan is null ? "选择招式，在视频起手帧点击定位，再选择角色起点。"
                : $"起手：帧 {Integer(plan["anchor_frame"]) + 1} · 角色起点：" +
                  (plan["origin"] is JsonObject origin ? $"({Number(origin["x"]):F0}, {Number(origin["y"]):F0})" : "未选择") +
                  $" · {observations} 个实测采样";
            if (plan?["calibration"] is JsonObject calibration)
                AttackInfo.Text += $"\n校准误差：{Number(calibration["rmse_before"]):F2} → {Number(calibration["rmse_after"]):F2} 像素";
            if (dynamicFlash)
                AttackInfo.Text += flashGeometry is null ? "\n应用一闪区域后，可从起手位置提前选择躲法。"
                    : "\n按起手位置推算直线危险带，结合执行时角色位置选择躲法，已安全则保持；轨迹只预览到动态动作之前。";
            RenderLiveState(state);
        }
        finally { _renderingAttack = false; }
    }

    private static string SyncAttackChoice(ComboBox choice, IEnumerable<JsonObject> rows, string selected)
    {
        var entries = rows.ToArray();
        string signature = string.Join("|", entries.Select(row => Text(row["id"]) + ":" + Text(row["name"])));
        if (choice.Tag?.ToString() != signature)
        {
            choice.Items.Clear();
            foreach (JsonObject row in entries)
                choice.Items.Add(new ComboBoxItem { Content = Text(row["name"]), Tag = Text(row["id"]) });
            choice.Tag = signature;
        }
        choice.SelectedItem = choice.Items.OfType<ComboBoxItem>().FirstOrDefault(item => TextTag(item) == selected)
            ?? choice.Items.OfType<ComboBoxItem>().FirstOrDefault();
        return (choice.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";
    }

    private static string AttackActionName(string action) => action switch
    {
        "Jump" => "跳跃", "FlipUp" => "翻到绳上", "FlipDown" => "翻到绳下",
        "Drop" => "下落", "Roll" => "翻滚", "Wait" => "等待", "DodgeFlash" => "按位置躲闪", _ => action
    };

    private void BossChoice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_renderingAttack) return;
        _attackBossId = (BossChoice.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";
        _attackMoveId = "";
        RenderAttackState(_state);
    }

    private void MoveChoice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_renderingAttack) return;
        _attackMoveId = (MoveChoice.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";
        RenderAttackState(_state);
    }

    private void StepsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_renderingAttack || SelectedAttackMove?["steps"] is not JsonArray steps || StepsList.SelectedIndex < 0) return;
        if (steps[StepsList.SelectedIndex] is not JsonObject step) return;
        StepDelay.Value = Number(step["offset_ms"]);
        StepHold.Value = Number(step["hold_ms"]);
        StepAction.SelectedItem = StepAction.Items.OfType<ComboBoxItem>().FirstOrDefault(item => TextTag(item) == Text(step["action"]));
    }

    private Task AttackCommandAsync(string command, JsonObject? args = null) => RunAsync(async () =>
    {
        StopPlayback();
        await CommandAsync(command, args);
    });

    private async void AddBoss_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        string name = BossName.Text.Trim();
        var state = await CommandAsync("add_boss", new JsonObject { ["name"] = name });
        _attackBossId = Text((state["bosses"] as JsonArray)?.OfType<JsonObject>().LastOrDefault(boss => Text(boss["name"]) == name)?["id"]);
        _attackMoveId = "";
        RenderAttackState(state);
    });
    private async void AddMove_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        string name = MoveName.Text.Trim();
        var state = await CommandAsync("add_move", new JsonObject { ["boss_id"] = _attackBossId,
            ["name"] = name, ["class_name"] = MoveClass.Text.Trim() });
        _attackMoveId = Text((state["moves"] as JsonArray)?.OfType<JsonObject>().LastOrDefault(move =>
            Text(move["boss_id"]) == _attackBossId && Text(move["name"]) == name)?["id"]);
        RenderAttackState(state);
    });
    private async void Anchor_Click(object sender, RoutedEventArgs e) =>
        await AttackCommandAsync("anchor", new JsonObject { ["move_id"] = _attackMoveId, ["frame_index"] = CurrentFrame });

    private async void DetectedAnchor_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        StopPlayback();
        string onset = Text(SelectedAttackMove?["class_name"]);
        if (!CanEditFrame || onset.Length == 0 ||
            !Predictions.OfType<JsonObject>().Any(box => Text(box["class_name"]) == onset))
        {
            ShowNotice("先选择板子，并在检测回放中停到已识别出对应起手类别的帧。", InfoBarSeverity.Informational);
            return;
        }
        JsonObject? player = Predictions.OfType<JsonObject>().Where(box => Text(box["class_name"]) == "player")
            .OrderByDescending(box => Number(box["confidence"])).FirstOrDefault();
        string identity = FrameIdentity(_state);
        long anchorVersion = _requestVersion + 1;
        await CommandAsync("anchor", new JsonObject { ["move_id"] = _attackMoveId, ["frame_index"] = CurrentFrame });
        if (player is not null && _requestVersion == anchorVersion && identity == FrameIdentity(_state))
        {
            double[] box = Coordinates(player);
            await CommandAsync("set_origin", new JsonObject { ["x"] = (box[0] + box[2]) / 2, ["y"] = (box[1] + box[3]) / 2 });
        }
    });

    private void VideoCommands_Opening(object sender, object e)
    {
        StopPlayback();
        _seekTimer.Stop();
        foreach (MenuFlyoutItem item in ((MenuFlyout)sender).Items.OfType<MenuFlyoutItem>())
            item.IsEnabled = CanEditFrame && SelectedAttackMove is not null;
    }

    private async void VideoStep_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEditFrame || !RequireAttackPlan()) return;
        double offset = Number(_state["motion_time_ms"], -1);
        if (offset < 0) { ShowNotice("当前帧在起手之前，请跳到起手之后插入动作。", InfoBarSeverity.Informational); return; }
        string action = ((MenuFlyoutItem)sender).Tag?.ToString() ?? "Wait";
        StepDelay.Value = Math.Round(offset);
        StepAction.SelectedItem = StepAction.Items.OfType<ComboBoxItem>().FirstOrDefault(item => TextTag(item) == action);
        await AttackCommandAsync("add_step", AttackStepArguments());
    }

    private bool RequireAttackPlan()
    {
        if (!CanEditFrame)
        {
            ShowNotice(FrameNavigationPending ? "正在切换画面，请稍后再修改动作。" : "当前帧仅可预览，请先选择标注片段内的帧。", InfoBarSeverity.Informational);
            return false;
        }
        StopPlayback();
        if (AttackPlan is not null && Text(AttackPlan["move_id"]) == _attackMoveId) return true;
        ShowNotice("先选择招式并定位起手帧。", InfoBarSeverity.Informational);
        return false;
    }

    private void PickOrigin_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireAttackPlan()) return;
        StopPlayback();
        _attackPick = "origin";
        ShowNotice("在画面中点击当前帧角色的中心位置。", InfoBarSeverity.Informational);
    }

    private void ObservePoint_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireAttackPlan()) return;
        StopPlayback();
        _attackPick = "observation";
        ShowNotice("在不同动作帧点击真实角色中心；采样后再执行参数校准。", InfoBarSeverity.Informational);
    }

    private bool HandleAttackPoint(Point point)
    {
        if (_attackPick.Length == 0) return false;
        if (!CanEditFrame) { _attackPick = ""; return true; }
        string mode = _attackPick;
        _attackPick = "";
        var args = new JsonObject { ["x"] = point.X, ["y"] = point.Y };
        if (mode == "observation") args["frame_index"] = CurrentFrame;
        _ = AttackCommandAsync(mode == "origin" ? "set_origin" : "observe_point", args);
        return true;
    }

    private JsonObject AttackStepArguments() => new()
    {
        ["action"] = (StepAction.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Wait",
        ["offset_ms"] = (int)StepDelay.Value, ["hold_ms"] = (int)StepHold.Value
    };

    private async void AddStep_Click(object sender, RoutedEventArgs e)
    {
        if (RequireAttackPlan()) await AttackCommandAsync("add_step", AttackStepArguments());
    }
    private async void UpdateStep_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireAttackPlan() || StepsList.SelectedIndex < 0) return;
        var args = AttackStepArguments();
        args["index"] = StepsList.SelectedIndex;
        await AttackCommandAsync("edit_step", args);
    }
    private async void DeleteStep_Click(object sender, RoutedEventArgs e)
    {
        if (RequireAttackPlan() && StepsList.SelectedIndex >= 0)
            await AttackCommandAsync("delete_step", new JsonObject { ["index"] = StepsList.SelectedIndex });
    }
    private async void ApplyMotion_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireAttackPlan()) return;
        var parameters = AttackPlan?["parameters"]?.DeepClone().AsObject() ?? new JsonObject();
        parameters["rope_y"] = RopeY.Value;
        parameters["jump_speed"] = JumpSpeed.Value;
        parameters["gravity"] = Gravity.Value;
        parameters["flip_ms"] = FlipTime.Value;
        parameters["reaction_ms"] = Reaction.Value;
        await AttackCommandAsync("set_motion", new JsonObject { ["parameters"] = parameters });
    }

    private async void ApplyFlashGeometry_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireAttackPlan()) return;
        await AttackCommandAsync("set_flash_geometry", new JsonObject { ["geometry"] = new JsonObject
        {
            ["offset_y"] = FlashOffsetY.Value, ["half_height"] = FlashHalfHeight.Value
        } });
    }

    private async void FitMotion_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (!RequireAttackPlan()) return;
        var choice = new ComboBox { Header = "校准参数", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var option in new[] { ("both", "跳跃初速与重力"), ("jump_speed", "跳跃初速"), ("gravity", "重力"), ("flip_ms", "翻转耗时") })
            choice.Items.Add(new ComboBoxItem { Content = option.Item2, Tag = option.Item1 });
        choice.SelectedIndex = 0;
        var dialog = new ContentDialog { XamlRoot = RootShell.XamlRoot, Title = "用真实采样校准", Content = choice,
            PrimaryButtonText = "校准", CloseButtonText = "取消" };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        string selected = (choice.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "both";
        var names = selected == "both" ? new JsonArray("jump_speed", "gravity") : new JsonArray(selected);
        await CommandAsync("fit_motion", new JsonObject { ["parameter_names"] = names });
    });

    private void TimeSpread_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_renderingAttack && _loaded) RenderOverlay();
    }

    private void DrawAttackOverlay()
    {
        if (!HasFrame || !FrameInSource || LivePreviewActive || AttackPlan is not JsonObject plan) return;
        var transform = ImageTransform();
        if (transform.Scale <= 0) return;
        double width = Number(_state["width"]);
        var rows = (_state["motion_rows"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToArray();
        var blue = new SolidColorBrush(Colors.DeepSkyBlue);
        var measured = new SolidColorBrush(Colors.Orange);
        double rope = Number(plan["parameters"]?["rope_y"]);
        VideoCanvas.Children.Add(new Line { X1 = transform.X, X2 = transform.X + width * transform.Scale,
            Y1 = transform.Y + rope * transform.Scale, Y2 = transform.Y + rope * transform.Scale,
            Stroke = blue, Opacity = .5, StrokeDashArray = new DoubleCollection { 6, 5 }, IsHitTestVisible = false });
        if (_state["flash_band"] is JsonObject band && CurrentFrame == Integer(band["anchor_frame"]))
        {
            double top = Math.Max(0, Number(band["top"]));
            double bottom = Math.Min(Number(_state["height"]), Number(band["bottom"]));
            var area = new Rectangle { Width = width * transform.Scale,
                Height = Math.Max(0, bottom - top) * transform.Scale, Fill = measured,
                Opacity = .15, IsHitTestVisible = false };
            Canvas.SetLeft(area, transform.X);
            Canvas.SetTop(area, transform.Y + top * transform.Scale);
            VideoCanvas.Children.Add(area);
            double lineY = transform.Y + Number(band["center_y"]) * transform.Scale;
            VideoCanvas.Children.Add(new Line { X1 = transform.X, X2 = transform.X + width * transform.Scale,
                Y1 = lineY, Y2 = lineY, Stroke = measured, StrokeThickness = 2,
                StrokeDashArray = new DoubleCollection { 6, 5 }, IsHitTestVisible = false });
        }
        if (rows.Length > 0)
        {
            double maxMs = Math.Max(1, Number(rows[^1]["ms"]));
            var path = new Polyline { Stroke = blue, StrokeThickness = 2, IsHitTestVisible = false };
            foreach (JsonObject row in rows)
                path.Points.Add(new Point(transform.X + (TimeSpread.IsOn ? Number(row["ms"]) / maxMs * width : Number(row["x"])) * transform.Scale,
                    transform.Y + Number(row["y"]) * transform.Scale));
            VideoCanvas.Children.Add(path);
            double currentMs = Number(_state["motion_time_ms"], -1);
            if (currentMs >= 0 && currentMs <= maxMs)
            {
                JsonObject current = rows.MinBy(row => Math.Abs(Number(row["ms"]) - currentMs))!;
                DrawAttackPoint(Number(current["x"]), Number(current["y"]), blue, 12);
            }
            DrawAttackCaption(TimeSpread.IsOn ? $"横轴：起手后时间 0–{maxMs:F0} ms · 蓝点：当前帧屏幕预测" : "横轴：屏幕位置 · 蓝点：当前帧屏幕预测", transform.X + 8, transform.Y + 8, blue);
        }
        foreach (JsonObject sample in (plan["observations"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            if (Integer(sample["frame_index"]) == CurrentFrame)
                DrawAttackPoint(Number(sample["x"]), Number(sample["y"]), measured, 9);
        if (plan["origin"] is JsonObject origin)
            DrawAttackPoint(Number(origin["x"]), Number(origin["y"]), measured, 7);
    }

    private void DrawAttackPoint(double x, double y, Brush brush, double diameter)
    {
        var transform = ImageTransform();
        var point = new Ellipse { Width = diameter, Height = diameter, Fill = brush, IsHitTestVisible = false };
        Canvas.SetLeft(point, transform.X + x * transform.Scale - diameter / 2);
        Canvas.SetTop(point, transform.Y + y * transform.Scale - diameter / 2);
        VideoCanvas.Children.Add(point);
    }

    private void DrawAttackCaption(string text, double x, double y, Brush brush)
    {
        var label = new TextBlock { Text = text, Foreground = brush, FontSize = 13, IsHitTestVisible = false };
        Canvas.SetLeft(label, x);
        Canvas.SetTop(label, y);
        VideoCanvas.Children.Add(label);
    }

    private async void ExportProfile_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (!RequireAttackPlan()) return;
        string? onnx = await PickFileAsync(".onnx");
        if (onnx is null) return;
        var output = new TextBox { Header = "运行配置保存路径", Text = ProfilePath.Text.Trim() };
        if (output.Text.Length == 0)
            output.Text = Path.Combine(_bridge!.Repo, "data", "experiments", "boss-debugger", "profiles", DateTime.Now.ToString("yyyyMMdd-HHmmss"), "profile.json");
        var dialog = new ContentDialog { XamlRoot = RootShell.XamlRoot, Title = "导出当前招式", Content = output,
            PrimaryButtonText = "导出", CloseButtonText = "取消" };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        await CommandAsync("export_profile", new JsonObject { ["onnx_path"] = onnx, ["output"] = output.Text.Trim() });
        ProfilePath.Text = output.Text.Trim();
        ShowNotice("运行配置与原始标注项目已导出。", InfoBarSeverity.Success);
    });
    private async void VerifyProfile_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (_liveActionPending) return;
        _liveActionPending = true;
        RenderLiveState(_state);
        try
        {
            var state = await CommandAsync("verify_profile", new JsonObject { ["profile_path"] = ProfilePath.Text.Trim() });
            ProfilePath.Text = Text(state["control"]?["profile_path"], ProfilePath.Text);
            ShowNotice("运行规则已通过 Worker 校验。", InfoBarSeverity.Success);
        }
        finally { _liveActionPending = false; RenderLiveState(_state); }
    });

    private void RenderLiveSettings(JsonObject state)
    {
        JsonObject settings = state["settings"] as JsonObject ?? new JsonObject();
        MuMuFolder.Text = Text(settings["mumu_folder"]);
        MuMuIndex.Value = Number(settings["mumu_index"], 1);
        LiveWorker.Text = Text(settings["worker"], Path.Combine(_bridge!.Repo, "build", "boss-profile-worker", "Ninja3Worker.exe"));
        RecordRoot.Text = Text(settings["record_root"], Directory.Exists("D:/")
            ? "D:/CodexArtifacts/boss-debugger" : Path.Combine(_bridge!.Repo, "data", "experiments", "boss-debugger", "recordings"));
        RecordFps.Value = Number(settings["record_fps"], 10);
        RecordCodec.SelectedItem = RecordCodec.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => TextTag(item) == Text(settings["record_codec"], "FFV1"));
    }

    private void RenderLiveState(JsonObject state)
    {
        var control = state["control"] as JsonObject ?? new JsonObject();
        var recording = state["recording"] as JsonObject ?? new JsonObject();
        var preview = state["live_preview"] as JsonObject ?? new JsonObject();
        bool connected = Flag(control["connected"]), recordingNow = Flag(recording["running"]);
        if (!_liveEventsAttached)
        {
            ProfilePath.TextChanged += (_, _) => RenderLiveState(_state);
            _liveEventsAttached = true;
        }
        if (recordingNow) _attackPick = "";
        if (RecordRoot.Text.Length == 0 && _bridge is not null)
            RecordRoot.Text = Directory.Exists("D:/") ? "D:/CodexArtifacts/boss-debugger" : Path.Combine(_bridge.Repo, "data", "experiments", "boss-debugger", "recordings");
        string workerState = Text(control["status"]?["state"], "未启动");
        bool active = workerState is "starting" or "running" or "paused" or "stopping";
        bool ready = connected && !_liveActionPending;
        string profile = ProfilePath.Text.Trim();
        bool profileExists = File.Exists(profile);
        bool verified = Flag(control["verification"]?["passed"]) && Flag(control["verification"]?["current"]) &&
            string.Equals(profile, Text(control["profile_path"]), StringComparison.OrdinalIgnoreCase);
        bool profileReady = ready && !active && !recordingNow && profileExists && verified;
        LiveStatus.Text = connected ? $"控制服务已连接 · Worker：{workerState}" : "控制服务未连接";
        if (Text(control["error"]).Length > 0) LiveStatus.Text += "\n" + Text(control["error"]);
        if (recordingNow || Integer(recording["frames"]) > 0)
            LiveStatus.Text += $"\n录像{(recordingNow ? "采集中" : "已停止")} · {Integer(recording["frames"])} 帧 · 实测 {Number(recording["measured_fps"]):F1} fps";
        if (Flag(preview["running"]))
            LiveStatus.Text += preview["index"] is null ? "\n预览：等待第一帧"
                : $"\n预览帧 {Integer(preview["index"])} · 最新采集帧 {Integer(preview["latest_index"])} · {Integer(preview["width"])} × {Integer(preview["height"])}";
        if (profile.Length > 0)
            LiveStatus.Text += !profileExists ? "\n规则：配置文件不存在" : !verified ? "\n规则：请先校验当前配置"
                : active ? "\n规则已校验，等待当前 Worker 停止" : "\n规则已校验";
        if (_liveActionPending) LiveStatus.Text += "\n正在等待操作完成";
        MuMuFolder.IsEnabled = MuMuIndex.IsEnabled = LiveWorker.IsEnabled = !connected && !_liveActionPending;
        RecordRoot.IsEnabled = RecordFps.IsEnabled = RecordCodec.IsEnabled = !recordingNow && !_liveActionPending;
        ProfilePath.IsEnabled = !_liveActionPending;
        SetAttackButton("LiveStartButton", !connected && !_liveActionPending && !recordingNow);
        SetAttackButton("LiveLaunchButton", ready && !active && !recordingNow);
        SetAttackButton("LiveObserveButton", ready && !active);
        SetAttackButton("LivePauseButton", ready && workerState == "running");
        SetAttackButton("LiveResumeButton", ready && workerState == "paused");
        SetAttackButton("LiveStopButton", ready && active);
        SetAttackButton("RecordStartButton", ready && !recordingNow);
        SetAttackButton("RecordStopButton", recordingNow && !_liveActionPending);
        SetAttackButton("OpenRecordingButton", !recordingNow && !_liveActionPending && File.Exists(Text(recording["video"])));
        SetAttackButton("ProfileObserveButton", profileReady);
        SetAttackButton("ProfileRunButton", profileReady);
    }

    private void SetAttackButton(string name, bool enabled)
    {
        if (RootShell.FindName(name) is Button button) button.IsEnabled = enabled;
    }

    private Task LiveRequestAsync(string command, JsonObject? arguments = null) => RunAsync(async () =>
    {
        if (_liveActionPending) return;
        _liveActionPending = true;
        StopPlayback();
        RenderLiveState(_state);
        try { await CommandAsync(command, arguments); }
        finally { _liveActionPending = false; RenderLiveState(_state); }
    });

    private async void LiveStart_Click(object sender, RoutedEventArgs e) =>
        await LiveRequestAsync("live_start", new JsonObject { ["folder"] = MuMuFolder.Text.Trim(),
            ["index"] = (int)MuMuIndex.Value, ["worker"] = LiveWorker.Text.Trim() });
    private Task LiveControlAsync(string action) => LiveRequestAsync("live_control", new JsonObject { ["action"] = action });
    private async void LiveLaunch_Click(object sender, RoutedEventArgs e) => await LiveControlAsync("launch");
    private async void LiveObserve_Click(object sender, RoutedEventArgs e) => await LiveControlAsync("start_observe");
    private async void LivePause_Click(object sender, RoutedEventArgs e) => await LiveControlAsync("pause");
    private async void LiveResume_Click(object sender, RoutedEventArgs e) => await LiveControlAsync("resume");
    private async void LiveStop_Click(object sender, RoutedEventArgs e) => await LiveControlAsync("stop");
    private async void RecordStart_Click(object sender, RoutedEventArgs e) =>
        await LiveRequestAsync("record_start", new JsonObject { ["output_root"] = RecordRoot.Text.Trim(),
            ["fps"] = RecordFps.Value, ["codec"] = (RecordCodec.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "FFV1" });
    private async void RecordStop_Click(object sender, RoutedEventArgs e) => await LiveRequestAsync("record_stop");
    private async void OpenRecording_Click(object sender, RoutedEventArgs e) => await LiveRequestAsync("open_recording");
    private async void ProfileObserve_Click(object sender, RoutedEventArgs e) =>
        await LiveRequestAsync("run_profile", new JsonObject { ["profile_path"] = ProfilePath.Text.Trim(), ["observe_only"] = true });
    private async void ProfileRun_Click(object sender, RoutedEventArgs e) =>
        await LiveRequestAsync("run_profile", new JsonObject { ["profile_path"] = ProfilePath.Text.Trim(), ["observe_only"] = false });
}
