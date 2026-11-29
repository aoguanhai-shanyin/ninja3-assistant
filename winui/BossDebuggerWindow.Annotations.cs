using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Ninja3Assistant;

public sealed partial class BossDebuggerWindow
{
    private bool _annotationClassMenuOpen;
    private string _selectedPredictionSignature = "";
    private string[] AnnotationNames() => (_state["classes"] as JsonArray ?? new JsonArray()).Select(name => Text(name))
        .Concat(Annotations.OfType<JsonObject>().Select(box => Text(box["class_name"])))
        .Concat(Predictions.OfType<JsonObject>().Select(box => Text(box["class_name"])))
        .Where(name => name.Length > 0).Distinct(StringComparer.Ordinal).ToArray();

    private void RenderAnnotationNames()
    {
        string[] names = AnnotationNames();
        string signature = string.Join("\n", names);
        if (_classesSignature == signature) return;
        _classesSignature = signature;
        bool updating = _updating;
        _updating = true;
        try
        {
            string? selected = AnnotationClassChoice.SelectedItem as string;
            _annotationClassMenuOpen = false;
            AnnotationClassChoice.ItemsSource = names;
            AnnotationClassChoice.SelectedItem = names.FirstOrDefault(name => name == selected);
            NameInput.ItemsSource = names;
            AnnotationFilter.ItemsSource = names.Where(name => name.Contains(AnnotationFilter.Text, StringComparison.OrdinalIgnoreCase)).ToArray();
        }
        finally { _updating = updating; }
    }

    private void RenderFrameAnnotations()
    {
        bool updating = _updating;
        _updating = true;
        try
        {
            if (_selectedPrediction >= 0 && (_selectedPrediction >= Predictions.Count ||
                _selectedPredictionSignature != FrameIdentity(_state) + "|" + Predictions[_selectedPrediction]?.ToJsonString()))
            {
                _selectedPrediction = -1;
                _selectedPredictionSignature = "";
            }
            string filter = AnnotationFilter.Text.Trim();
            string signature = FrameIdentity(_state) + "|" + Annotations.ToJsonString() + "|" + Predictions.ToJsonString() + "|" + filter;
            if (AnnotationsList.Tag?.ToString() != signature)
            {
                AnnotationsList.Items.Clear();
                foreach (JsonObject box in Annotations.OfType<JsonObject>())
                    AddFrameAnnotationRow(box, "manual:" + Text(box["id"]), "人工", filter);
                for (int index = 0; index < Predictions.Count; index++)
                    if (Predictions[index] is JsonObject box)
                        AddFrameAnnotationRow(box, "prediction:" + index, "自动", filter);
                AnnotationsList.Tag = signature;
            }
            string selected = _selectedPrediction >= 0 ? "prediction:" + _selectedPrediction
                : _selectedAnnotationId.Length > 0 ? "manual:" + _selectedAnnotationId : "";
            AnnotationsList.SelectedItem = AnnotationsList.Items.OfType<ListViewItem>().FirstOrDefault(item => item.Tag?.ToString() == selected);
            string inclusion = Annotations.Count > 0 ? "已纳入下轮训练" : Flag(_state["reviewed"]) ? "已标记无目标" : "空帧未纳入";
            SelectionText.Text = HasFrame && !FrameInSource ? "片段外，仅预览，不写入标注"
                : _selectedPrediction >= 0 ? "已选自动框：输入名称后可直接改名并接纳。"
                : _selectedAnnotationId.Length > 0 ? "已选人工框，可改名或删除。"
                : $"人工 {Annotations.Count} · 自动 {Predictions.Count} · {inclusion}";
            if (filter.Length > 0) SelectionText.Text += $" · 筛选后 {AnnotationsList.Items.Count} 框";
        }
        finally { _updating = updating; }
    }

    private void AddFrameAnnotationRow(JsonObject box, string tag, string role, string filter)
    {
        string name = Text(box["class_name"]);
        if (!name.Contains(filter, StringComparison.OrdinalIgnoreCase)) return;
        double[] coordinates = Coordinates(box);
        string confidence = role == "自动" ? $" {Number(box["confidence"]):P0}" : "";
        AnnotationsList.Items.Add(new ListViewItem
        {
            Content = $"[{role}] {name}{confidence}  ({coordinates[0]:F0}, {coordinates[1]:F0}) → ({coordinates[2]:F0}, {coordinates[3]:F0})",
            Tag = tag
        });
    }

    private void SelectFrameAnnotation(string? tag)
    {
        if (!CanEditFrame) return;
        StopPlayback();
        _attackPick = "";
        _selectedAnnotationId = "";
        _selectedPrediction = -1;
        _selectedPredictionSignature = "";
        if (tag?.StartsWith("manual:", StringComparison.Ordinal) == true)
            _selectedAnnotationId = tag[7..];
        else if (tag?.StartsWith("prediction:", StringComparison.Ordinal) == true && int.TryParse(tag[11..], out int index) && index >= 0 && index < Predictions.Count)
        {
            _selectedPrediction = index;
            _selectedPredictionSignature = FrameIdentity(_state) + "|" + Predictions[index]?.ToJsonString();
        }
        DrawToggle.IsChecked = false;
        if (SelectedAnnotation is JsonObject manual) NameInput.Text = Text(manual["class_name"]);
        else if (_selectedPrediction >= 0) NameInput.Text = Text(Predictions[_selectedPrediction]?["class_name"]);
        RenderAnnotations();
        RenderOverlay();
    }

    private void BeginDrawingAnnotationClass()
    {
        if (_updating || !_loaded || AnnotationClassChoice.SelectedItem is not string name) return;
        StopPlayback();
        _attackPick = "";
        NameInput.Text = name;
        _selectedAnnotationId = "";
        _selectedPrediction = -1;
        DrawToggle.IsChecked = true;
        RenderAnnotations();
        RenderOverlay();
    }

    private void AnnotationClassChoice_SelectionChanged(object sender, SelectionChangedEventArgs e) => BeginDrawingAnnotationClass();
    private void AnnotationClassChoice_DropDownOpened(object? sender, object e) => _annotationClassMenuOpen = _loaded && !_updating;
    private void AnnotationClassChoice_DropDownClosed(object? sender, object e)
    {
        if (!_annotationClassMenuOpen) return;
        _annotationClassMenuOpen = false;
        BeginDrawingAnnotationClass();
    }
    private void AnnotationClassChoice_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Escape) return;
        _annotationClassMenuOpen = false;
        DrawToggle.IsChecked = false;
    }

    private void DrawMode_Changed(object sender, RoutedEventArgs e)
    {
        var toggle = (ToggleButton)sender;
        toggle.Content = toggle.IsChecked == true ? "画框模式" : "选择模式";
        if (!_loaded) return;
        _drawing = false;
        VideoCanvas.ReleasePointerCaptures();
        if (toggle.IsChecked == true) { _selectedAnnotationId = ""; _selectedPrediction = -1; _attackPick = ""; }
        AnnotationModeHint.Text = toggle.IsChecked == true ? "画框：沿用当前名称连续框选；Esc 退出。" : "选择：点击画布或列表中的框，再输入名称改名。";
        RenderAnnotations();
        RenderOverlay();
    }

    private void AnnotationFilter_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs e)
    {
        if (!_loaded || _updating) return;
        sender.ItemsSource = AnnotationNames().Where(name => name.Contains(sender.Text, StringComparison.OrdinalIgnoreCase)).ToArray();
        RenderAnnotations();
    }

    private void AnnotationFilter_SuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs e)
    {
        sender.Text = e.SelectedItem?.ToString() ?? "";
        RenderAnnotations();
    }
}
