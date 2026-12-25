using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Ninja3.MuMu;
using Windows.Graphics;
using Windows.Storage.Pickers;

namespace Ninja3Assistant;

public sealed partial class MainWindow : Window
{
    private static readonly string[] BountyGrades = ["D", "C", "B", "A"];
    private static readonly string[] DailyTasksAddedInV1 = ["pet_feed", "arena_reward", "landlady_quiz"];
    private const int DailyTasksVersion = 5;
    private const string WarmSnowTask = "warm_snow";
    private const string WarmSnowMultiTask = "warm_snow_multi";
    private const bool DefaultFamilyBossHelp = true;
    private const int DefaultWorkFps = 1, DefaultRegionalWatchFps = 20, DefaultCombatFps = 60;
    private static string WorkerExecutable => Path.Combine(AppContext.BaseDirectory, "worker", "Ninja3Worker.exe");
    private readonly string _settingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Ninja3Assistant", "settings-v2.json");
    private readonly Queue<string> _log = new();
    private Queue<string>? _shownLog;
    private bool _logChanged;
    private bool _instanceLabelsDirty;
    private string? _hiddenGlobalMessage;
    private readonly Dictionary<string, WorkerSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Settings> _profiles = new(StringComparer.OrdinalIgnoreCase);
    private Settings _defaults = new();
    private AssistantPanel? _activePanel;
    private int _nextPanelNumber = 1;
    private bool _restoringPanelLayout;
    private InstanceOption? _selectedInstance;
    private WorkerSession? SelectedSession => _selectedInstance?.Session;
    private bool AnyWorker => _sessions.Values.Any(session => session.Running);
    private bool _scanning;
    private bool _changingGameWindow;
    private bool _gameWindowActionHide = true;
    private string? _quickConfigKey;
    private bool _updatingInstances;
    private bool? _compactLayout;
    private bool? _stackWindowActions;
    private int _restoredCount;
    private string? _scannedFolder;

    private sealed record Settings
    {
        public string Folder { get; set; } = @"D:\Program Files\Netease\MuMu";
        public int? Index { get; set; }
        public string? InstanceName { get; set; }
        public int JoinIntervalMs { get; set; } = 30;
        public bool AutoReconnect { get; set; } = true;
        public int WorkFps { get; set; } = DefaultWorkFps;
        public int RegionalWatchFps { get; set; } = DefaultRegionalWatchFps;
        public int CombatFps { get; set; } = DefaultCombatFps;
        public bool ActivityEnabled { get; set; }
        public string ActivityMode { get; set; } = "daily";
        public bool WeekendEnabled { get; set; }
        public string WeekendMode { get; set; } = "daily";
        public string WeekendActivity { get; set; } = "multiplayer";
        public bool SameScreenEnabled { get; set; }
        public string SameScreenMode { get; set; } = "daily";
        public bool OniEnabled { get; set; }
        public bool BrawlEnabled { get; set; }
        public string BrawlMode { get; set; } = "daily";
        public int WeekendSquad { get; set; }
        public bool XumiEnabled { get; set; }
        public bool ReverseBountyEnabled { get; set; }
        public bool WarmSnowExplore { get; set; }
        public bool? WarmSnowDailyEnabled { get; set; }
        public bool WarmSnowMultiEnabled { get; set; }
        public int? WarmSnowMultiSquad { get; set; }
        public bool FamilyEnabled { get; set; } = true;
        public bool AbyssEnabled { get; set; }
        public bool FamilyAbyssEnabled { get; set; }
        public bool FamilyWarEnabled { get; set; }
        public bool FamilyWarAutoFill { get; set; }
        public bool FamilyBossHelp { get; set; } = DefaultFamilyBossHelp;
        public int AbyssSquad { get; set; }
        public int AbyssFirstRelay { get; set; }
        public int AbyssSecondRelay { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? AbyssPaidRelayDate { get; set; }
        public int AbyssCardFloor { get; set; } = 1;
        public string AbyssPercentMode { get; set; } = "remaining";
        public int AbyssPercentValue { get; set; } = 2;
        public bool HideGameWindow { get; set; }
        public bool DailyEnabled { get; set; }
        public string[] DailyTasks { get; set; } = ["monthly", "limited", "blessing", "weapon", "curse", "bounty_shop", "daily_shop", "village", "house", "bounty", "bounty_s", "rank", .. DailyTasksAddedInV1, "battle_pass", "regional_boss", "mail", "arena_gale"];
        public int DailyTaskOptionsVersion { get; set; }
        public string BountyGrade { get; set; } = "D";
        public int BountySquad { get; set; }
        public bool BountyActiveInvite { get; set; } = true;
        public string BountyAltName { get; set; } = "";
        public bool BountyPassiveInvite { get; set; } = true;
        public string PetFeedReward { get; set; } = "exp";
        public bool CloseToTray { get; set; } = true;
        public bool RememberCloseAction { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, Settings>? InstanceProfiles { get; set; }
    }

    private sealed record SettingsDocument(int Version, Settings Settings)
    {
        public PanelLayout? PanelLayout { get; init; }
    }
    private sealed record PanelLayout(PanelDefinition[] Panels, int? ActivePanel);
    private sealed record PanelDefinition(int Number, string Title, string? InstanceKey);
    private sealed record ControlCommand(string command);

    [JsonSerializable(typeof(SettingsDocument))]
    [JsonSerializable(typeof(PanelLayout))]
    [JsonSerializable(typeof(TrayViewDraft))]
    [JsonSerializable(typeof(ControlCommand))]
    private partial class AssistantJson : JsonSerializerContext
    {
        public static AssistantJson Indented { get; } = new(new JsonSerializerOptions { WriteIndented = true });
    }

    private sealed class WorkerSession
    {
        public Process? Process { get; set; }
        public AssistantSession? HostSnapshot { get; set; }
        public bool Running => Process is not null || HostSnapshot is { Pid: > 0 };
        public string Mode { get; set; } = "";
        public bool Paused { get; set; }
        public bool Stopping { get; set; }
        public bool CommandPending { get; set; }
        public bool WaitingForGameWindow { get; set; }
        public int Completed { get; set; }
        public string State { get; set; } = "未运行";
        public string Status { get; set; } = "可以启动当前实例。";
        public string Device { get; set; } = "识别设备：尚未检测";
        public string Probe { get; set; } = "";
        public double? Rate { get; set; }
        public RuntimeStats? Performance { get; set; }
        public long? Clicks { get; set; } = 0;
        public double? IntervalMs { get; set; }
        public Queue<string> Log { get; } = new();
    }

    private sealed partial class InstanceOption : ComboBoxItem
    {
        public required string Folder { get; init; }
        public required string Key { get; init; }
        public required int Index { get; init; }
        public required string InstanceName { get; init; }
        public nint WindowHandle { get; set; }
        public required bool Started { get; init; }
        public required WorkerSession Session { get; init; }
        public void Refresh() => Content = $"{InstanceName}  ·  #{Index}  ·  {(Session.Running
            ? Session.State : Started ? "模拟器已启动" : "模拟器未启动")}";
    }

    private sealed partial class AssistantPanel : ListViewItem
    {
        public required int Number { get; init; }
        public required string Title { get; set; }
        public TextBlock Label { get; } = new() { TextTrimming = TextTrimming.CharacterEllipsis };
        public string? InstanceKey { get; set; }
    }

    public MainWindow()
    {
        InitializeComponent();
        ActivityTabs.SelectionChanged += ActivityTabs_SelectionChanged;
        ActivityTabs.SelectedItem = IntelligenceTab;
        WeekendTabs.SelectionChanged += WeekendTabs_SelectionChanged;
        WeekendTabs.SelectedItem = MultiplayerTab;
        FamilyTabs.SelectionChanged += FamilyTabs_SelectionChanged;
        FamilyTabs.SelectedItem = AbyssTab;
        foreach (var box in new[] { BountySquadBox, AbyssSquadBox, WeekendSquadBox })
        {
            box.Items.Add("沿用当前小队");
            foreach (int number in Enumerable.Range(1, 20)) box.Items.Add($"小队 {number}");
        }
        WarmSnowMultiSquadBox.Items.Add("沿用悬赏小队设置");
        WarmSnowMultiSquadBox.Items.Add("不切换当前小队");
        foreach (int number in Enumerable.Range(1, 20)) WarmSnowMultiSquadBox.Items.Add($"小队 {number}");
        foreach (var box in new[] { AbyssFirstRelayBox, AbyssSecondRelayBox })
        {
            box.Items.Add(new ComboBoxItem { Content = "不接力" });
            for (int i = 1; i <= 3; i++) box.Items.Add(new ComboBoxItem { Content = $"候补位 {i}" });
            box.SelectionChanged += AbyssRelay_SelectionChanged;
        }
        AppWindow.Resize(new SizeInt32(1080, 760));
        Closed += Window_Closed;
        LoadSettings();
        InitializeTrayIntegration();
        AddLog("准备就绪。");
        RestoreSessionCount();
        UpdateControls();
    }

    private void RestoreSessionCount()
    {
        string[] args = Environment.GetCommandLineArgs();
        int index = Array.IndexOf(args, "--resume-settlements");
        if (index < 0 || index + 1 >= args.Length || !int.TryParse(args[index + 1], out int count) || count < 0)
            return;
        _restoredCount = count;
        CountText.Text = count.ToString();
        AddLog("已保留更新前的结算计数：" + count + " 次。");
    }

