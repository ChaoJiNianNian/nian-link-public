#if DISPLAY_LINK_CANDIDATE
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Collaboration;
using DesktopToolbox.DeskLink.Coordination;
using DesktopToolbox.Windows.DeskSwitch;

namespace NianLink.MultiDevice;

public partial class MainWindow
{
    private Button hostDisplaySetupBegin = null!, hostDisplaySetupReview = null!, hostDisplaySetupStop = null!;
    private Button peerDisplaySetupBegin = null!, peerDisplaySetupStop = null!;
    private TextBlock hostDisplaySetupStatus = null!, peerDisplaySetupStatus = null!;
    private readonly PeerSetupRetirement hostDisplaySetupRetirement = new(), peerDisplaySetupRetirement = new();
    private HostDisplaySetupRegistry? hostDisplaySetupRegistry;
    private long hostDisplaySetupGeneration;
    private HostDisplaySetupContext? hostDisplaySetup;
    private PeerDisplaySetupContext? peerDisplaySetup;
    private (DisplaySetupHandoff Handoff, DisplayGuardRegistration Registration, WindowsDisplaySetupHostService.ConfirmedDraft Receipt)? preparedDisplaySetup;
    private bool peerDisplaySetupPolling, peerDisplaySetupResponded;
    private bool peerDisplaySetupReady, hostDisplaySetupChecking;
    private MultiPeerDisplayCommandGuard? peerDisplayExecutionGuard;
    private CandidateDisplayWorkerSession? peerDisplayExecutionWorker;
    private long peerDisplaySetupStarted;
    private readonly DispatcherTimer peerDisplaySetupTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private sealed record HostDisplaySetupContext(MultiPeerRuntime Runtime, HostDisplaySetupRegistry Registry,
        DisplayOfferCandidate Candidate, WindowsDisplaySetupHostService Service, VerifiedLanBinding Binding, string Peer, DisplayMonitorInfo Monitor, uint HostInput,
        long Generation, long FormGeneration, long EditGeneration, MultiScreenLayout Layout);
    private sealed record PeerDisplaySetupContext(CollaborationClient Data, CollaborationClient SetupData, WindowsPeerLink Peer,
        PeerInvitationStore Store, MultiPeerInvitation Invitation, PeerDisplaySnapshot Snapshot, WindowsDisplaySetupPeerService Service);

