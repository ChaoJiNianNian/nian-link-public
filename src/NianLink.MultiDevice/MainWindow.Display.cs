using System.Windows;
using System.Windows.Controls;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Collaboration;
using DesktopToolbox.DeskLink.Coordination;
using DesktopToolbox.Windows.DeskSwitch;
using NianLink.Windows;

namespace NianLink.MultiDevice;

public partial class MainWindow
{
    private readonly Dictionary<string, ComboBox> displayChoices = new(StringComparer.Ordinal);
    private readonly HashSet<string> editedDisplayPeers = new(StringComparer.Ordinal);
    private DisplayMonitorInfo[] detectedDisplays = [];
    private long displayFormGeneration;
    private bool updatingDisplays, editedHostInput;
    private bool updatingDisplayChoices = false;
    private SafeDisplayBridgeProcess? displayBridge;

    private string[] SharedConnectedDisplayPeers(MultiPeerRuntime current)
    {
        if (!ReferenceEquals(host, current) || vault is null ||
            HostKeyboardSnapshot is not { ProcessState: DeskLinkProcessState.Running, NativeControlAvailable: true } state)
            return [];
        var endpoints = current.Devices.Select(device => device.Name).ToHashSet(StringComparer.Ordinal);
        return displayModeSelections.SharedConnectedNames(vault.GetTrustedDevices()
            .Where(device => endpoints.Contains(device.Name))
            .Select(device => (device.Name, device.Fingerprint, state.ConnectedComputers.Contains(device.Name, StringComparer.Ordinal))));
    }
#if DISPLAY_LINK_CANDIDATE
    private CheckBox? confirmTopologyConnections;
    private CheckBox? manualInputMode;
    private readonly Dictionary<string, TextBox> manualDisplayChoices = new(StringComparer.Ordinal);
    private MultiScreenDefinition? loadedDisplayDraft;
    private MultiScreenLayout? loadedDisplayLayout;
    private long displayEditGeneration;
    private sealed class AnchorInputRevision { internal long Value; }
    private readonly Dictionary<string, AnchorInputRevision> anchorInputRevisions = new(StringComparer.Ordinal);
    private long displayAnchorMonitorRevision;

    private AnchorInputRevision AnchorInputFor(string name)
    {
        if (!anchorInputRevisions.TryGetValue(name, out var revision))
            anchorInputRevisions.Add(name, revision = new AnchorInputRevision());
        return revision;
    }

    private void InvalidateAnchorInput(string name)
    {
        if (string.Equals(name, HostName.Text.Trim(), StringComparison.Ordinal))
            Interlocked.Increment(ref displayAnchorMonitorRevision);
        else Interlocked.Increment(ref AnchorInputFor(name).Value);
    }

    private static bool HasReliableUniqueId(DisplayMonitorInfo[] displays, DisplayMonitorInfo display) =>
        !string.IsNullOrWhiteSpace(display.Id) && !display.Id.StartsWith(@"\\.\DISPLAY", StringComparison.OrdinalIgnoreCase) &&
        displays.Count(item => string.Equals(item.Id, display.Id, StringComparison.OrdinalIgnoreCase)) == 1;