    private void LoadSettings()
    {
        var settings = new Settings();
        PanelLayout? panelLayout = null;
        try
        {
            if (File.Exists(_settingsPath))
            {
                string document = File.ReadAllText(_settingsPath);
                var saved = JsonSerializer.Deserialize(document, AssistantJson.Default.SettingsDocument);
                if (saved is not { Version: 2, Settings: { } profile })
                    throw new JsonException("无法读取当前设置版本。");
                settings = profile;
                panelLayout = saved.PanelLayout;
            }
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            AddLog("设置读取失败，已使用默认值：" + error.Message);
        }
        _defaults = settings with
        {
            InstanceProfiles = null, AbyssPaidRelayDate = null, FamilyBossHelp = DefaultFamilyBossHelp, AutoReconnect = true,
            WorkFps = DefaultWorkFps, RegionalWatchFps = DefaultRegionalWatchFps, CombatFps = DefaultCombatFps
        };
        if (settings.InstanceProfiles is not null)
            foreach (var (key, profile) in settings.InstanceProfiles)
                _profiles[key] = profile;
        // A root-only legacy opt-out belongs to the saved instance, not to new ones.
        if ((!settings.FamilyBossHelp || !settings.AutoReconnect) &&
            settings is { Index: int index, Folder: { Length: > 0 } folder })
            _profiles.TryAdd(Path.TrimEndingDirectorySeparator(folder) + "|" + index,
                _defaults with { FamilyBossHelp = settings.FamilyBossHelp, AutoReconnect = settings.AutoReconnect });
        FolderBox.Text = settings.Folder;
        LoadCloseBehaviorSettings(settings);
        ApplyOptions(settings);
        RestorePanelLayout(panelLayout);
    }

    private void ApplyOptions(Settings settings)
    {
        AutoReconnectOption.IsChecked = settings.AutoReconnect;
        JoinIntervalBox.Value = settings.JoinIntervalMs is >= 20 and <= 1000 ? settings.JoinIntervalMs : 30;
        WorkFpsBox.Value = CaptureFpsOrDefault(settings.WorkFps, DefaultWorkFps);
        RegionalWatchFpsBox.Value = CaptureFpsOrDefault(settings.RegionalWatchFps, DefaultRegionalWatchFps);
        CombatFpsBox.Value = CaptureFpsOrDefault(settings.CombatFps, DefaultCombatFps);
        ActivityEnabledSwitch.IsOn = settings.ActivityEnabled;
        ActivityModeBox.SelectedIndex = settings.ActivityMode == "continuous" ? 1 : 0;
        ActivityModeBox.IsEnabled = settings.ActivityEnabled;
        WeekendEnabledSwitch.IsOn = settings.WeekendEnabled;
        ApplyWeekendGoal(WeekendDailyGoal, WeekendCountGoal, WeekendCountSlider, settings.WeekendMode);
        SameScreenEnabledSwitch.IsOn = settings.SameScreenEnabled;
        ApplyWeekendGoal(SameScreenDailyGoal, SameScreenCountGoal, SameScreenCountSlider, settings.SameScreenMode);
        OniEnabledSwitch.IsOn = settings.OniEnabled;
        BrawlEnabledSwitch.IsOn = settings.BrawlEnabled;
        BrawlGoalBox.SelectedIndex = settings.BrawlMode switch { "silver" => 1, "unlimited" => 2, _ => 0 };
        WeekendSquadBox.SelectedIndex = settings.WeekendSquad is >= 0 and <= 20 ? settings.WeekendSquad : 0;
        WeekendTabs.SelectedItem = settings.WeekendActivity switch
        {
            "samescreen" => SameScreenTab,
            "oni" => OniTab,
            "brawl" => BrawlTab,
            _ => MultiplayerTab
        };
        XumiEnabledSwitch.IsOn = settings.XumiEnabled;
        ReverseBountyEnabledSwitch.IsOn = settings.ReverseBountyEnabled;
        FamilyEnabledSwitch.IsOn = settings.FamilyEnabled;
        AbyssEnabledSwitch.IsOn = settings.AbyssEnabled;
        FamilyAbyssEnabledSwitch.IsOn = settings.FamilyAbyssEnabled;
        FamilyWarEnabledSwitch.IsOn = settings.FamilyWarEnabled;
        FamilyWarFillSwitch.IsOn = settings.FamilyWarAutoFill;
        FamilyBossHelpSwitch.IsOn = settings.FamilyBossHelp;
        FamilyTabs.SelectedItem = settings.FamilyWarEnabled || settings.FamilyWarAutoFill ? FamilyWarTab :
            settings.FamilyAbyssEnabled ? FamilyAbyssTab : AbyssTab;
        AbyssSquadBox.SelectedIndex = settings.AbyssSquad is >= 0 and <= 20 ? settings.AbyssSquad : 0;
        AbyssSecondRelayBox.SelectedIndex = 0;
        AbyssFirstRelayBox.SelectedIndex = settings.AbyssFirstRelay is >= 0 and <= 3 ? settings.AbyssFirstRelay : 0;
        AbyssSecondRelayBox.SelectedIndex = AbyssFirstRelayBox.SelectedIndex > 0 &&
            settings.AbyssSecondRelay is >= 1 and <= 3 && settings.AbyssSecondRelay != AbyssFirstRelayBox.SelectedIndex
            ? settings.AbyssSecondRelay : 0;
        ApplyAbyssPaidRelayDate(settings.AbyssPaidRelayDate);
        AbyssCardFloorBox.Value = Math.Max(1, settings.AbyssCardFloor);
        AbyssPercentModeBox.SelectedIndex = settings.AbyssPercentMode switch { "floor" => 0, "completed" => 1, _ => 2 };
        AbyssPercentValueBox.Value = Math.Max(1, settings.AbyssPercentValue);
        DailyEnabledSwitch.IsOn = settings.DailyEnabled;
        var dailyTasks = (settings.DailyTasks ?? []).ToHashSet(StringComparer.Ordinal);
        if (settings.DailyTaskOptionsVersion < 1)
            dailyTasks.UnionWith(DailyTasksAddedInV1);
        if (settings.DailyTaskOptionsVersion < 2)
            dailyTasks.Add("battle_pass");
        if (settings.DailyTaskOptionsVersion < 3)
            dailyTasks.Add("regional_boss");
        if (settings.DailyTaskOptionsVersion < 4)
            dailyTasks.Add("mail");
        if (settings.DailyTaskOptionsVersion < 5)
            dailyTasks.Add("arena_gale");
        foreach (var option in DailyOptionsPanel.Children.OfType<CheckBox>())
            option.IsChecked = dailyTasks.Contains((string)option.Tag);
        WarmSnowExploreSwitch.IsOn = settings.WarmSnowExplore;
        WarmSnowMultiSwitch.IsOn = settings.WarmSnowMultiEnabled || dailyTasks.Contains(WarmSnowMultiTask);
        WarmSnowMultiSquadBox.SelectedIndex = settings.WarmSnowMultiSquad is int snowSquad and >= 0 and <= 20
            ? snowSquad + 1 : 0;
        WarmSnowEnabledSwitch.IsOn = settings.WarmSnowDailyEnabled ?? dailyTasks.Contains(WarmSnowTask);
        DailyOptionsControl.IsEnabled = settings.DailyEnabled;
        BountyGradeSlider.Value = Math.Max(0, Array.IndexOf(BountyGrades, settings.BountyGrade));
        BountySquadBox.SelectedIndex = settings.BountySquad is >= 0 and <= 20 ? settings.BountySquad : 0;
        BountyActiveInviteOption.IsChecked = settings.BountyActiveInvite;
        BountyAltNameBox.Text = settings.BountyAltName ?? "";
        BountyPassiveInviteOption.IsChecked = settings.BountyPassiveInvite;
        UpdateBountyOptions();
        PetFeedRewardBox.SelectedItem = PetFeedRewardBox.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(option => (string)option.Tag == settings.PetFeedReward) ?? PetFeedRewardBox.Items[0];
        PetFeedRewardBox.IsEnabled = PetFeedTaskOption.IsChecked == true;
    }

    private bool TrySettings(out Settings settings, bool requireRunning)
    {
        settings = new Settings { Folder = FolderBox.Text.Trim() };
        if (!Directory.Exists(settings.Folder))
        {
            ShowMessage("MuMu 目录不存在，请先在设备设置中选择正确目录。");
            return false;
        }
        if (_selectedInstance is not { } instance)
        {
            ScanText.Text = "请先选择一个 MuMu 实例。";
            ShowMessage(ScanText.Text);
            return false;
        }
        if (requireRunning && !instance.Started)
        {
            ScanText.Text = "所选模拟器尚未启动，请先在 MuMu 中启动并重新扫描。";
            ShowMessage(ScanText.Text);
            return false;
        }
        if (!ValidJoinInterval())
        {
            ShowMessage("抢队连点间隔请输入 20 到 1000 之间的整数毫秒。");
            return false;
        }
        if (!ValidCaptureFps(WorkFpsBox.Value) || !ValidCaptureFps(RegionalWatchFpsBox.Value) ||
            !ValidCaptureFps(CombatFpsBox.Value))
        {
            ShowMessage("采集帧率请输入 1 到 60 之间的整数。");
            return false;
        }
        if (FamilyEnabledSwitch.IsOn && FamilyAbyssEnabledSwitch.IsOn &&
            (!ValidAbyssValue(AbyssCardFloorBox) || !ValidAbyssValue(AbyssPercentValueBox)))
        {
            ShowMessage("请在家族深渊中输入大于零的整数层数或次数。");
            return false;
        }
        settings = ReadOptions(instance);
        return true;
    }

    private bool ValidJoinInterval() => JoinIntervalBox.Value is >= 20 and <= 1000 &&
        JoinIntervalBox.Value == Math.Truncate(JoinIntervalBox.Value);

    private static bool ValidCaptureFps(double value) => value is >= 1 and <= 60 && value == Math.Truncate(value);
    private static int CaptureFpsOrDefault(double value, int fallback) => ValidCaptureFps(value) ? (int)value : fallback;

    private static bool ValidAbyssValue(NumberBox box) =>
        box.Value is >= 1 and <= int.MaxValue && box.Value == Math.Truncate(box.Value);