    private void InitializeDisplaySetupUi()
    {
        if (HostDisplayLegacyPanel is null || HostDevicesCard.Child is not StackPanel devicePanel || PeerSettingsCard.Child is not StackPanel peerPanel)
            throw new System.InvalidOperationException("显示器设置界面不可用。");
        var hostPanel = HostDisplayLegacyPanel;
        var legacyHostStart = hostPanel.Children.Count;
        var legacyPeerStart = peerPanel.Children.Count;
        hostPanel.Children.Add(new TextBlock { Text = "双端显示器核对（测试）", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 16, 0, 4) });
        hostDisplaySetupBegin = new Button { Content = "请求对方核对显示器", HorizontalAlignment = HorizontalAlignment.Left };
        hostDisplaySetupReview = new Button { Content = "查看对方显示器", HorizontalAlignment = HorizontalAlignment.Left };
        hostDisplaySetupStop = new Button { Content = "停止显示器核对", HorizontalAlignment = HorizontalAlignment.Left };
        hostDisplaySetupBegin.Click += HostDisplaySetupBegin_Click;
        hostDisplaySetupReview.Click += HostDisplaySetupReview_Click;
        hostDisplaySetupStop.Click += HostDisplaySetupStop_Click;
        hostPanel.Children.Add(hostDisplaySetupBegin); hostPanel.Children.Add(hostDisplaySetupReview); hostPanel.Children.Add(hostDisplaySetupStop);
        InitializeCandidateDisplayStart(hostPanel);
        hostDisplaySetupStatus = new TextBlock { Text = "请先选择两端接口并保存共用屏测试配置；核对后仅保存未启用的配置。", TextWrapping = TextWrapping.Wrap };
        hostPanel.Children.Add(hostDisplaySetupStatus);
        InitializeCandidateDisplayObservation(hostPanel);
        InitializeCandidateDisplayStopRecovery(devicePanel);
        peerDisplaySetupBegin = new Button { Content = "发送本机显示器信息", HorizontalAlignment = HorizontalAlignment.Left };
        peerDisplaySetupStop = new Button { Content = "停止显示器核对", HorizontalAlignment = HorizontalAlignment.Left };
        peerDisplaySetupBegin.Click += PeerDisplaySetupBegin_Click;
        peerDisplaySetupStop.Click += PeerDisplaySetupStop_Click;
        peerPanel.Children.Add(peerDisplaySetupBegin); peerPanel.Children.Add(peerDisplaySetupStop);
        peerDisplaySetupStatus = new TextBlock { Text = "在主控发起请求后发送；自动切屏尚未启用。", TextWrapping = TextWrapping.Wrap };
        peerPanel.Children.Add(peerDisplaySetupStatus);
        // Keep the older two-sided setup alive for its existing lifecycle, but
        // expose only the host's single confirmation flow to users.
        for (var i = legacyHostStart; i < hostPanel.Children.Count; i++)
            if (hostPanel.Children[i] is UIElement element) element.Visibility = Visibility.Collapsed;
        for (var i = legacyPeerStart; i < peerPanel.Children.Count; i++)
            if (peerPanel.Children[i] is UIElement element) element.Visibility = Visibility.Collapsed;
        HostDevices.SelectionChanged += (_, _) => InvalidateHostDisplaySetup();
        GroupMonitorChoice.SelectionChanged += (_, _) => InvalidateHostDisplaySetup();
        peerDisplaySetupTimer.Tick += async (_, _) => await PollPeerDisplaySetupAsync();
        timer.Tick += async (_, _) => await RefreshPreparedHostDisplaySetupAsync();
    }

    private void InvalidateHostDisplaySetup()
    {
        Interlocked.Increment(ref hostDisplaySetupGeneration);
        var hadSetup = hostDisplaySetup is not null;
        hostDisplaySetup = null;
        preparedDisplaySetup = null;
        if (candidateDisplayStart is not null) candidateDisplayStart.IsEnabled = false;
        hostDisplaySetupRetirement.Invalidate();
        if (hadSetup && hostDisplaySetupStatus is not null)
            hostDisplaySetupStatus.Text = "设置已变化，原核对需停止并重新发起；自动切屏尚未启用。";
    }

    private void RetirePeerDisplaySetup()
    {
        var hadSetup = peerDisplaySetup is not null;
        peerDisplaySetup = null;
        peerDisplaySetupResponded = false;
        peerDisplaySetupReady = false;
        peerDisplayExecutionGuard = null;
        peerDisplayExecutionWorker = null;
        peerDisplaySetupTimer.Stop();
        peerDisplaySetupRetirement.Invalidate();
        if (hadSetup && peerDisplaySetupStatus is not null)
            peerDisplaySetupStatus.Text = "设置或连接已变化，原核对正在停止；自动切屏尚未启用。";
    }

    private bool IsHostDisplaySetupCurrent(HostDisplaySetupContext value) =>
        value.Generation == Interlocked.Read(ref hostDisplaySetupGeneration) &&
        value.FormGeneration == Interlocked.Read(ref displayFormGeneration) &&
        value.EditGeneration == Interlocked.Read(ref displayEditGeneration) &&
        ReferenceEquals(Volatile.Read(ref host), value.Runtime) && value.Runtime.NetworkLossStatus == HostNetworkLossStatus.None &&
        ReferenceEquals(Volatile.Read(ref discoveryHostBinding), value.Binding) && value.Binding.IsStillAvailableForDisplay() &&
        value.Registry.IsCurrent(value.Peer, value.Candidate);

    private static async Task<bool> CancelHostDisplaySetupAsync(WindowsDisplaySetupHostService service)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { return await service.CancelAsync(timeout.Token); }
        catch (Exception) { return false; }
    }

    private async void HostDisplaySetupBegin_Click(object sender, RoutedEventArgs e) => await WorkAsync(async () =>
    {
        InvalidateHostDisplaySetup();
        if (!await hostDisplaySetupRetirement.RetryStopAsync())
            throw new InvalidOperationException("上次显示器核对尚未确认停止，暂不能重新发起。");
        var runtime = host ?? throw new InvalidOperationException("请先准备主控并启动共享。");
        var registry = hostDisplaySetupRegistry ?? throw new InvalidOperationException("显示器核对尚未准备好。");
        var binding = discoveryHostBinding ?? throw new InvalidOperationException("主控局域网尚未准备好。");
        var device = SelectedHostDevice();
        if (device.Platform.Equals("mac", StringComparison.OrdinalIgnoreCase) || !runtime.Devices.Any(item => item.Name == device.Name))
            throw new InvalidOperationException("请选择已连接的 Windows 设备。");
        if (GroupMonitorChoice.SelectedItem is not DisplayMonitorInfo monitor || !HasReliableUniqueId(detectedDisplays, monitor))
            throw new InvalidOperationException("请先检测并选择可区分的共用显示器。");
        var candidate = registry.Find(device.Name) ?? throw new InvalidOperationException("设备显示器设置通道尚未准备好。");
        var hostInput = GetHostDisplaySetupInput(monitor);
        var form = Interlocked.Read(ref displayFormGeneration);
        var edits = Interlocked.Read(ref displayEditGeneration);
        var layout = await runtime.GetScreenTopologyAsync(CancellationToken.None)
            ?? throw new InvalidOperationException("请先保存包含本机和对方接口的共用屏测试配置。 ");
        if (!ReferenceEquals(host, runtime) || !ReferenceEquals(discoveryHostBinding, binding) ||
            form != Interlocked.Read(ref displayFormGeneration) || edits != Interlocked.Read(ref displayEditGeneration) ||
            !ReferenceEquals(GroupMonitorChoice.SelectedItem, monitor))
            throw new InvalidOperationException("显示器设置已变化，请重新核对。 ");
        var configured = RequireHostDisplayDraft(layout, layout.HostName, device.Name, monitor.Id, hostInput);
        if (!AskBlueConfirmation("核对共用显示器", $"本机显示器：{monitor.Name}\n本机接口：{DescribeDisplaySetupInput(monitor, hostInput)}\n对方接口：{DescribeDisplaySetupInput(monitor, configured)}\n\n请确认 {DisplayDeviceName(device.Name)} 也连接同一块屏幕。核对成功后保存测试配置，自动切屏仍关闭。", "确认并请求", CancellationToken.None)) return;
        var generation = Interlocked.Increment(ref hostDisplaySetupGeneration);
        HostDisplaySetupContext? value = null;
        var service = new WindowsDisplaySetupHostService(candidate, () => value is not null && IsHostDisplaySetupCurrent(value));
        value = new(runtime, registry, candidate, service, binding, device.Name, monitor with { Inputs = monitor.Inputs.ToArray() }, hostInput, generation,
            form, edits, layout);
        if (!hostDisplaySetupRetirement.TryStart(() => CancelHostDisplaySetupAsync(service)))
            throw new InvalidOperationException("上次显示器核对仍未确认停止。");
        hostDisplaySetup = value;
        try
        {
            await service.BeginAsync(MultiDeviceDisplayTopologyDraft.ScreenIdFor(monitor.Id), true);
            if (IsHostDisplaySetupCurrent(value)) hostDisplaySetupStatus.Text = "请求已发出，有效 30 秒；请在对方发送显示器信息。自动切屏尚未启用。";
        }
        catch { InvalidateHostDisplaySetup(); hostDisplaySetupStatus.Text = "请求未完成或结果待确认，请停止后重试。自动切屏尚未启用。"; throw; }
    });

    private async void HostDisplaySetupReview_Click(object sender, RoutedEventArgs e) => await WorkAsync(async () =>
    {
        var value = hostDisplaySetup ?? throw new InvalidOperationException("请先请求对方核对显示器。");
        if (!IsHostDisplaySetupCurrent(value)) throw new InvalidOperationException("显示器设置已变化，请重新发起。");
        var offer = await value.Service.InspectAsync() ?? throw new InvalidOperationException("还没有收到对方显示器信息，或请求已经过期。");
        if (!IsHostDisplaySetupCurrent(value)) return;
        if (offer.SelectedInput is not { } remoteInput) throw new InvalidOperationException("对方尚未确认显示器接口。");
        if (RequireHostDisplayDraft(value.Layout, value.Layout.HostName, value.Peer, value.Monitor.Id, value.HostInput) != remoteInput)
            throw new InvalidOperationException("对方选择的接口与测试配置不一致，请重新核对并保存配置。 ");
        string review;
        try { review = BuildHostDisplayReview(value.Monitor, DisplayDeviceName(value.Peer), value.HostInput, remoteInput); }
        catch { InvalidateHostDisplaySetup(); throw; }
        if (!AskBlueConfirmation("确认同一块显示器", review, "确认是同一块屏", CancellationToken.None)) return;
        if (!IsHostDisplaySetupCurrent(value)) return;
        try
        {
            await value.Service.BeginChallengeAsync(offer.OfferId, true);
            var started = Stopwatch.StartNew();
            while (started.Elapsed < TimeSpan.FromSeconds(4.8) && IsHostDisplaySetupCurrent(value))
            {
                WindowsDisplaySetupHostService.ConfirmedDraft result;
                try
                {
                    result = await value.Service.ConfirmDraftAsync(offer.OfferId, true);
                }
                catch (InvalidOperationException) when (started.Elapsed < TimeSpan.FromSeconds(4.8) && IsHostDisplaySetupCurrent(value))
                { await Task.Delay(200); continue; }
                if (result.Offer.OfferId != offer.OfferId) throw new InvalidOperationException("显示器核对结果已变化。 ");
                await SaveConfirmedHostDisplayDraftAsync(value, result);
                return;
            }
            throw new InvalidOperationException("对方未在有效期内完成显示器核对，请重新发起。");
        }
        catch
        {
            if (ReferenceEquals(hostDisplaySetup, value))
            {
                InvalidateHostDisplaySetup();
                hostDisplaySetupStatus.Text = "核对未完成；可能已保留未启用的测试草稿，请重新核对。自动切屏关闭。";
            }
            throw;
        }
    });

    private static uint RequireHostDisplayDraft(MultiScreenLayout layout, string hostName, string peerName, string monitorId, uint hostInput)
    {
        var screenId = MultiDeviceDisplayTopologyDraft.ScreenIdFor(monitorId);
        var screen = layout.Screens.SingleOrDefault(item => item.ScreenId == screenId);
        var local = screen?.Attachments.SingleOrDefault(item => item.DeviceName == hostName);
        var remote = screen?.Attachments.SingleOrDefault(item => item.DeviceName == peerName);
        if (screen is null || screen.IsBuiltIn || screen.ManualSwitchOnly || screen.AutoSwitchEnabled ||
            local?.LocalMonitorId != monitorId || local.Input != hostInput || remote is null ||
            remote.Input is not { } input || input is 0 or > 255 || input == hostInput)
            throw new InvalidOperationException("请先保存本机和对方不同接口的共用屏测试配置，再重新核对。 ");
        return input;
    }

    private async Task SaveConfirmedHostDisplayDraftAsync(HostDisplaySetupContext value, WindowsDisplaySetupHostService.ConfirmedDraft receipt)
    {
        if (!IsHostDisplaySetupCurrent(value)) return;
        try
        {
            await value.Runtime.BindDisabledPeerScreenDraftAsync(value.Layout, receipt, value.Monitor.Id, value.HostInput, true, CancellationToken.None);
            if (!IsHostDisplaySetupCurrent(value)) return;
            var refreshed = await value.Runtime.GetScreenTopologyAsync(CancellationToken.None);
            if (!IsHostDisplaySetupCurrent(value)) return;
            loadedDisplayLayout = refreshed;
            loadedDisplayDraft = refreshed?.Screens.SingleOrDefault(item => item.ScreenId == MultiDeviceDisplayTopologyDraft.ScreenIdFor(value.Monitor.Id));
            hostDisplaySetupStatus.Text = "配置已保存，正在核对对方设备；自动切屏关闭。";
            _ = PrepareHostDisplaySetupAsync(value, receipt);
        }
        catch
        {
            if (IsHostDisplaySetupCurrent(value))
                hostDisplaySetupStatus.Text = "保存未确认，可能已保留未启用的测试草稿，请重新核对。自动切屏关闭。";
            throw;
        }
    }

    private async Task PrepareHostDisplaySetupAsync(HostDisplaySetupContext value, WindowsDisplaySetupHostService.ConfirmedDraft receipt)
    {
        try
        {
            var prepared = await value.Service.PrepareRegisteredExecutionAsync(value.Runtime, receipt, CancellationToken.None);
            if (!ReferenceEquals(hostDisplaySetup, value) || !IsHostDisplaySetupCurrent(value)) return;
            preparedDisplaySetup = (prepared.Handoff, prepared.Registration, receipt);
            hostDisplaySetupStatus.Text = "两台设备的显示器设置已核对，请确认当前画面以开始共屏测试。";
            await StartCandidateDisplayGraphAsync(value);
        }
        catch (Exception)
        {
            if (!ReferenceEquals(hostDisplaySetup, value)) return;
            InvalidateHostDisplaySetup();
            hostDisplaySetupStatus.Text = "对方显示器核对未完成，请重新发起；自动切屏尚未开启。";
        }
    }

    private async Task RefreshPreparedHostDisplaySetupAsync()
    {
        var value = hostDisplaySetup;
        var prepared = preparedDisplaySetup;
        if (value is null || prepared is null || hostDisplaySetupChecking || candidateDisplayStarting) return;
        hostDisplaySetupChecking = true;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var current = IsHostDisplaySetupCurrent(value) &&
                await value.Service.IsHandoffReadyAsync(prepared.Value.Handoff, timeout.Token);
            if (candidateDisplayStarting || preparedDisplaySetup is null) return;
            if (current && ReferenceEquals(hostDisplaySetup, value) && IsHostDisplaySetupCurrent(value)) return;
            if (!ReferenceEquals(hostDisplaySetup, value)) return;
            InvalidateHostDisplaySetup();
            hostDisplaySetupStatus.Text = "本次显示器核对已失效，请重新核对；自动切屏尚未开启。";
        }
        catch (Exception)
        {
            if (candidateDisplayStarting || preparedDisplaySetup is null || !ReferenceEquals(hostDisplaySetup, value)) return;
            InvalidateHostDisplaySetup();
            hostDisplaySetupStatus.Text = "无法确认显示器核对状态，请重新核对；自动切屏尚未开启。";
        }
        finally { hostDisplaySetupChecking = false; }
    }

    private uint GetHostDisplaySetupInput(DisplayMonitorInfo monitor)
    {
        var name = HostName.Text.Trim();
        if (manualInputMode?.IsChecked == true)
        {
            if (!manualDisplayChoices.TryGetValue(name, out var box) || string.IsNullOrWhiteSpace(box.Text))
                throw new InvalidOperationException("请选择或填写本机连接的显示器接口。");
            return MultiDeviceDisplayTopologyDraft.ParseManualInput(box.Text);
        }
        if (!displayChoices.TryGetValue(name, out var choice) || choice.SelectedValue is not uint input || input is 0 or > 255 ||
            !monitor.Inputs.Any(item => item.Value == input))
            throw new InvalidOperationException("请选择本机连接的显示器接口。");
        return input;
    }

    private static string DescribeDisplaySetupInput(DisplayMonitorInfo monitor, uint input)
    {
        var reported = monitor.Inputs.FirstOrDefault(item => item.Value == input);
        return reported is null ? $"编号 {input}（未报告名称，请核对接口）" : $"{reported.Label}，编号 {input}（候选名称，请核对）";
    }

    private static string BuildHostDisplayReview(DisplayMonitorInfo monitor, string peerName, uint hostInput, uint remoteInput)
    {
        if (hostInput is 0 or > 255 || remoteInput is 0 or > 255 || hostInput == remoteInput)
            throw new InvalidOperationException("两台电脑的接口编号无效或相同，请分别核对接线后重新设置。");
        return $"请确认两台电脑连接的是同一块显示器。\n\n本机显示器：{monitor.Name}\n本机接口：{DescribeDisplaySetupInput(monitor, hostInput)}\n\n" +
            $"对方设备：{peerName}\n对方显示器名称请在对方电脑核对\n对方接口：{DescribeDisplaySetupInput(monitor, remoteInput)}\n\n" +
            "接口名称依据常见编号显示，仅供参考，请按实际接线核对。确认后保存未启用的测试配置，不保存切屏授权。";
    }

    private async void HostDisplaySetupStop_Click(object sender, RoutedEventArgs e) => await WorkAsync(async () =>
    {
        InvalidateHostDisplaySetup();
        var stopped = await hostDisplaySetupRetirement.RetryStopAsync();
        hostDisplaySetupStatus.Text = stopped
            ? "本次显示器核对已停止；自动切屏尚未启用。"
            : "停止结果尚未确认，暂不能开始新的核对；请稍后再点停止。";
    });

    private bool IsPeerDisplaySetupCurrent(PeerDisplaySetupContext value)
    {
        if (!peerDisplayFence.IsCurrent(value.Snapshot) || !ReferenceEquals(Volatile.Read(ref peerData), value.Data) ||
            !ReferenceEquals(Volatile.Read(ref peer), value.Peer) || !ReferenceEquals(Volatile.Read(ref peerStore), value.Store)) return false;
        try { return ReferenceEquals(value.Store.Get(), value.Invitation); }
        catch (Exception) { return false; }
    }

    private async void PeerDisplaySetupBegin_Click(object sender, RoutedEventArgs e) => await WorkAsync(async () =>
    {
        // A failed withdrawal is retained and retried against the same offer.
        if (!await peerDisplaySetupRetirement.RetryStopAsync())
            throw new InvalidOperationException("上次显示器核对尚未确认停止，请先点击停止并重试。");
        var data = peerData ?? throw new InvalidOperationException("请先连接主控。");
        var currentPeer = peer ?? throw new InvalidOperationException("请先连接主控。");
        var store = peerStore ?? throw new InvalidOperationException("请先确认主控配对。");
        var invitation = store.Get() ?? throw new InvalidOperationException("请先确认主控配对。");
        if (peerKeyboardSnapshot?.ConnectionState != DeskLinkConnectionState.Connected || peerKeyboardSnapshot.PendingPeerFingerprint is not null)
            throw new InvalidOperationException("请先完成主控连接及键鼠身份核对。");
        var snapshot = CapturePeerDisplaySnapshot() ?? throw new InvalidOperationException("请先检测并确认本机显示器及接口。");
        if (peerMonitorChoice.SelectedItem is not DisplayMonitorInfo monitor || displayBridge is not { } bridge)
            throw new InvalidOperationException("请重新检测本机显示器。");
        var inputs = monitor.Inputs.Select(item => item.Value).ToArray();
        if (inputs.Length > 16 || inputs.Any(input => input is 0 or > 255) || inputs.Distinct().Count() != inputs.Length)
            throw new InvalidOperationException("显示器报告的接口信息无效，请重新检测。");
        PeerDisplaySetupContext? value = null;
        // The setup connection must outlive ordinary peerData when a withdrawal
        // result is unknown, so the same authenticated offer can be retired later.
        var setupData = MultiPeerCollaborationClient.Open(invitation, true);
        var service = new WindowsDisplaySetupPeerService(setupData,
            () => value is not null && IsPeerDisplaySetupCurrent(value),
            (selection, token) => selection.MonitorId == snapshot.MonitorId && selection.Input == snapshot.Input
                ? VerifyPeerDisplaySnapshotAsync(snapshot, token) : Task.FromResult(false),
            () => bridge.HasUnfinishedChild);
        value = new(data, setupData, currentPeer, store, invitation, snapshot, service);
        if (!peerDisplaySetupRetirement.TryStart(() => StopAndDisposePeerDisplaySetupAsync(service, setupData)))
        {
            await setupData.DisposeAsync();
            throw new InvalidOperationException("上次显示器核对尚未确认停止。");
        }
        peerDisplaySetup = value; peerDisplaySetupResponded = false;
        peerDisplaySetupReady = false;
        peerDisplaySetupTimer.Interval = TimeSpan.FromMilliseconds(250);
        try
        {
            peerDisplaySetupStatus.Text = "正在重新检测本机显示器并发送信息…";
            await service.PublishAsync(new(snapshot.MonitorId, snapshot.Input, Array.AsReadOnly(inputs)), true);
            if (ReferenceEquals(peerDisplaySetup, value) && IsPeerDisplaySetupCurrent(value))
            {
                peerDisplaySetupStatus.Text = "已发送本次显示器信息，请在主控核对；自动切屏尚未启用。";
                peerDisplaySetupStarted = Stopwatch.GetTimestamp();
                peerDisplaySetupTimer.Start();
            }
        }
        catch
        {
            if (ReferenceEquals(peerDisplaySetup, value))
            {
                InvalidatePeerDisplayDetection();
                peerDisplaySetupStatus.Text = "发送未完成或结果待确认，请停止核对后重试；自动切屏尚未启用。";
            }
            throw;
        }
    });

    private static async Task<bool> StopAndDisposePeerDisplaySetupAsync(WindowsDisplaySetupPeerService service, CollaborationClient data)
    {
        // On false/exception the caller retains this same owner and client for a
        // retry. A re-pair can make the old credential unusable; that remains unknown.
        if (!await service.StopAsync()) return false;
        await data.DisposeAsync();
        return true;
    }

    private async void PeerDisplaySetupStop_Click(object sender, RoutedEventArgs e) => await WorkAsync(async () =>
    {
        InvalidatePeerDisplayDetection();
        var stopped = await peerDisplaySetupRetirement.RetryStopAsync();
        peerDisplaySetupStatus.Text = stopped
            ? "本次显示器核对已停止；自动切屏尚未启用。"
            : "停止结果尚未确认，暂不能开始新的核对；请稍后再点停止。";
    });

    private async Task PollPeerDisplaySetupAsync()
    {
        var value = peerDisplaySetup;
        if (value is null || peerDisplaySetupPolling) return;
        peerDisplaySetupPolling = true;
        try
        {
            if (!IsPeerDisplaySetupCurrent(value))
            {
                if (ReferenceEquals(peerDisplaySetup, value)) InvalidatePeerDisplayDetection();
                return;
            }
            if (!peerDisplaySetupReady && Stopwatch.GetElapsedTime(peerDisplaySetupStarted) >= TimeSpan.FromSeconds(30))
            {
                InvalidatePeerDisplayDetection();
                peerDisplaySetupStatus.Text = "本次显示器核对已超时，正在停止；自动切屏尚未启用。";
                return;
            }
            if (peerDisplaySetupReady)
            {
                if (peerDisplayExecutionWorker is null && peerDisplayExecutionGuard is { } guard)
                    await TryStartPeerCandidateDisplayExecutionAsync(value, guard);
                if (await value.Service.IsExecutionPreparationCurrentAsync(CancellationToken.None) &&
                    ReferenceEquals(peerDisplaySetup, value) && IsPeerDisplaySetupCurrent(value)) return;
                if (ReferenceEquals(peerDisplaySetup, value))
                {
                    InvalidatePeerDisplayDetection();
                    peerDisplaySetupStatus.Text = "本次显示器核对已失效，请重新核对；自动切屏尚未开启。";
                }
            }
            else if (!peerDisplaySetupResponded && await value.Service.RespondOnceAsync() && ReferenceEquals(peerDisplaySetup, value) && IsPeerDisplaySetupCurrent(value))
            {
                peerDisplaySetupResponded = true;
                peerDisplaySetupStatus.Text = "已回应主控，正在核对显示器连接；自动切屏尚未开启。";
            }
            else if (peerDisplaySetupResponded)
            {
                var guard = await value.Service.AdvanceExecutionPreparationAsync((offer, _) => Task.FromResult(
                    IsPeerDisplaySetupCurrent(value) && offer.Host == value.Invitation.HostName &&
                    offer.Peer == value.Invitation.PeerName && offer.MonitorId == value.Snapshot.MonitorId &&
                    offer.PeerInput == value.Snapshot.Input && offer.HostInput != offer.PeerInput), CancellationToken.None);
                if (guard is not null && ReferenceEquals(peerDisplaySetup, value) && IsPeerDisplaySetupCurrent(value))
                {
                    peerDisplaySetupReady = true;
                    peerDisplayExecutionGuard = guard;
                    peerDisplaySetupTimer.Interval = TimeSpan.FromSeconds(2);
                    peerDisplaySetupStatus.Text = "本机显示器设置已核对；自动切屏尚未开启。";
                }
            }
        }
        catch (Exception)
        {
            if (ReferenceEquals(peerDisplaySetup, value))
            {
                InvalidatePeerDisplayDetection();
                peerDisplaySetupStatus.Text = "显示器核对中断，请停止后重新核对；自动切屏尚未启用。";
            }
        }
        finally { peerDisplaySetupPolling = false; }
    }
}
#endif