    private static DisplayMonitorInfo[] LabelDetectedDisplays(DisplayMonitorInfo[] displays)
    {
        var result = new DisplayMonitorInfo[displays.Length];
        for (var index = 0; index < displays.Length; index++)
        {
            var display = displays[index];
            var sameName = displays.Where(item => string.Equals(item.Name, display.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
            var label = display.Name;
            if (sameName.Length > 1)
            {
                var number = Array.IndexOf(sameName.OrderBy(item => item.Id, StringComparer.Ordinal).ToArray(), display) + 1;
                label += $"（同名屏 {number}；请核对连接）";
            }
            if (!HasReliableUniqueId(displays, display))
                label += "（身份不唯一，无法保存）";
            result[index] = display with { Name = label };
        }
        return result;
    }

    private void InitializeDisplayTopologyDraftUi()
    {
        if (HostDisplayManualPanel is null || HostDisplayConfirmPanel is null || HostDisplayEnablePanel is null)
            throw new InvalidOperationException("显示器设置界面不可用。");
        HostDisplayModeHint.Text = "选择共用显示器后，检测并确认各台电脑的接口。";
        HostDisplayCardHint.Text = "选择共用显示器及各台电脑的接口，然后确认启用。";
        HostSaveDisplayGroupButton.Content = "保存接口设置";
        timer.Tick += (_, _) => RefreshHostAnchorStatus();
        // 原型页不展示旧测试控件：手动编号/确认接线/启用自动切屏都收进页面内对应容器，
        // 只保留实际需要的确认与保存流程。
        manualInputMode = new CheckBox
        {
            Content = "手动填写接口编号（未验证）", IsChecked = false,
            Margin = new Thickness(0, 6, 0, 0), Style = (Style)FindResource("ProtoCheckbox")
        };
        manualInputMode.Checked += ManualInputModeChanged;
        manualInputMode.Unchecked += ManualInputModeChanged;
        HostDisplayManualPanel.Children.Add(manualInputMode);
        confirmTopologyConnections = new CheckBox
        {
            Content = "我已确认各电脑实际连接的接口", IsChecked = false,
            Margin = new Thickness(0, 12, 0, 0), Style = (Style)FindResource("ProtoCheckbox")
        };
        HostDisplayConfirmPanel.Children.Add(confirmTopologyConnections);
        var create = new Button
        {
            Content = "确认并启用自动切屏", HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 6, 0, 0), Style = (Style)FindResource("ProtoSmallPrimaryButton")
        };
        create.Click += CreateTopologyDraft_Click;
        HostDisplayEnablePanel.Children.Add(create);
        InitializeHostAnchorRecovery();
    }

    private async void CreateTopologyDraft_Click(object sender, RoutedEventArgs e) => await WorkAsync(async () =>
    {
        var current = host ?? throw new InvalidOperationException("请先启动主控共享。");
        if (GroupMonitorChoice.SelectedItem is not DisplayMonitorInfo monitor || !HasReliableUniqueId(detectedDisplays, monitor))
            throw new InvalidOperationException("请重新检测并选择可区分的显示器。");
        var generation = displayFormGeneration;
        var hostName = HostName.Text.Trim();
        var sharedPeers = SharedConnectedDisplayPeers(current);
        if (sharedPeers.Length == 0) throw new InvalidOperationException("请先选择已连接并使用共用显示器的设备。");
        var device = SelectedHostDevice();
        var modeRevision = displayModeSelections.CaptureSharedMode(device.Name, device.Fingerprint);
        var confirmed = confirmTopologyConnections?.IsChecked == true;
        var inputs = new Dictionary<string, uint>(StringComparer.Ordinal);
        var manual = manualInputMode?.IsChecked == true;
        var edits = displayEditGeneration;
        if (manual)
        {
            foreach (var (name, box) in manualDisplayChoices)
            {
                var value = box.Text.Trim();
                if (value.Length == 0) continue;
                inputs.Add(name, MultiDeviceDisplayTopologyDraft.ParseManualInput(value));
            }
        }
        else
        {
            foreach (var (name, box) in displayChoices)
                if (box.SelectedValue is uint value && value != 0) inputs.Add(name, value);
        }
        var topology = manual
            ? MultiDeviceDisplayTopologyDraft.CreateManual(monitor, hostName, sharedPeers, inputs, confirmTopologyConnections?.IsChecked == true)
            : MultiDeviceDisplayTopologyDraft.Create(monitor, hostName, sharedPeers, inputs, confirmTopologyConnections?.IsChecked == true);
        if (loadedDisplayDraft is { } savedDraft)
        {
            // An offline or unknown peer retains its saved wiring. Only a
            // matching identity explicitly set to separate screens is removed.
            var trusted = vault!.GetTrustedDevices().ToDictionary(item => item.Name, StringComparer.Ordinal);
            var retained = savedDraft.Attachments.Where(item =>
                string.Equals(item.DeviceName, hostName, StringComparison.Ordinal) ||
                !trusted.TryGetValue(item.DeviceName, out var identity) ||
                !displayModeSelections.IsExplicitlySeparate(identity.Name, identity.Fingerprint)).ToArray();
            topology = MultiDeviceDisplayTopologyDraft.MergeUnedited(
                savedDraft with { Attachments = Array.AsReadOnly(retained) }, topology, hostName, sharedPeers);
        }
        // A running screen owner must be drained before its saved wiring is
        // changed. An unrelated or unresolved operation keeps the old draft.
        if (ReferenceEquals(hostAnchorRuntime, current) &&
            (loadedDisplayDraft is null || !MultiPeerSettingsStore.SameScreen(loadedDisplayDraft, topology)))
        {
            await current.RemoveHostConfirmedAnchorAsync(CancellationToken.None);
            if (ReferenceEquals(hostAnchorRuntime, current))
            {
                hostAnchorRuntime = null; hostAnchorPeers = []; hostAnchorUiCurrent = null; hostAnchorErrorDisplayed = false;
            }
            if (!ReferenceEquals(host, current) || generation != displayFormGeneration || edits != displayEditGeneration ||
                !ReferenceEquals(GroupMonitorChoice.SelectedItem, monitor) || modeRevision() != 0)
                throw new InvalidOperationException("显示器或设备设置已变化，请重新确认。");
        }
        Task save;
        if (loadedDisplayDraft is { } prior)
            save = current.UpdateDisabledScreenDraftAsync(prior, topology, CancellationToken.None);
        else if (loadedDisplayLayout is { } layout)
            save = current.AppendDisabledScreenDraftAsync(layout, topology, CancellationToken.None);
        else
            save = current.CreateScreenTopologyIfAbsentAsync([topology], CancellationToken.None);
        await FinishDisplaySaveAsync(save, () => current.GetScreenTopologyAsync(CancellationToken.None), topology, monitor, current, generation, edits, manual);
        if (!ReferenceEquals(host, current) || generation != displayFormGeneration || edits != displayEditGeneration ||
            !ReferenceEquals(GroupMonitorChoice.SelectedItem, monitor) || modeRevision() != 0 ||
            HostDevices.SelectedItem is not TrustedDeviceIdentity selected || selected.Name != device.Name ||
            !string.Equals(selected.Fingerprint, device.Fingerprint, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("显示器或设备设置已变化，请重新确认。");
        var currentLayout = loadedDisplayLayout ?? throw new InvalidOperationException("无法读取已保存的显示器设置。");
        await StartHostAnchorAsync(current, currentLayout, device, monitor, generation, edits, confirmed);
    });

    private async Task FinishDisplaySaveAsync(Task save, Func<Task<MultiScreenLayout?>> reload, MultiScreenDefinition topology,
        DisplayMonitorInfo monitor, MultiPeerRuntime? originalHost, long generation, long edits, bool manual)
    {
        await save;
        bool SameContext() => ReferenceEquals(host, originalHost) && generation == displayFormGeneration &&
            ReferenceEquals(GroupMonitorChoice.SelectedItem, monitor) && (manualInputMode?.IsChecked == true) == manual;
        if (!SameContext()) return;
        var refreshed = await reload();
        if (!SameContext()) return;
        loadedDisplayLayout = refreshed;
        loadedDisplayDraft = topology;
        confirmTopologyConnections!.IsChecked = false;
#if DISPLAY_LINK_CANDIDATE
        await SyncDisplayModeFromTopologyAsync(force: true);
#endif
        GroupDisplayStatus.Text = edits == displayEditGeneration
            ? "配置已保存；更改过接口的设备需要重新核对。"
            : "先前的编号已保存；当前修改尚未保存，请重新确认后保存。";
    }

    private async void ManualInputModeChanged(object sender, RoutedEventArgs e)
    {
        displayEditGeneration++;
        InvalidateHostDisplaySetup();
        if (confirmTopologyConnections is not null) confirmTopologyConnections.IsChecked = false;
        if (!IsInitialized || updatingDisplays) return;
        try { await RefreshDisplayRowsAsync(); }
        catch (Exception error) { GroupDisplayStatus.Text = "读取接口设置未完成。"; ShowFailure(error, "读取接口设置"); }
    }

    private void AddManualDisplayChoice(string device, string label, bool optional)
    {
        var box = new TextBox { ToolTip = optional ? "不共用此屏可留空" : "请输入主控的接口编号" };
        box.TextChanged += (_, _) =>
        {
            if (updatingDisplayChoices) return;
            displayEditGeneration++; InvalidateAnchorInput(device); InvalidateHostDisplaySetup();
            if (confirmTopologyConnections is not null) confirmTopologyConnections.IsChecked = false;
        };
        manualDisplayChoices.Add(device, box);
        GroupDisplayRows.Children.Add(new TextBlock { Text = label + "连接的接口编号" + (optional ? "（不使用可留空）" : "") });
        GroupDisplayRows.Children.Add(box);
    }

    private void PopulateManualDraft(MultiScreenDefinition draft)
    {
        updatingDisplayChoices = true;
        try
        {
            foreach (var item in draft.Attachments)
                if (manualDisplayChoices.TryGetValue(item.DeviceName, out var box) && item.Input is { } value)
                    box.Text = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        finally { updatingDisplayChoices = false; }
        if (confirmTopologyConnections is not null) confirmTopologyConnections.IsChecked = false;
    }

    private void PopulateReportedDraft(MultiScreenDefinition draft)
    {
        updatingDisplayChoices = true;
        try
        {
            foreach (var item in draft.Attachments)
                if (displayChoices.TryGetValue(item.DeviceName, out var box)) box.SelectedValue = item.Input;
        }
        finally { updatingDisplayChoices = false; }
        if (confirmTopologyConnections is not null) confirmTopologyConnections.IsChecked = false;
    }
#endif

    private void ResetDisplayGroup()
    {
        displayFormGeneration++;
#if DISPLAY_LINK_CANDIDATE
        InvalidateHostDisplaySetup();
        if (confirmTopologyConnections is not null) confirmTopologyConnections.IsChecked = false;
        loadedDisplayDraft = null;
        loadedDisplayLayout = null;
#endif
        if (GroupMonitorChoice is null || GroupDisplayRows is null) return;
        updatingDisplays = true;
        try { detectedDisplays = []; GroupMonitorChoice.ItemsSource = null; GroupDisplayRows.Children.Clear(); displayChoices.Clear(); editedDisplayPeers.Clear(); editedHostInput = false;
#if DISPLAY_LINK_CANDIDATE
            manualDisplayChoices.Clear();
#endif
        }
        finally { updatingDisplays = false; }
    }

    private async void DetectDisplay_Click(object sender, RoutedEventArgs e) => await WorkAsync(async () =>
    {
#if DISPLAY_LINK_CANDIDATE
        InvalidateHostDisplaySetup();
#endif
        var current = host ?? throw new InvalidOperationException("请先准备主控并启动共享。");
        if (current.Devices.Count == 0) throw new InvalidOperationException("请先启动共享并添加设备。");
        var helper = Path.Combine(AppContext.BaseDirectory, "DisplayBridge.exe");
        GroupDisplayStatus.Text = "正在检测显示器…";
        displayBridge ??= new SafeDisplayBridgeProcess(helper);
        DisplayMonitorInfo[] monitors;
        try { monitors = await ListMonitorsWithRetryAsync(); }
        catch { GroupDisplayStatus.Text = DisplayModePolicy.NoInputsMessage; throw; }
#if DISPLAY_LINK_CANDIDATE
        monitors = LabelDetectedDisplays(monitors);
#endif
        if (!ReferenceEquals(host, current)) return;
        detectedDisplays = monitors; displayFormGeneration++;
#if DISPLAY_LINK_CANDIDATE
        Interlocked.Increment(ref displayAnchorMonitorRevision);
#endif
        updatingDisplays = true;
        try { GroupMonitorChoice.ItemsSource = monitors; GroupMonitorChoice.SelectedItem = monitors.Length == 1 ? monitors[0] : null; }
        finally { updatingDisplays = false; }
        if (monitors.Length == 0) { GroupDisplayRows.Children.Clear(); displayChoices.Clear(); GroupDisplayStatus.Text = DisplayModePolicy.NoInputsMessage; return; }
        GroupDisplayStatus.Text = monitors.Length == 1 ? "请选择每台电脑连接的接口。" : "请选择连接多台电脑的显示器。";
        await RefreshDisplayRowsAsync();
    });

    private async void GroupMonitorChoice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized || updatingDisplays) return;
#if DISPLAY_LINK_CANDIDATE
        Interlocked.Increment(ref displayAnchorMonitorRevision);
#endif
        try { await RefreshDisplayRowsAsync(); }
        catch (Exception error) { GroupDisplayStatus.Text = "读取接口设置未完成。"; ShowFailure(error, "读取接口设置"); }
    }

    // DDC capability reads occasionally come back with only the current input and no choice list.
    // Re-query a few times before declaring the interface unusable.
    private async Task<DisplayMonitorInfo[]> ListMonitorsWithRetryAsync()
    {
        var monitors = await displayBridge!.ListAsync(CancellationToken.None);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (monitors.Length > 0 && monitors.Any(item => item.Inputs.Length >= 2)) return monitors;
            await Task.Delay(400);
            var retry = await displayBridge.ListAsync(CancellationToken.None);
            if (retry.Length > 0) monitors = retry;
        }
        return monitors;
    }

    private async Task RefreshDisplayRowsAsync()
    {
        var generation = ++displayFormGeneration;
#if DISPLAY_LINK_CANDIDATE
        if (confirmTopologyConnections is not null) confirmTopologyConnections.IsChecked = false;
        loadedDisplayDraft = null;
        loadedDisplayLayout = null;
#endif
        GroupDisplayRows.Children.Clear(); displayChoices.Clear(); editedDisplayPeers.Clear(); editedHostInput = false;
#if DISPLAY_LINK_CANDIDATE
        manualDisplayChoices.Clear();
#endif
        var current = host;
        if (current is null || GroupMonitorChoice.SelectedItem is not DisplayMonitorInfo monitor) return;
        var sharedPeers = SharedConnectedDisplayPeers(current);
        if (sharedPeers.Length == 0) { GroupDisplayStatus.Text = "请选择已连接并使用共用显示器的设备。"; return; }
#if DISPLAY_LINK_CANDIDATE
        if (!HasReliableUniqueId(detectedDisplays, monitor))
#else
        if (detectedDisplays.Count(item => string.Equals(item.Id, monitor.Id, StringComparison.Ordinal)) != 1 ||
            detectedDisplays.Count(item => string.Equals(item.Name, monitor.Name, StringComparison.OrdinalIgnoreCase)) != 1)
#endif
        { GroupDisplayStatus.Text = "检测到无法区分的显示器，请先确认连接。"; return; }
        var choices = DisplayInputSelection.Choices(monitor);
#if DISPLAY_LINK_CANDIDATE
        var layout = await current.GetScreenTopologyAsync(CancellationToken.None);
        if (generation != displayFormGeneration || !ReferenceEquals(host, current) || !ReferenceEquals(GroupMonitorChoice.SelectedItem, monitor) ||
            !sharedPeers.SequenceEqual(SharedConnectedDisplayPeers(current), StringComparer.Ordinal)) return;
        loadedDisplayLayout = layout;
        var screenId = MultiDeviceDisplayTopologyDraft.ScreenIdFor(monitor.Id);
        var draft = layout?.Screens.SingleOrDefault(screen => screen.ScreenId == screenId);
        if (draft is not null && !draft.IsBuiltIn && !draft.AutoSwitchEnabled && !draft.ManualSwitchOnly &&
            draft.Attachments.Any(item => item.DeviceName == HostName.Text.Trim() && item.LocalMonitorId == monitor.Id))
            loadedDisplayDraft = draft;
        if (manualInputMode?.IsChecked == true)
        {
            AddManualDisplayChoice(HostName.Text.Trim(), "本机", false);
            foreach (var name in sharedPeers) AddManualDisplayChoice(name, DisplayDeviceName(name), true);
            if (loadedDisplayDraft is not null) PopulateManualDraft(loadedDisplayDraft);
            GroupDisplayStatus.Text = $"已识别显示器：{monitor.Name}；输入编号：{(monitor.CanReadInput ? "设备有报告，画面待核对" : "无法读取")}。" +
                (loadedDisplayDraft is null ? "填写接口编号并确认接线。" : "已读取配置，可修改编号后重新确认。") +
                "手动编号需要核对实际画面。";
            return;
        }
        if (choices.Length < 2) { GroupDisplayStatus.Text = $"已识别显示器：{monitor.Name}；{(monitor.CanReadInput ? "设备报告了有效编号，但接口清单不足" : "无法读取输入编号")}。{DisplayModePolicy.NoInputsMessage}"; return; }
        GroupDisplayStatus.Text = monitor.InferredInputs
            ? $"已识别显示器：{monitor.Name}；显示器未返回接口清单，已列出常见接口（DP 1/DP 2/HDMI 1/HDMI 2），请按实际接线选择并核对画面。"
            : $"已识别显示器：{monitor.Name}；接口名称为显示器常见名称，请按实际接线选择；保存后切换设备时显示器会自动跟随。";
#else
        if (choices.Length < 2) { GroupDisplayStatus.Text = DisplayModePolicy.NoInputsMessage; return; }
#endif
        var peers = sharedPeers;
        var saved = new Dictionary<string, MultiPeerMonitorSettings?>(StringComparer.Ordinal);
        foreach (var peerName in peers) saved[peerName] = await current.GetDisplayPreferenceAsync(peerName, CancellationToken.None);
        if (generation != displayFormGeneration || !ReferenceEquals(host, current) || !ReferenceEquals(GroupMonitorChoice.SelectedItem, monitor) ||
            !sharedPeers.SequenceEqual(SharedConnectedDisplayPeers(current), StringComparer.Ordinal)) return;
        var matching = saved.Values.Where(value => value is not null && value.MonitorId == monitor.Id).Cast<MultiPeerMonitorSettings>().ToArray();
        uint? hostInput = matching.Length > 0 && matching.Select(value => value.HostInput).Distinct().Count() == 1 ? matching[0].HostInput : null;
        AddDisplayChoice(HostName.Text.Trim(), "本机", choices, hostInput, false);
        foreach (var peerName in peers)
        {
            var previous = saved[peerName];
            AddDisplayChoice(peerName, DisplayDeviceName(peerName), choices, previous?.MonitorId == monitor.Id ? previous.PeerInput : null, true);
        }
#if DISPLAY_LINK_CANDIDATE
        if (loadedDisplayDraft is { } existingDraft)
        {
            PopulateReportedDraft(existingDraft);
            var missing = existingDraft.Attachments.Any(item => item.Input is { } value && !choices.Any(choice => choice.Code == value));
            GroupDisplayStatus.Text = missing
                ? "已读取测试配置；部分已保存编号不在显示器报告清单中，请切换手动填写查看。切屏未验证。"
                : "已读取配置，可修改报告的接口并重新确认。";
        }
#endif
    }

    private void AddDisplayChoice(string device, string label, DisplayInputChoice[] choices, uint? selected, bool optional)
    {
        var items = optional ? new[] { new DisplayInputChoice(0, "不使用此显示器") }.Concat(choices).ToArray() : choices;
        var box = new ComboBox { ItemsSource = items, DisplayMemberPath = "Label", SelectedValuePath = "Code", SelectedValue = selected ?? (optional ? 0u : null) };
        box.SelectionChanged += (_, _) =>
        {
            if (updatingDisplayChoices) return;
            if (optional) editedDisplayPeers.Add(device); else editedHostInput = true;
        };
#if DISPLAY_LINK_CANDIDATE
        box.SelectionChanged += (_, _) =>
        {
            if (updatingDisplayChoices) return;
            displayEditGeneration++; InvalidateAnchorInput(device); InvalidateHostDisplaySetup();
            if (confirmTopologyConnections is not null) confirmTopologyConnections.IsChecked = false;
        };
#endif
        displayChoices.Add(device, box);
        GroupDisplayRows.Children.Add(new TextBlock { Text = label + "连接的接口" });
        GroupDisplayRows.Children.Add(box);
    }

    private async void SaveDisplayGroup_Click(object sender, RoutedEventArgs e) => await WorkAsync(async () =>
    {
#if DISPLAY_LINK_CANDIDATE
        if (manualInputMode?.IsChecked == true) throw new InvalidOperationException("手动编号请使用下方的“确认并启用自动切屏”。");
#endif
        var current = host ?? throw new InvalidOperationException("请先启动主控共享。");
        if (GroupMonitorChoice.SelectedItem is not DisplayMonitorInfo monitor) throw new InvalidOperationException("请先检测并选择显示器。");
        var hostName = HostName.Text.Trim();
        var sharedPeers = SharedConnectedDisplayPeers(current);
        if (sharedPeers.Length == 0) throw new InvalidOperationException("请选择已连接并使用共用显示器的设备。");
        if (!displayChoices.TryGetValue(hostName, out var hostChoice) || hostChoice.SelectedValue is not uint hostInput || hostInput == 0)
            throw new InvalidOperationException("请选择本机连接的显示器接口。");
        var inputs = new Dictionary<string, uint>(StringComparer.Ordinal) { [hostName] = hostInput };
        foreach (var name in sharedPeers)
            if (displayChoices.TryGetValue(name, out var choice) && choice.SelectedValue is uint input && input != 0) inputs.Add(name, input);
        var selected = HostDevices.SelectedItem as TrustedDeviceIdentity;
        var editedPeers = sharedPeers.Where(name => editedDisplayPeers.Contains(name) ||
            editedHostInput && selected?.Name == name && inputs.ContainsKey(name)).ToArray();
        if (editedPeers.Length == 0)
        {
            GroupDisplayStatus.Text = "请选择需要更新的设备接口；其他设备设置不会改变。";
            return;
        }
        if (inputs.Count == 1)
        {
            await current.UpdateMonitorGroupSubsetAsync(editedPeers.ToDictionary(name => name, _ => (MultiPeerMonitorSettings?)null, StringComparer.Ordinal), CancellationToken.None);
            editedDisplayPeers.Clear();
            editedHostInput = false;
            GroupDisplayStatus.Text = "已清除当前共屏设备的接口设置，其他设备不变。";
            return;
        }
        var mapping = MultiDeviceDisplaySelection.Validate(monitor, hostName, sharedPeers, inputs);
        var preferences = editedPeers.ToDictionary(name => name,
            name => inputs.TryGetValue(name, out var input) ? new MultiPeerMonitorSettings(mapping.MonitorId, hostInput, input) : null, StringComparer.Ordinal);
        await current.UpdateMonitorGroupSubsetAsync(preferences, CancellationToken.None);
        editedDisplayPeers.Clear();
        editedHostInput = false;
        GroupDisplayStatus.Text = "接口已保存。自动切屏尚未启用，目前只切换键鼠。";
    });
}