    private Settings ReadOptions(InstanceOption instance)
    {
        var settings = new Settings
        {
            Folder = instance.Folder,
            Index = instance.Index,
            InstanceName = instance.InstanceName,
            AutoReconnect = AutoReconnectOption.IsChecked == true,
            JoinIntervalMs = ValidJoinInterval() ? (int)JoinIntervalBox.Value :
                _profiles.GetValueOrDefault(instance.Key, _defaults).JoinIntervalMs
        };
        settings.ActivityEnabled = ActivityEnabledSwitch.IsOn;
        settings.ActivityMode = ActivityModeBox.SelectedIndex == 1 ? "continuous" : "daily";
        settings.WeekendEnabled = WeekendEnabledSwitch.IsOn;
        settings.WeekendMode = ReadWeekendGoal(WeekendCountGoal, WeekendCountSlider);
        settings.SameScreenEnabled = SameScreenEnabledSwitch.IsOn;
        settings.SameScreenMode = ReadWeekendGoal(SameScreenCountGoal, SameScreenCountSlider);
        settings.OniEnabled = OniEnabledSwitch.IsOn;
        settings.BrawlEnabled = BrawlEnabledSwitch.IsOn;
        settings.BrawlMode = BrawlGoalBox.SelectedIndex switch { 1 => "silver", 2 => "unlimited", _ => "daily" };
        settings.WeekendSquad = Math.Max(0, WeekendSquadBox.SelectedIndex);
        settings.WeekendActivity = WeekendTabs.SelectedItem == BrawlTab ? "brawl" : WeekendTabs.SelectedItem == OniTab ? "oni" :
            WeekendTabs.SelectedItem == SameScreenTab ? "samescreen" : "multiplayer";
        settings.XumiEnabled = XumiEnabledSwitch.IsOn;
        settings.ReverseBountyEnabled = ReverseBountyEnabledSwitch.IsOn;
        settings.FamilyEnabled = FamilyEnabledSwitch.IsOn;
        settings.AbyssEnabled = AbyssEnabledSwitch.IsOn;
        settings.FamilyAbyssEnabled = FamilyAbyssEnabledSwitch.IsOn;
        settings.FamilyWarEnabled = FamilyWarEnabledSwitch.IsOn;
        settings.FamilyWarAutoFill = FamilyWarFillSwitch.IsOn;
        settings.FamilyBossHelp = FamilyBossHelpSwitch.IsOn;
        settings.AbyssSquad = Math.Max(0, AbyssSquadBox.SelectedIndex);
        settings.AbyssFirstRelay = Math.Max(0, AbyssFirstRelayBox.SelectedIndex);
        settings.AbyssSecondRelay = Math.Max(0, AbyssSecondRelayBox.SelectedIndex);
        ApplyAbyssPaidRelayDate(SelectedAbyssPaidRelayDate());
        settings.AbyssPaidRelayDate = SelectedAbyssPaidRelayDate();
        var prior = _profiles.GetValueOrDefault(instance.Key, _defaults);
        settings.WorkFps = CaptureFpsOrDefault(WorkFpsBox.Value, prior.WorkFps);
        settings.RegionalWatchFps = CaptureFpsOrDefault(RegionalWatchFpsBox.Value, prior.RegionalWatchFps);
        settings.CombatFps = CaptureFpsOrDefault(CombatFpsBox.Value, prior.CombatFps);
        settings.AbyssCardFloor = ValidAbyssValue(AbyssCardFloorBox) ? (int)AbyssCardFloorBox.Value : prior.AbyssCardFloor;
        settings.AbyssPercentMode = (AbyssPercentModeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "remaining";
        settings.AbyssPercentValue = ValidAbyssValue(AbyssPercentValueBox) ? (int)AbyssPercentValueBox.Value : prior.AbyssPercentValue;
        settings.HideGameWindow = _profiles.GetValueOrDefault(instance.Key, _defaults).HideGameWindow;
        settings.DailyEnabled = DailyEnabledSwitch.IsOn;
        // Retain the old per-instance key so moving the switch does not reset anyone's selection.
        var selectedTasks = DailyOptionsPanel.Children.OfType<CheckBox>()
            .Where(option => option.IsChecked == true).Select(option => (string)option.Tag);
        settings.WarmSnowExplore = WarmSnowExploreSwitch.IsOn;
        settings.WarmSnowDailyEnabled = WarmSnowEnabledSwitch.IsOn;
        IEnumerable<string> tasks = WarmSnowEnabledSwitch.IsOn || settings.WarmSnowExplore
            ? selectedTasks.Append(WarmSnowTask) : selectedTasks;
        settings.WarmSnowMultiEnabled = WarmSnowMultiSwitch.IsOn;
        settings.WarmSnowMultiSquad = WarmSnowMultiSquadBox.SelectedIndex > 0
            ? WarmSnowMultiSquadBox.SelectedIndex - 1 : null;
        settings.DailyTasks = (settings.WarmSnowMultiEnabled ? tasks.Append(WarmSnowMultiTask) : tasks).ToArray();
        settings.DailyTaskOptionsVersion = DailyTasksVersion;
        settings.BountyGrade = BountyGrades[(int)Math.Round(BountyGradeSlider.Value)];
        settings.BountySquad = Math.Max(0, BountySquadBox.SelectedIndex);
        settings.BountyActiveInvite = BountyActiveInviteOption.IsChecked == true;
        settings.BountyAltName = BountyAltNameBox.Text.Trim();
        settings.BountyPassiveInvite = BountyPassiveInviteOption.IsChecked == true;
        settings.PetFeedReward = (PetFeedRewardBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "exp";
        settings.CloseToTray = _closeToTray;
        settings.RememberCloseAction = _rememberCloseAction;
        return settings;
    }

    private bool PersistSettings(Settings settings)
    {
        try
        {
            if (_selectedInstance is not null) _profiles[_selectedInstance.Key] = settings;
            Settings profile = settings with { InstanceProfiles = _profiles, AbyssPaidRelayDate = null };
            var document = new SettingsDocument(2, profile) { PanelLayout = ReadPanelLayout() };
            WriteSettingsDocument(JsonSerializer.Serialize(document, AssistantJson.Indented.SettingsDocument));
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowMessage("保存设置失败：" + error.Message);
            return false;
        }
    }

    private void WriteSettingsDocument(string document)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
        string temp = _settingsPath + ".tmp";
        File.WriteAllText(temp, document);
        File.Move(temp, _settingsPath, true);
    }

    private bool UpdateSettingsDocument(Action<JsonObject, JsonObject> update, string failure)
    {
        try
        {
            var document = File.Exists(_settingsPath)
                ? JsonNode.Parse(File.ReadAllText(_settingsPath)) as JsonObject
                    ?? throw new JsonException("设置内容不是对象。")
                : new JsonObject { ["Version"] = 2, ["Settings"] = new JsonObject() };
            if (document["Settings"] is not JsonObject settings || document["Version"] is not JsonValue version ||
                !version.TryGetValue<int>(out int value) || value != 2)
                throw new JsonException("无法读取当前设置版本。");
            update(document, settings);
            WriteSettingsDocument(document.ToJsonString(AssistantJson.Indented.Options));
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            ShowMessage(failure + "：" + error.Message);
            return false;
        }
    }

    private async void Root_Loaded(object sender, RoutedEventArgs e)
    {
        if (AppWindowTitleBar.IsCustomizationSupported() &&
            !new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast)
        {
            var titleBar = AppWindow.TitleBar;
            titleBar.BackgroundColor = titleBar.ButtonBackgroundColor =
                titleBar.InactiveBackgroundColor = titleBar.ButtonInactiveBackgroundColor =
                    Windows.UI.Color.FromArgb(255, 19, 27, 38);
            titleBar.ForegroundColor = titleBar.ButtonForegroundColor =
                titleBar.ButtonHoverForegroundColor = titleBar.ButtonPressedForegroundColor =
                    Windows.UI.Color.FromArgb(255, 231, 238, 247);
            titleBar.InactiveForegroundColor = titleBar.ButtonInactiveForegroundColor =
                Windows.UI.Color.FromArgb(255, 161, 177, 197);
            titleBar.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(255, 48, 64, 85);
            titleBar.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(255, 36, 47, 63);
        }
        if (sender is FrameworkElement root && root.XamlRoot is not null)
        {
            double scale = root.XamlRoot.RasterizationScale;
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
            AppWindow.Resize(new SizeInt32(Math.Min((int)(1050 * scale), area.Width),
                                           Math.Min((int)(750 * scale), area.Height)));
        }
        await InitializeHostAsync();
        if (!_allowWindowClose) await ScanInstancesAsync();
    }

    private void Root_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool compact = e.NewSize.Width < 720;
        if (SidebarColumn is null || GameWindowActions is null) return;
        bool stackActions = e.NewSize.Width < 840;
        if (_stackWindowActions != stackActions)
        {
            _stackWindowActions = stackActions;
            Grid.SetColumn(GameWindowActions, stackActions ? 0 : 1);
            Grid.SetColumnSpan(GameWindowActions, stackActions ? 2 : 1);
            Grid.SetRow(GameWindowActions, stackActions ? 1 : 0);
            GameWindowActions.Margin = stackActions ? new Thickness(0, 8, 0, 0) : new Thickness(8, 0, 0, 0);
        }
        if (_compactLayout == compact) return;
        _compactLayout = compact;
        SidebarColumn.Width = new GridLength(compact ? 62 : 190);
        Sidebar.Padding = compact ? new Thickness(10, 18, 10, 18) : new Thickness(20, 26, 20, 26);
        var visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        BrandText.Visibility = NavHeading.Visibility = SidebarFooter.Visibility = visibility;
        AddPanelLabel.Visibility = SettingsNavLabel.Visibility = visibility;
        foreach (var button in new ContentControl[] { AddPanelButton, SettingsNav })
        {
            button.Padding = new Thickness(compact ? 0 : 14, 10, compact ? 0 : 14, 10);
            button.HorizontalContentAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        }
        TaskToolbar.Padding = compact ? new Thickness(16, 12, 16, 12) : new Thickness(24, 14, 24, 14);
        TaskContent.Padding = SettingsContent.Padding = compact
            ? new Thickness(16, 18, 16, 18) : new Thickness(34, 30, 34, 30);
        RefreshPanelLabels();
    }

    private void Instance_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingInstances || _activePanel is null) return;
        string? folder = null;
        if (InstanceBox.SelectedItem is InstanceOption { IsEnabled: true } instance &&
            !StringComparer.OrdinalIgnoreCase.Equals(_activePanel.InstanceKey, instance.Key))
        {
            _activePanel.InstanceKey = instance.Key;
            folder = instance.Folder;
        }
        RefreshPanelBinding();
        if (folder is not null) SavePanelLayout(folder);
    }

    private void RefreshPanelBinding()
    {
        var panels = AssistantPanels.Items.OfType<AssistantPanel>();
        var instances = InstanceBox.Items.OfType<InstanceOption>();
        _updatingInstances = true;
        foreach (var instance in instances)
            instance.IsEnabled = !panels.Any(panel => panel != _activePanel &&
                StringComparer.OrdinalIgnoreCase.Equals(panel.InstanceKey, instance.Key));
        InstanceBox.SelectedItem = instances.FirstOrDefault(instance =>
            StringComparer.OrdinalIgnoreCase.Equals(instance.Key, _activePanel?.InstanceKey));
        _updatingInstances = false;
        RefreshPanelLabels();
        SelectInstance(InstanceBox.SelectedItem as InstanceOption);
    }

    private void RefreshPanelLabels()
    {
        foreach (var panel in AssistantPanels.Items.OfType<AssistantPanel>())
        {
            var instance = InstanceBox.Items.OfType<InstanceOption>().FirstOrDefault(item =>
                StringComparer.OrdinalIgnoreCase.Equals(item.Key, panel.InstanceKey));
            string label = instance is null ? panel.Title : $"{panel.Title} · #{instance.Index}";
            panel.Label.Text = _compactLayout == true ? panel.Number.ToString() : label;
            ToolTipService.SetToolTip(panel, instance is null ? panel.Title : $"{label} {instance.InstanceName}");
        }
    }

    private void SelectInstance(InstanceOption? instance)
    {
        if (!StringComparer.OrdinalIgnoreCase.Equals(_selectedInstance?.Key, instance?.Key))
        {
            if (_selectedInstance is { } previous)
                _profiles[previous.Key] = ReadOptions(previous);
            _selectedInstance = instance;
            if (instance is not null)
                ApplyOptions(_profiles.GetValueOrDefault(instance.Key, _defaults));
        }
        else
        {
            _selectedInstance = instance;
        }
        if (instance is not null && _restoredCount > 0)
        {
            instance.Session.Completed = _restoredCount;
            _restoredCount = 0;
        }
        SettingsInstanceText.Text = instance is null ? "尚未选择实例" : $"{instance.InstanceName}（#{instance.Index}）";
        RenderSelectedSession();
        UpdateControls();
    }

    private async void Scan_Click(object sender, RoutedEventArgs e) => await ScanInstancesAsync();

    private async Task ScanInstancesAsync()
    {
        if (_exiting || _scanning) return;
        string folder = FolderBox.Text.Trim();
        bool sameFolder = string.Equals(folder, _scannedFolder, StringComparison.OrdinalIgnoreCase);
        _scanning = true;
        UpdateControls();
        ScanText.Text = "正在扫描 MuMu 多开实例…";
        try
        {
            var info = await new MuMuManager(folder).GetInfoAsync();
            var instances = new List<InstanceOption>();
            foreach (var item in info.EnumerateObject())
            {
                if (!int.TryParse(item.Name, out int index) || item.Value.ValueKind != JsonValueKind.Object) continue;
                var value = item.Value;
                string name = value.TryGetProperty("name", out var nameValue) && nameValue.ValueKind == JsonValueKind.String
                    ? nameValue.GetString() ?? "模拟器" : "模拟器";
                bool started = value.TryGetProperty("is_process_started", out var running) && running.ValueKind == JsonValueKind.True
                    && value.TryGetProperty("is_android_started", out var android) && android.ValueKind == JsonValueKind.True;
                string key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + "|" + index;
                if (!_sessions.TryGetValue(key, out var session))
                    _sessions[key] = session = new WorkerSession();
                instances.Add(new InstanceOption
                {
                    Folder = folder, Key = key, Index = index, InstanceName = name, Started = started, Session = session,
                    WindowHandle = ReadGameWindowHandle(value)
                });
            }
            int detectedCount = instances.Count;
            int runningCount = instances.Count(item => item.Started);
            // A running session must remain reachable even if MuMu temporarily omits its instance.
            instances.AddRange(InstanceBox.Items.OfType<InstanceOption>().Where(item =>
                item.Session.Running && !instances.Any(found =>
                    StringComparer.OrdinalIgnoreCase.Equals(found.Key, item.Key))));
            AddHostedInstances(instances);
            instances.Sort((a, b) => a.Index.CompareTo(b.Index));
            _scannedFolder = folder;
            _updatingInstances = true;
            InstanceBox.Items.Clear();
            foreach (var instance in instances)
            {
                instance.Refresh();
                InstanceBox.Items.Add(instance);
            }
            RefreshPanelBinding();
            ScanText.Text = detectedCount == 0 ? "未发现模拟器实例，请先在 MuMu 多开器中创建。" :
                $"已发现 {detectedCount} 个实例，其中 {runningCount} 个运行中。";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
                                      InvalidOperationException or OperationCanceledException or TimeoutException or Win32Exception)
        {
            if (!sameFolder && !AnyWorker)
            {
                _scannedFolder = null;
                _updatingInstances = true;
                InstanceBox.Items.Clear();
                RefreshPanelBinding();
            }
            // A recreated window must still be able to control a worker when MuMu's list is temporarily unavailable.
            if (Hosted && AnyWorker)
            {
                var reachable = InstanceBox.Items.OfType<InstanceOption>().ToList();
                int before = reachable.Count;
                AddHostedInstances(reachable);
                if (reachable.Count != before)
                {
                    _updatingInstances = true;
                    foreach (var instance in reachable.Skip(before))
                    {
                        instance.Refresh();
                        InstanceBox.Items.Add(instance);
                    }
                    RefreshPanelBinding();
                }
            }
            ScanText.Text = "扫描失败：" + error.Message;
            AddLog(ScanText.Text);
        }
        finally
        {
            _scanning = false;
            UpdateControls();
        }
    }

    private async void Start_Click(object sender, RoutedEventArgs e) => await StartWorkerAsync("run");
    private async void DebugStart_Click(object sender, RoutedEventArgs e) => await StartWorkerAsync("hayabusa-debug");
    private async void Probe_Click(object sender, RoutedEventArgs e) => await StartWorkerAsync("probe");

    private async void GameWindow_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedInstance is not { } instance || sender is not Button { IsEnabled: true }) return;
        bool hide = _gameWindowActionHide;
        _changingGameWindow = true;
        UpdateControls();
        try
        {
            var manager = new MuMuManager(instance.Folder);
            var info = await manager.GetInfoAsync(instance.Index);
            bool started = info.GetProperty("is_process_started").GetBoolean();
            instance.WindowHandle = ReadGameWindowHandle(info);
            if (started) await manager.SetWindowHiddenAsync(instance.Index, hide);

            var settings = _profiles.GetValueOrDefault(instance.Key, _defaults) with
            {
                Folder = instance.Folder, Index = instance.Index, InstanceName = instance.InstanceName,
                HideGameWindow = hide
            };
            if (PersistSettings(settings))
            {
                string message = hide ? "游戏窗口已隐藏。" : "游戏窗口已还原。";
                if (!started) message = hide ? "下次启动时将隐藏游戏窗口。" : "下次启动时将显示游戏窗口。";
                ShowMessage(message, instance.Session);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
            KeyNotFoundException or InvalidOperationException or Win32Exception or TimeoutException or OperationCanceledException)
        {
            ShowMessage("无法设置游戏窗口：" + error.Message, instance.Session);
        }
        finally
        {
            _changingGameWindow = false;
            UpdateControls();
        }
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int IsWindow(nint handle);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int IsWindowVisible(nint handle);

    private static nint ReadGameWindowHandle(JsonElement value) =>
        value.TryGetProperty("main_wnd", out var raw) && raw.ValueKind == JsonValueKind.String &&
        long.TryParse(raw.GetString(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long handle)
            ? (nint)handle : 0;

    private void UpdateGameWindowAction()
    {
        string state = "未选择实例";
        bool hidden = false;
        if (_selectedInstance is { } instance)
        {
            bool observed = instance.WindowHandle != 0 && IsWindow(instance.WindowHandle) != 0;
            hidden = observed ? IsWindowVisible(instance.WindowHandle) == 0 :
                _profiles.GetValueOrDefault(instance.Key, _defaults).HideGameWindow;
            state = _changingGameWindow ? "正在切换…" : observed ? (hidden ? "窗口已隐藏" : "窗口已显示") :
                (hidden ? "启动时隐藏" : "启动时显示");
        }
        _gameWindowActionHide = !hidden;
        string action = hidden ? "还原游戏窗口" : "隐藏游戏窗口";
        if (!Equals(GameWindowToggleButton.Content, action)) GameWindowToggleButton.Content = action;
        if (GameWindowState.Text != state) GameWindowState.Text = state;
    }

    private void JumpToSection_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string section }) return;
        FrameworkElement? target = section switch
        {
            "limited" => LimitedSection,
            "weekend" => WeekendSection,
            "family" => FamilySection,
            "daily" => DailySection,
            "logs" => LogSection,
            _ => null
        };
        if (target is null) return;
        var position = target.TransformToVisual(TaskContent).TransformPoint(new Windows.Foundation.Point());
        TaskScroll.ChangeView(null, Math.Max(0, position.Y - 12), null);
    }

    private async void QuickConfig_Click(object sender, RoutedEventArgs e)
    {
        if (_quickConfigKey is not null || _exiting || _scanning || _changingGameWindow ||
            _selectedInstance is not { } instance || TaskPage.XamlRoot is not { } root) return;
        _quickConfigKey = instance.Key;
        QuickConfigInstance.Text = $"{instance.InstanceName}  ·  #{instance.Index}";
        QuickConfigError.Visibility = Visibility.Collapsed;
        QuickConfigDialog.XamlRoot = root;
        UpdateControls();
        try { await QuickConfigDialog.ShowAsync(); }
        catch (InvalidOperationException) { ShowMessage("请先关闭当前弹窗，再打开通用设置。"); }
        finally
        {
            _quickConfigKey = null;
            if (_selectedInstance?.Key == instance.Key)
            {
                Settings saved = _profiles.GetValueOrDefault(instance.Key, _defaults);
                AutoReconnectOption.IsChecked = saved.AutoReconnect;
                JoinIntervalBox.Value = saved.JoinIntervalMs is >= 20 and <= 1000 ? saved.JoinIntervalMs : 30;
                WorkFpsBox.Value = CaptureFpsOrDefault(saved.WorkFps, DefaultWorkFps);
                RegionalWatchFpsBox.Value = CaptureFpsOrDefault(saved.RegionalWatchFps, DefaultRegionalWatchFps);
                CombatFpsBox.Value = CaptureFpsOrDefault(saved.CombatFps, DefaultCombatFps);
                BountySquadBox.SelectedIndex = saved.BountySquad is >= 0 and <= 20 ? saved.BountySquad : 0;
            }
        }
    }

    private void ShowQuickConfigError(string message)
    {
        QuickConfigError.Text = message;
        QuickConfigError.Visibility = Visibility.Visible;
    }

    private void QuickConfigRow_GotFocus(object sender, RoutedEventArgs e) =>
        ((Grid)sender).StartBringIntoView();

    // The dialog can invoke Save before NumberBox processes LostFocus. Read the
    // visible editor once so keyboard and pointer saves persist the same input.
    private bool TryReadQuickValue(NumberBox box, out int value)
    {
        static TextBox? Editor(DependencyObject element)
        {
            if (element is TextBox input) return input;
            int count = VisualTreeHelper.GetChildrenCount(element);
            for (int i = 0; i < count; ++i)
                if (Editor(VisualTreeHelper.GetChild(element, i)) is { } editor) return editor;
            return null;
        }

        if (int.TryParse(Editor(box)?.Text ?? box.Text, out value) &&
            value >= box.Minimum && value <= box.Maximum) return true;
        ShowQuickConfigError($"{AutomationProperties.GetName(box)}请输入 {box.Minimum}–{box.Maximum} 之间的整数。");
        box.Focus(FocusState.Programmatic);
        return false;
    }

    private void SaveQuickConfig_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        if (_selectedInstance is not { } instance || instance.Key != _quickConfigKey ||
            instance.Session.Running || _scanning || _changingGameWindow || _exiting)
        {
            ShowQuickConfigError("当前实例无法修改。请确认所选实例的任务已停止。");
            return;
        }
        if (!TryReadQuickValue(JoinIntervalBox, out int interval) ||
            !TryReadQuickValue(WorkFpsBox, out int work) ||
            !TryReadQuickValue(RegionalWatchFpsBox, out int idle) ||
            !TryReadQuickValue(CombatFpsBox, out int combat))
            return;
        bool hadProfile = _profiles.TryGetValue(instance.Key, out var previous);
        Settings settings = (previous ?? _defaults) with
        {
            Folder = instance.Folder,
            Index = instance.Index,
            InstanceName = instance.InstanceName,
            JoinIntervalMs = interval,
            AutoReconnect = AutoReconnectOption.IsChecked == true,
            WorkFps = work,
            RegionalWatchFps = idle,
            CombatFps = combat,
            BountySquad = Math.Max(0, BountySquadBox.SelectedIndex)
        };
        if (!PersistSettings(settings))
        {
            if (hadProfile) _profiles[instance.Key] = previous!;
            else _profiles.Remove(instance.Key);
            ShowQuickConfigError("保存失败，原配置保留。请检查设置文件权限后重试。");
            return;
        }
        args.Cancel = false;
        ShowMessage("通用设置已保存，下次启动任务时生效。", instance.Session);
    }

    private async Task StartWorkerAsync(string mode)
    {
        if (_exiting || _scanning) return;
        if (!string.Equals(FolderBox.Text.Trim(), _scannedFolder, StringComparison.OrdinalIgnoreCase))
        {
            await ScanInstancesAsync();
            if (_exiting || !string.Equals(FolderBox.Text.Trim(), _scannedFolder, StringComparison.OrdinalIgnoreCase)) return;
        }
        if (SelectedSession is not { Running: false } session ||
            !TrySettings(out var settings, requireRunning: mode != "run"))
            return;
        if (mode == "run" && settings.DailyEnabled && settings.DailyTasks.Length == 0)
        {
            ShowMessage("请至少选择一项每日清理任务。");
            return;
        }
        string? weekend = WeekendOptions(settings);
        bool family = settings.FamilyEnabled;
        // The limited activity is independent of the daily cleanup master switch.
        string[] dailyTasks = settings.DailyTasks.Where(task => task is WarmSnowTask or WarmSnowMultiTask ||
            settings.DailyEnabled && (family || task is not ("blessing" or "family_boss"))).ToArray();
        if (mode == "run" && !(dailyTasks.Length > 0 || settings.ActivityEnabled || settings.XumiEnabled ||
            settings.ReverseBountyEnabled || family && (settings.AbyssEnabled || settings.FamilyAbyssEnabled ||
            settings.FamilyWarEnabled || settings.FamilyWarAutoFill || settings.FamilyBossHelp) || weekend is not null))
        {
            ShowMessage("请先开启至少一项任务。");
            return;
        }
        if (!PersistSettings(settings)) return;
        string executable = WorkerExecutable;
        if (!File.Exists(executable))
        {
            ShowMessage("缺少运行组件 Ninja3Worker.exe，请检查程序文件是否完整。");
            return;
        }
        try
        {
            var info = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = AppContext.BaseDirectory
            };
            info.ArgumentList.Add("--mode");
            info.ArgumentList.Add(mode);
            if (settings.HideGameWindow && mode != "probe") info.ArgumentList.Add("--hide-game-window");
            info.ArgumentList.Add("--folder");
            info.ArgumentList.Add(settings.Folder);
            info.ArgumentList.Add("--index");
            info.ArgumentList.Add(settings.Index!.Value.ToString());
            info.ArgumentList.Add("--join-interval-ms");
            info.ArgumentList.Add(settings.JoinIntervalMs.ToString());
            if (mode == "run")
            {
                if (!settings.AutoReconnect) info.ArgumentList.Add("--no-auto-reconnect");
                info.ArgumentList.Add("--work-fps");
                info.ArgumentList.Add(settings.WorkFps.ToString(CultureInfo.InvariantCulture));
                info.ArgumentList.Add("--regional-watch-fps");
                info.ArgumentList.Add(settings.RegionalWatchFps.ToString(CultureInfo.InvariantCulture));
                info.ArgumentList.Add("--combat-fps");
                info.ArgumentList.Add(settings.CombatFps.ToString(CultureInfo.InvariantCulture));
            }
            if (mode == "run" && dailyTasks.Contains(WarmSnowMultiTask, StringComparer.Ordinal) &&
                settings.WarmSnowMultiSquad is int snowSquad and >= 0 and <= 20)
            {
                info.ArgumentList.Add("--warm-snow-multi-squad");
                info.ArgumentList.Add(snowSquad.ToString(CultureInfo.InvariantCulture));
            }
            if (mode == "run" && settings.BountySquad > 0)
            {
                info.ArgumentList.Add("--bounty-squad");
                info.ArgumentList.Add(settings.BountySquad.ToString(CultureInfo.InvariantCulture));
            }
            if (mode == "run" && settings.ActivityEnabled)
            {
                info.ArgumentList.Add("--activity-enabled");
                info.ArgumentList.Add("--activity-mode");
                info.ArgumentList.Add(settings.ActivityMode);
            }
            if (mode == "run" && weekend is not null)
            {
                info.ArgumentList.Add("--weekend-rotation");
                info.ArgumentList.Add(weekend);
                if (settings.WeekendSquad > 0)
                {
                    info.ArgumentList.Add("--weekend-squad");
                    info.ArgumentList.Add(settings.WeekendSquad.ToString(CultureInfo.InvariantCulture));
                }
            }

            if (mode == "run" && settings.XumiEnabled)
                info.ArgumentList.Add("--xumi-enabled");
            if (mode == "run" && settings.ReverseBountyEnabled)
                info.ArgumentList.Add("--reverse-bounty-enabled");
            if (mode == "run" && family && settings.AbyssEnabled)
                info.ArgumentList.Add("--abyss-enabled");
            if (mode == "run" && family && settings.FamilyWarEnabled)
                info.ArgumentList.Add("--family-war-enabled");
            if (mode == "run" && family && settings.FamilyWarAutoFill)
                info.ArgumentList.Add("--family-war-autofill");
            if (mode == "run" && family && settings.FamilyBossHelp)
                info.ArgumentList.Add("--family-boss-help");
            if (mode == "run" && family && settings.FamilyAbyssEnabled)
            {
                info.ArgumentList.Add("--family-abyss-enabled");
                info.ArgumentList.Add("--abyss-squad");
                info.ArgumentList.Add(settings.AbyssSquad.ToString(CultureInfo.InvariantCulture));
                info.ArgumentList.Add("--abyss-first-relay");
                info.ArgumentList.Add(settings.AbyssFirstRelay.ToString(CultureInfo.InvariantCulture));
                info.ArgumentList.Add("--abyss-second-relay");
                info.ArgumentList.Add(settings.AbyssSecondRelay.ToString(CultureInfo.InvariantCulture));
                if (settings.AbyssPaidRelayDate is { } paidDate)
                {
                    info.ArgumentList.Add("--abyss-paid-relay-date");
                    info.ArgumentList.Add(paidDate);
                }
                info.ArgumentList.Add("--abyss-card-floor");
                info.ArgumentList.Add(settings.AbyssCardFloor.ToString(CultureInfo.InvariantCulture));
                info.ArgumentList.Add("--abyss-percent-mode");
                info.ArgumentList.Add(settings.AbyssPercentMode);
                info.ArgumentList.Add("--abyss-percent-value");
                info.ArgumentList.Add(settings.AbyssPercentValue.ToString(CultureInfo.InvariantCulture));
            }
            if (mode == "run" && dailyTasks.Length > 0)
            {
                info.ArgumentList.Add("--daily-tasks");
                foreach (string task in dailyTasks) info.ArgumentList.Add(task);
                if (settings.WarmSnowExplore) info.ArgumentList.Add("--warm-snow-explore");
                bool regularBounty = dailyTasks.Contains("bounty");
                if (regularBounty)
                {
                    info.ArgumentList.Add("--bounty-grade");
                    info.ArgumentList.Add(settings.BountyGrade);
                }
                if (regularBounty || dailyTasks.Contains("bounty_s") || dailyTasks.Contains("bounty_order"))
                {
                    if (!settings.BountyActiveInvite) info.ArgumentList.Add("--no-bounty-active-invite");
                    else if (!string.IsNullOrWhiteSpace(settings.BountyAltName))
                    {
                        info.ArgumentList.Add("--bounty-alt-name");
                        info.ArgumentList.Add(settings.BountyAltName);
                    }
                    if (!settings.BountyPassiveInvite) info.ArgumentList.Add("--no-bounty-passive-invite");
                }
                if (dailyTasks.Contains("pet_feed"))
                {
                    info.ArgumentList.Add("--pet-feed-reward");
                    info.ArgumentList.Add(settings.PetFeedReward);
                }
            }
            if (Hosted)
            {
                await StartHostedWorkerAsync(session, info, mode);
                return;
            }
            var process = Process.Start(info) ?? throw new InvalidOperationException("无法启动运行组件");
            session.Process = process;
            session.Mode = mode;
            session.WaitingForGameWindow = mode == "run";
            session.Paused = session.Stopping = session.CommandPending = false;
            session.Rate = null;
            session.Performance = null;
            session.Clicks = 0;
            session.IntervalMs = null;
            session.State = mode == "probe" ? "正在检测" : "正在启动";
            if (mode == "probe") session.Probe = "正在检查连接…";
            ShowMessage(mode == "probe" ? "正在检查模拟器连接和识别设备…" :
                mode == "hayabusa-debug" ? "场景调试：仅观察所选实例，不发送战斗动作…" :
                "正在连接模拟器并初始化识别…", session);
            RefreshSession(session);
            _ = ObserveWorkerAsync(session, process, settings.Index.Value);
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException or OperationCanceledException or UnauthorizedAccessException)
        {
            if (mode == "probe") session.Probe = "启动失败：" + error.Message;
            ShowMessage("启动失败：" + error.Message, session);
            RefreshSession(session);
        }
    }

    private async Task ObserveWorkerAsync(WorkerSession session, Process process, int index)
    {
        async Task ReadEventsAsync()
        {
            while (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!ReferenceEquals(session.Process, process)) return;
                    HandleWorkerLine(session, line);
                });
            }
        }
        try
        {
            var output = ReadEventsAsync();
            var errors = WorkerDiagnostics.DrainAsync(process, index);
            await process.WaitForExitAsync();
            await Task.WhenAll(output, errors);
            int code = process.ExitCode;
            DispatcherQueue.TryEnqueue(() => WorkerExited(session, process, code));
        }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (ReferenceEquals(session.Process, process)) ShowMessage("运行组件已中断：" + error.Message, session);
                WorkerExited(session, process, -1);
            });
        }
    }

    private void HandleWorkerLine(WorkerSession session, string line)
    {
        if (!line.TrimStart().StartsWith('{')) return;
        try
        {
            using var json = JsonDocument.Parse(line);
            var root = json.RootElement;
            string? kind = root.GetProperty("event").GetString();
            var value = root.GetProperty("value");
            switch (kind)
            {
                case "window-ready":
                    session.WaitingForGameWindow = false;
                    break;
                case "backend":
                    session.Device = "识别设备：" + value.GetString();
                    break;
                case "status":
                    if (session.State == "正在启动") session.State = "运行中";
                    if (value.ValueKind == JsonValueKind.String) ShowMessage(value.GetString() ?? "", session);
                    break;
                case "hayabusa_hit":
                    if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("message", out var hit) && hit.GetString() is { } damage)
                        AddLog(damage, session);
                    return;
                case "state":
                    bool wasPaused = session.Paused;
                    session.Paused = value.GetString() == "paused";
                    if (!session.Stopping)
                        session.State = value.GetString() switch { "paused" => "已暂停", "stopped" => "已停止", _ => "运行中" };
                    if (session.Paused && !wasPaused) ShowMessage("已暂停，继续后会重新识别当前画面。", session);
                    else if (!session.Paused && wasPaused) ShowMessage("正在继续，重新识别当前画面…", session);
                    break;
                case "diagnostic":
                    AddLog(value.GetString() ?? "", session);
                    break;
                case "metrics":
                    session.Performance = RuntimeStats.Read(value);
                    if (value.TryGetProperty("recognitionHz", out var rate))
                    {
                        session.Rate = session.Performance?.RecognitionHz ?? rate.GetDouble();
                        session.Clicks = value.GetProperty("touch").GetProperty("executed").GetInt64();
                    }
                    else
                    {
                        session.Rate = value.GetProperty("fps").GetDouble();
                        session.Clicks = value.TryGetProperty("clicks", out var clicks)
                            ? clicks.GetInt32() : null;
                    }
                    if (value.TryGetProperty("join_interval_ms", out var interval) && interval.ValueKind == JsonValueKind.Number)
                        session.IntervalMs = interval.GetDouble();
                    if (ReferenceEquals(SelectedSession, session)) RenderMetrics(session);
                    return;
                case "kill":
                    session.Completed += value.GetInt32();
                    AddLog("已确认结算，累计 " + session.Completed + " 次。", session);
                    if (ReferenceEquals(SelectedSession, session)) RenderMetrics(session);
                    return;
                case "probe":
                    session.Device = "识别设备：" + value.GetProperty("backend").GetString();
                    session.Probe = "连接成功：实例画面 " + value.GetProperty("width").GetInt32() + " × " +
                        value.GetProperty("height").GetInt32() + "，" + value.GetProperty("page").GetString() + "。";
                    ShowMessage(session.Probe, session);
                    break;
                case "error":
                    if (session.Mode == "probe") session.Probe = "连接检查失败：" + value.GetString();
                    ShowMessage(session.Mode == "probe" ? session.Probe : "任务异常：" + value.GetString(), session);
                    break;
                default:
                    return;
            }
            RefreshSession(session);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            AddLog("无法读取运行状态：" + error.Message, session);
        }
    }

    private void WorkerExited(WorkerSession session, Process process, int exitCode)
    {
        if (!ReferenceEquals(session.Process, process)) return;
        session.Process = null;
        process.Dispose();
        session.Stopping = session.Paused = session.CommandPending = session.WaitingForGameWindow = false;
        session.State = exitCode == 0 ? "未运行" : "异常退出";
        if (exitCode != 0)
        {
            if (session.Mode == "probe") session.Probe = "连接检查组件已退出，代码：" + exitCode;
            ShowMessage("运行组件已退出，代码：" + exitCode, session);
        }
        else if (session.Mode is "run" or "hayabusa-debug") ShowMessage("任务已结束。", session);
        RefreshSession(session);
    }

    private async void Pause_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedSession is not { Running: true, Stopping: false, CommandPending: false } session ||
            session.Mode is not ("run" or "hayabusa-debug")) return;
        string command = session.Paused ? "resume" : "pause";
        if (Hosted) await SendHostedCommandAsync(session, command);
        else if (session.Process is { } process) await SendCommandAsync(session, process, command);
    }

    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedSession is not { Running: true, Stopping: false, CommandPending: false } session ||
            session.Mode is not ("run" or "hayabusa-debug")) return;
        if (Hosted) await SendHostedCommandAsync(session, "stop");
        else if (session.Process is { } process)
        {
            session.Stopping = true;
            session.State = "正在停止";
            ShowMessage("正在停止任务…", session);
            await SendCommandAsync(session, process, "stop");
        }
    }

    private async Task SendCommandAsync(WorkerSession session, Process process, string command)
    {
        session.CommandPending = true;
        RefreshSession(session);
        try
        {
            if (!process.HasExited)
            {
                await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new ControlCommand(command), AssistantJson.Default.ControlCommand));
                await process.StandardInput.FlushAsync();
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
            if (ReferenceEquals(session.Process, process))
            {
                session.Stopping = false;
                session.State = session.Paused ? "已暂停" : "运行中";
                ShowMessage("无法控制任务：" + error.Message, session);
            }
        }
        finally
        {
            if (ReferenceEquals(session.Process, process))
            {
                session.CommandPending = false;
                RefreshSession(session);
            }
        }
    }

    private void RefreshSession(WorkerSession session)
    {
        if (_hiddenInTray)
        {
            _instanceLabelsDirty = true;
            return;
        }
        foreach (var item in InstanceBox.Items)
            if (item is InstanceOption instance && ReferenceEquals(instance.Session, session)) instance.Refresh();
        if (ReferenceEquals(SelectedSession, session)) RenderSelectedSession();
        UpdateControls();
    }

    private void RenderMetrics(WorkerSession? session)
    {
        if (_hiddenInTray) return;
        RateText.Text = session?.Rate?.ToString("F1") ?? "--";
        ClicksText.Text = session is null ? "0" : session.Clicks?.ToString() ?? "—";
        ActualIntervalText.Text = session?.IntervalMs is { } interval
            ? "最近连点：" + interval.ToString("F0") + " 毫秒" : "最近连点：--";
        CountText.Text = (session?.Completed ?? _restoredCount).ToString();
        if (session?.Performance is not { } stats)
        {
            PerformanceHeading.Text = "性能监控";
            PerformanceDetail.Text = "任务开始后显示采集、识别和输入耗时。";
            return;
        }
        string context = stats.Context switch
        {
            "combat" => "战斗", "regionalWatch" => "挂机", "responsive" => "即时响应", _ => "日常"
        };
        string title = session.Running ? session.Paused ? "已暂停" : context : "上次运行";
        PerformanceHeading.Text = $"性能监控   ·   {title}   ·   画面到输入 P95  {Delay(stats.Input95)}";
        PerformanceDetail.Text =
            $"{stats.TaskName ?? context}    {stats.Active} 个运行实例    目标 {stats.TargetHz} FPS\n" +
            $"采集 {Rate(stats.CaptureHz)} FPS    识别 {Rate(stats.RecognitionHz)} FPS    CPU {Rate(stats.Cpu)}%    内存 {stats.MemoryMiB} MiB\n" +
            $"P95    采集 {Delay(stats.Capture)}    排队 {Delay(stats.Queue)}    识别 {Delay(stats.Recognition)}    决策 {Delay(stats.Decision)}\n" +
            $"画面到按下    P95 {Delay(stats.Input95)}    P99 {Delay(stats.Input99)}    触控调用 P95 {Delay(stats.Sdk)}\n" +
            $"覆盖旧帧 {stats.Replaced}    采集失败 {stats.CaptureFailures}    输入过期 {stats.Expired}\n" +
            $"恢复尝试 {stats.Attempts}    成功 {stats.Recovered}    保存回放 {stats.Saved}    保存失败 {stats.SaveErrors}";

        static string Rate(double? value) => value?.ToString("F1") ?? "—";
        static string Delay(int? value) => value switch { null => "—", > 1000 => ">1 秒", _ => $"{value} ms" };
    }

    private void RenderSelectedSession()
    {
        if (_hiddenInTray) return;
        var session = SelectedSession;
        bool debug = session?.Mode == "hayabusa-debug";
        StatusText.Text = debug && session!.Running ? "当前实例正在使用场景调试。" :
            session?.Status ?? (_activePanel?.InstanceKey is null ? "请先选择一个 MuMu 实例。" :
                "已绑定的 MuMu 实例暂未找到，可刷新或重新选择。");
        DebugStatusText.Text = debug ? session!.Status : "调试只观察当前场景，最长 10 分钟。";
        StatusBadge.Text = "●  " + (session?.State ?? "未运行");
        DeviceText.Text = session?.Device ?? "识别设备：尚未检测";
        ProbeResultText.Text = session?.Probe ?? "";
        PauseButton.Content = session?.Paused == true ? "继续" : "暂停";
        DebugPauseButton.Content = session?.Paused == true ? "继续调试" : "暂停调试";
        RenderMetrics(session);
        RenderLog(session);
    }

    private void UpdateControls()
    {
        if (_hiddenInTray) return;
        var session = SelectedSession;
        bool available = !_exiting && !_scanning && !_changingGameWindow;
        bool hostAvailable = !Hosted || (_hostReady && _hostRequests == 0);
        bool editable = available && session is { Running: false };
        bool controllable = !_exiting && hostAvailable && session is { Running: true, Stopping: false, CommandPending: false };
        StartButton.IsEnabled = DebugStartButton.IsEnabled = ProbeButton.IsEnabled = editable && hostAvailable;
        SaveButton.IsEnabled = editable || (available && session is null);
        BountySquadBox.IsEnabled = editable;
        WarmSnowMultiSquadBox.IsEnabled = editable;
        PauseButton.IsEnabled = StopButton.IsEnabled = controllable && session?.Mode == "run";
        DebugPauseButton.IsEnabled = DebugStopButton.IsEnabled = controllable && session?.Mode == "hayabusa-debug";
        FolderButton.IsEnabled = FolderBox.IsEnabled = available && !AnyWorker;
        AssistantPanels.IsEnabled = AddPanelButton.IsEnabled = SettingsNav.IsEnabled = available;
        RenamePanelButton.IsEnabled = !_exiting;
        RemovePanelButton.IsEnabled = InstanceBox.IsEnabled = available && session?.Running != true;
        ScanButton.IsEnabled = RefreshInstancesButton.IsEnabled = available;
        GameWindowToggleButton.IsEnabled =
            available && session is { WaitingForGameWindow: false };
        QuickConfigButton.IsEnabled = available && _selectedInstance is not null;
        UpdateGameWindowAction();
        AutoReconnectOption.IsEnabled = JoinIntervalBox.IsEnabled = editable;
        WorkFpsBox.IsEnabled = RegionalWatchFpsBox.IsEnabled = CombatFpsBox.IsEnabled = editable;
        QuickConfigDialog.IsPrimaryButtonEnabled = editable;
        if (_quickConfigKey is not null)
            QuickConfigHint.Text = editable ? "只保存到当前实例，下次启动任务时生效。" : "当前只能查看。停止本实例任务后可修改。";
        ActivityEnabledSwitch.IsEnabled = WeekendEnabledSwitch.IsEnabled = SameScreenEnabledSwitch.IsEnabled =
            OniEnabledSwitch.IsEnabled = BrawlEnabledSwitch.IsEnabled = BrawlGoalBox.IsEnabled =
            WeekendSquadBox.IsEnabled = editable;
        XumiEnabledSwitch.IsEnabled = FamilyEnabledSwitch.IsEnabled = DailyEnabledSwitch.IsEnabled = editable;
        FamilyTaskOptions.IsEnabled = editable && FamilyEnabledSwitch.IsOn;
        ReverseBountyEnabledSwitch.IsEnabled = WarmSnowEnabledSwitch.IsEnabled = WarmSnowExploreSwitch.IsEnabled = WarmSnowMultiSwitch.IsEnabled = editable;
        UpdateWeekendGoalAvailability(editable);
        ActivityModeBox.IsEnabled = editable && ActivityEnabledSwitch.IsOn;
        DailyOptionsControl.IsEnabled = editable && DailyEnabledSwitch.IsOn;
    }

    private void DailyEnabled_Toggled(object sender, RoutedEventArgs e)
    {
        if (DailyOptionsControl is not null)
            DailyOptionsControl.IsEnabled = DailyEnabledSwitch.IsOn && SelectedSession is { Running: false } && !_scanning;
    }

    private void FamilyEnabled_Toggled(object sender, RoutedEventArgs e)
    {
        if (FamilyTaskOptions is not null)
            FamilyTaskOptions.IsEnabled = FamilyEnabledSwitch.IsOn && SelectedSession is { Running: false } && !_scanning;
    }

    private void BountyTask_Changed(object sender, RoutedEventArgs e) => UpdateBountyOptions();

    private void UpdateBountyOptions()
    {
        bool regularBounty = BountyTaskOption?.IsChecked == true;
        bool acceptsInvites = regularBounty || SBountyTaskOption?.IsChecked == true;
        if (BountyGradeSlider is not null)
            BountyGradeSlider.IsEnabled = regularBounty;
        if (BountyInviteOptionsControl is not null)
            BountyInviteOptionsControl.IsEnabled = acceptsInvites || OwnedBountyTaskOption?.IsChecked == true;
        if (BountyPassiveInviteOption is not null)
            BountyPassiveInviteOption.IsEnabled = acceptsInvites;
    }

    private void PetFeedTask_Changed(object sender, RoutedEventArgs e)
    {
        if (PetFeedRewardBox is not null)
            PetFeedRewardBox.IsEnabled = PetFeedTaskOption.IsChecked == true;
    }

    private void BountyGrade_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (BountyGradeText is not null)
            BountyGradeText.Text = BountyGrades[(int)Math.Round(e.NewValue)];
    }

    private void ActivityEnabled_Toggled(object sender, RoutedEventArgs e)
    {
        if (ActivityModeBox is not null)
            ActivityModeBox.IsEnabled = ActivityEnabledSwitch.IsOn && SelectedSession is { Running: false } && !_scanning;
    }

    private void ActivityTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        IntelligenceOptions.Visibility = sender.SelectedItem == IntelligenceTab ? Visibility.Visible : Visibility.Collapsed;
        XumiOptions.Visibility = sender.SelectedItem == XumiTab ? Visibility.Visible : Visibility.Collapsed;
        ReverseBountyOptions.Visibility = sender.SelectedItem == ReverseBountyTab ? Visibility.Visible : Visibility.Collapsed;
        WarmSnowOptions.Visibility = sender.SelectedItem == WarmSnowTab ? Visibility.Visible : Visibility.Collapsed;
    }

    private void WeekendTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        MultiplayerOptions.Visibility = sender.SelectedItem == MultiplayerTab ? Visibility.Visible : Visibility.Collapsed;
        SameScreenOptions.Visibility = sender.SelectedItem == SameScreenTab ? Visibility.Visible : Visibility.Collapsed;
        OniOptions.Visibility = sender.SelectedItem == OniTab ? Visibility.Visible : Visibility.Collapsed;
        BrawlOptions.Visibility = sender.SelectedItem == BrawlTab ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FamilyTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        AbyssPreparationOptions.Visibility = sender.SelectedItem == AbyssTab ? Visibility.Visible : Visibility.Collapsed;
        FamilyAbyssOptions.Visibility = sender.SelectedItem == FamilyAbyssTab ? Visibility.Visible : Visibility.Collapsed;
        FamilyWarOptions.Visibility = sender.SelectedItem == FamilyWarTab ? Visibility.Visible : Visibility.Collapsed;
        if (sender.SelectedItem == FamilyAbyssTab) ApplyAbyssPaidRelayDate(SelectedAbyssPaidRelayDate());
    }

    private string? SelectedAbyssPaidRelayDate() =>
        AbyssPaidRelayOption.IsChecked == true ? AbyssPaidRelayOption.Tag as string : null;

    private void ApplyAbyssPaidRelayDate(string? authorizedDate)
    {
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).Date);
        int days = ((int)DayOfWeek.Friday - (int)today.DayOfWeek + 7) % 7;
        string friday = today.AddDays(days).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        AbyssPaidRelayOption.Tag = friday;
        AbyssPaidRelayOption.IsChecked = authorizedDate == friday;
        AbyssPaidRelayText.Text = $"允许 {friday}（周五）使用勾玉接力，每次最多 5 勾玉，每场最多 2 次、共 10 勾玉。";
    }

    private void AbyssRelay_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        bool first = AbyssFirstRelayBox.SelectedIndex > 0;
        if (!first) AbyssSecondRelayBox.SelectedIndex = 0;
        AbyssSecondRelayBox.IsEnabled = first;
        for (int i = 1; i <= 3; i++)
        {
            ((ComboBoxItem)AbyssFirstRelayBox.Items[i]).IsEnabled = i != AbyssSecondRelayBox.SelectedIndex;
            ((ComboBoxItem)AbyssSecondRelayBox.Items[i]).IsEnabled = i != AbyssFirstRelayBox.SelectedIndex;
        }
    }

    private void AbyssPercentMode_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (AbyssPercentValueBox is not null)
            AbyssPercentValueBox.Header = AbyssPercentModeBox.SelectedIndex switch
            {
                0 => "指定深渊层数",
                1 => "已完成挑战次数至少为",
                _ => "剩余挑战次数少于"
            };
    }

    private static void ApplyWeekendGoal(RadioButton daily, RadioButton byCount, Slider slider, string goal)
    {
        if (goal == "unlimited")
            slider.Value = slider.Maximum;
        else if (int.TryParse(goal, NumberStyles.None, CultureInfo.InvariantCulture, out int count) &&
                 count >= slider.Minimum && count < slider.Maximum)
            slider.Value = count;
        else
        {
            slider.Value = slider.Minimum;
            daily.IsChecked = true;
            return;
        }
        byCount.IsChecked = true;
    }

    private static string ReadWeekendGoal(RadioButton byCount, Slider slider)
    {
        if (byCount.IsChecked != true) return "daily";
        int count = (int)Math.Round(slider.Value);
        return count == slider.Maximum ? "unlimited" : count.ToString(CultureInfo.InvariantCulture);
    }

    private static string? WeekendOptions(Settings settings)
    {
        List<string> options = [];
        if (settings.WeekendEnabled) options.Add($"multiplayer={settings.WeekendMode}");
        if (settings.SameScreenEnabled) options.Add($"samescreen={settings.SameScreenMode}");
        if (settings.OniEnabled) options.Add("oni=daily");
        if (settings.BrawlEnabled) options.Add($"brawl={settings.BrawlMode}");
        return options.Count == 0 ? null : string.Join(",", options);
    }

    private void WeekendEnabled_Toggled(object sender, RoutedEventArgs e)
    {
        UpdateWeekendGoalAvailability(SelectedSession is { Running: false } &&
            !_exiting && !_scanning && !_changingGameWindow);
    }

    private void UpdateWeekendGoalAvailability(bool editable)
    {
        if (WeekendGoalOptions is not null)
            WeekendGoalOptions.IsEnabled = editable && WeekendEnabledSwitch.IsOn;
        if (SameScreenGoalOptions is not null)
            SameScreenGoalOptions.IsEnabled = editable && SameScreenEnabledSwitch.IsOn;
    }

    private void WeekendCountGoal_Changed(object sender, RoutedEventArgs e)
    {
        if (WeekendCountSlider is not null)
            WeekendCountSlider.IsEnabled = WeekendCountGoal.IsChecked == true;
        if (SameScreenCountSlider is not null)
            SameScreenCountSlider.IsEnabled = SameScreenCountGoal.IsChecked == true;
    }

    private void WeekendCount_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (sender is not Slider { Header: TextBlock label } slider) return;
        int count = (int)Math.Round(e.NewValue);
        label.Text = count == slider.Maximum ? "不限次数" : $"目标场次  {count} 场";
    }

    private async void Browse_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var folder = await picker.PickSingleFolderAsync();
        if (folder is not null)
        {
            FolderBox.Text = folder.Path;
            await ScanInstancesAsync();
        }
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!string.Equals(FolderBox.Text.Trim(), _scannedFolder, StringComparison.OrdinalIgnoreCase))
        {
            await ScanInstancesAsync();
            if (!string.Equals(FolderBox.Text.Trim(), _scannedFolder, StringComparison.OrdinalIgnoreCase)) return;
        }
        if (ReferenceEquals(sender, SaveButton) && _selectedInstance is null)
        {
            var deviceSettings = _defaults with
            {
                Folder = FolderBox.Text.Trim(), Index = null, InstanceName = null,
                CloseToTray = _closeToTray, RememberCloseAction = _rememberCloseAction
            };
            if (PersistSettings(deviceSettings)) ScanText.Text = "设备设置已保存。";
            return;
        }
        if (TrySettings(out var settings, requireRunning: false) && PersistSettings(settings))
            ShowMessage(ReferenceEquals(sender, AbyssSaveButton) ? "家族深渊设置已保存。" : "设备设置已保存。");
    }

    private void AddPanel_Click(object sender, RoutedEventArgs e)
    {
        int number = _nextPanelNumber++;
        var panel = AddPanel(new PanelDefinition(number, $"助手 {number}", null));
        AssistantPanels.SelectedItem = panel;
        AssistantPanels.ScrollIntoView(panel);
    }

    private AssistantPanel AddPanel(PanelDefinition definition)
    {
        var panel = new AssistantPanel
        {
            Number = definition.Number, Title = definition.Title, InstanceKey = definition.InstanceKey
        };
        panel.Content = panel.Label;
        AutomationProperties.SetName(panel, panel.Title);
        AutomationProperties.SetAutomationId(panel, $"AssistantPanel{panel.Number}");
        AssistantPanels.Items.Add(panel);
        return panel;
    }

    private void RestorePanelLayout(PanelLayout? layout)
    {
        if (layout?.Panels is not { Length: > 0 } panels) return;
        var usedNumbers = new HashSet<int>();
        var usedInstances = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _restoringPanelLayout = true;
        foreach (var definition in panels)
        {
            if (definition is not { Number: > 0 and < int.MaxValue } || !usedNumbers.Add(definition.Number)) continue;
            string title = string.IsNullOrWhiteSpace(definition.Title) ? $"助手 {definition.Number}" : definition.Title;
            string? key = definition.InstanceKey is { Length: > 0 } instanceKey && usedInstances.Add(instanceKey)
                ? instanceKey : null;
            AddPanel(definition with { Title = title, InstanceKey = key });
            _nextPanelNumber = Math.Max(_nextPanelNumber, definition.Number + 1);
        }
        var restored = AssistantPanels.Items.OfType<AssistantPanel>();
        AssistantPanels.SelectedItem = restored.FirstOrDefault(panel => panel.Number == layout.ActivePanel) ??
            restored.FirstOrDefault();
        _restoringPanelLayout = false;
    }

    private PanelLayout ReadPanelLayout() => new(
        AssistantPanels.Items.OfType<AssistantPanel>()
            .Select(panel => new PanelDefinition(panel.Number, panel.Title, panel.InstanceKey)).ToArray(),
        _activePanel?.Number);

    private void SavePanelLayout(string? folder = null)
    {
        if (_restoringPanelLayout) return;
        UpdateSettingsDocument((document, settings) =>
        {
            document[nameof(SettingsDocument.PanelLayout)] = JsonSerializer.SerializeToNode(ReadPanelLayout(), AssistantJson.Indented.PanelLayout);
            if (folder is not null) settings[nameof(Settings.Folder)] = folder;
        }, "保存多开面板失败");
    }

    private async void RenamePanel_Click(object sender, RoutedEventArgs e)
    {
        if (_exiting || _activePanel is not { } panel ||
            Content is not FrameworkElement { XamlRoot: { } root } content) return;
        var nameBox = new TextBox { Header = "面板名称", Text = panel.Title };
        AutomationProperties.SetAutomationId(nameBox, "PanelNameBox");
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            RequestedTheme = content.ActualTheme,
            Title = "重命名面板",
            Content = nameBox,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        nameBox.Loaded += (_, _) => nameBox.SelectAll();
        nameBox.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(nameBox.Text);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || _exiting) return;
        panel.Title = nameBox.Text.Trim();
        AutomationProperties.SetName(panel, panel.Title);
        PanelTitle.Text = panel.Title;
        RefreshPanelLabels();
        SavePanelLayout();
    }

    private void RemovePanel_Click(object sender, RoutedEventArgs e)
    {
        if (_activePanel is not { } panel || SelectedSession?.Running == true) return;
        int index = AssistantPanels.SelectedIndex;
        AssistantPanels.Items.Remove(panel);
        if (AssistantPanels.Items.Count > 0)
        {
            AssistantPanels.SelectedIndex = Math.Min(index, AssistantPanels.Items.Count - 1);
        }
        else
        {
            _activePanel = null;
            RefreshPanelBinding();
            ShowPage();
            SavePanelLayout();
        }
    }

    private void Panel_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AssistantPanels.SelectedItem is not AssistantPanel panel) return;
        bool changed = !ReferenceEquals(_activePanel, panel);
        _activePanel = panel;
        PanelTitle.Text = panel.Title;
        RefreshPanelBinding();
        ShowPage();
        if (changed) SavePanelLayout();
    }

    private void SettingsNav_Click(object sender, RoutedEventArgs e)
    {
        AssistantPanels.SelectedItem = null;
        ShowPage(settings: true);
    }

    private void ShowPage(bool settings = false)
    {
        bool task = !settings && _activePanel is not null;
        EmptyPage.Visibility = !settings && !task ? Visibility.Visible : Visibility.Collapsed;
        TaskPage.Visibility = task ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = settings ? Visibility.Visible : Visibility.Collapsed;
        SettingsNav.IsChecked = settings;
        RemovePanelButton.Visibility = task ? Visibility.Visible : Visibility.Collapsed;
        if (task) RenderLog(SelectedSession);
    }

    private void ShowMessage(string message, WorkerSession? session = null)
    {
        session ??= SelectedSession;
        if (session is not null) session.Status = message;
        if (_hiddenInTray)
        {
            if (session is null) _hiddenGlobalMessage = message;
        }
        else if (ReferenceEquals(session, SelectedSession))
        {
            if (session?.Mode == "hayabusa-debug") DebugStatusText.Text = message;
            else StatusText.Text = message;
        }
        AddLog(message, session);
    }

    private void AddLog(string message, WorkerSession? session = null)
    {
        session ??= SelectedSession;
        var log = session?.Log ?? _log;
        if (message.Length > 1024) message = message[..1024] + "…";
        log.Enqueue(DateTime.Now.ToString("HH:mm:ss") + "  " + message);
        while (log.Count > 100) log.Dequeue();
        if (ReferenceEquals(log, _shownLog)) _logChanged = true;
        if (!ReferenceEquals(SelectedSession, session)) return;
        _logChanged = true;
        RenderLog(session);
    }

    private void RenderLog(WorkerSession? session)
    {
        if (_hiddenInTray || TaskPage.Visibility != Visibility.Visible) return;
        var log = session?.Log ?? _log;
        if (!_logChanged && ReferenceEquals(log, _shownLog)) return;
        string text = string.Join(Environment.NewLine, log);
        LogBox.Text = text;
        LogBox.SelectionStart = text.Length;
        _shownLog = log;
        _logChanged = false;
    }

    private void Window_Closed(object sender, WindowEventArgs args)
    {
        _hostTimer?.Stop();
        if (_hostTimer is not null) _hostTimer.Tick -= HostTimer_Tick;
        DisposeTrayIntegration();
        foreach (var session in _sessions.Values)
        {
            try { session.Process?.StandardInput.Close(); } // EOF requests a clean Worker stop.
            catch (Exception error) when (error is IOException or InvalidOperationException) { }
        }
    }
}
