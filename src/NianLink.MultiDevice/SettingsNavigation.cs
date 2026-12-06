using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace NianLink.MultiDevice;

public partial class MainWindow
{
    private bool hasConnectedDisplayDevice;
    private readonly DisplayModeSelections displayModeSelections = new();
#if DISPLAY_LINK_CANDIDATE
    private bool displayModeChangePending;

    private async Task<bool> PrepareSeparateDisplayAsync(DesktopToolbox.DeskLink.TrustedDeviceIdentity selected)
    {
        var current = host;
        if (displayModeChangePending) { RefreshDisplayMode(hasConnectedDisplayDevice); return false; }
        displayModeChangePending = true;
        var modeWasEnabled = HostDisplayModeChoice.IsEnabled;
        var cardWasEnabled = HostDisplayCard.IsEnabled;
        HostDisplayModeChoice.IsEnabled = false;
        HostDisplayCard.IsEnabled = false;
        // Restore the visible radio selection until the old screen operation
        // has actually finished and the mode can safely change.
        RefreshDisplayMode(hasConnectedDisplayDevice);
        try
        {
            if (current is not null && displayModeSelections.IsShared(selected.Name, selected.Fingerprint))
                await current.ReturnHostAnchorBeforeModeChangeAsync(selected.Name, CancellationToken.None);
            if (!ReferenceEquals(host, current) || HostDevices.SelectedItem is not DesktopToolbox.DeskLink.TrustedDeviceIdentity stillSelected ||
                stillSelected.Name != selected.Name || !string.Equals(stillSelected.Fingerprint, selected.Fingerprint, StringComparison.OrdinalIgnoreCase))
            {
                RefreshDisplayMode(hasConnectedDisplayDevice);
                return false;
            }
            return true;
        }
        catch (Exception)
        {
            RefreshDisplayMode(hasConnectedDisplayDevice);
            RefreshHostAnchorStatus();
            ShowSettingsPage("HostDevicesCard");
            Feedback.Text = "回到主控画面尚未确认，请检查画面后重试。";
            return false;
        }
        finally
        {
            HostDisplayModeChoice.IsEnabled = modeWasEnabled;
            HostDisplayCard.IsEnabled = cardWasEnabled;
            displayModeChangePending = false;
        }
    }
#endif

    private bool displayModeSyncRunning;

    /// <summary>The saved screen topology is the source of truth; the in-memory choice only
    /// remembers a pending edit. Without this the radios fall back to "separate screens"
    /// after every restart even though a shared screen was configured.</summary>
    private async Task SyncDisplayModeFromTopologyAsync(bool force = false)
    {
#if DISPLAY_LINK_CANDIDATE
        try
        {
            var current = host;
            var selected = HostDevices.SelectedItem as DesktopToolbox.DeskLink.TrustedDeviceIdentity;
            if (current is null || selected is null) return;
            DesktopToolbox.DeskLink.Coordination.MultiScreenLayout? layout;
            try { layout = await current.GetScreenTopologyAsync(CancellationToken.None); }
            catch (Exception) { return; }
            if (!ReferenceEquals(host, current)) return;
            var shared = layout is not null && layout.Screens.Any(screen => !screen.IsBuiltIn && screen.Attachments.Count >= 2 &&
                screen.Attachments.Any(item => string.Equals(item.DeviceName, selected.Name, StringComparison.Ordinal) &&
                    item.Input is uint value && value is > 0 and <= 255));
            var known = displayModeSelections.TryGet(selected.Name, selected.Fingerprint, out _);
            if (force || !known) displayModeSelections.Set(selected.Name, selected.Fingerprint, shared);
            if (HostDevices.SelectedItem is DesktopToolbox.DeskLink.TrustedDeviceIdentity still && still.Name == selected.Name &&
                string.Equals(still.Fingerprint, selected.Fingerprint, StringComparison.OrdinalIgnoreCase))
                RefreshDisplayMode(hasConnectedDisplayDevice);
        }
        finally { displayModeSyncRunning = false; }
#endif
    }

    private void RefreshDisplayMode(bool connected)
    {
#if DISPLAY_LINK_CANDIDATE
        if (hasConnectedDisplayDevice && !connected) InvalidateHostDisplaySetup();
#endif
        displayModeSelections.SetHost(host);
        hasConnectedDisplayDevice = connected;
        var selected = HostDevices.SelectedItem as DesktopToolbox.DeskLink.TrustedDeviceIdentity;
        var shared = connected && selected is not null && displayModeSelections.IsShared(selected.Name, selected.Fingerprint);
        HostSharedScreen.IsChecked = shared;
        HostSeparateScreens.IsChecked = !shared;
        HostDisplayModeTarget.Text = selected is null ? "" : "当前设备 · " + DeviceLabelConverter.Normalize(DisplayDeviceName(selected.Name));
#if DISPLAY_LINK_CANDIDATE
        if (host is not null && selected is not null && !displayModeSelections.TryGet(selected.Name, selected.Fingerprint, out _) && !displayModeSyncRunning)
        {
            displayModeSyncRunning = true;
            _ = SyncDisplayModeFromTopologyAsync();
        }
#endif
        var state = DisplayModePolicy.For(connected, shared);
        HostDisplayModeChoice.Visibility = state.ShowModeChoice ? Visibility.Visible : Visibility.Collapsed;
        // 显示器页始终在侧栏可见：原型把它作为常驻页面（未配置时显示空状态即可）。
        HostDisplayNavigation.Visibility = Visibility.Visible;
    }

#if DISPLAY_LINK_CANDIDATE
    private async void SelectDisplayMode_Click(object sender, RoutedEventArgs e)
#else
    private void SelectDisplayMode_Click(object sender, RoutedEventArgs e)
#endif
    {
#if DISPLAY_LINK_CANDIDATE
        if (displayModeChangePending) { RefreshDisplayMode(hasConnectedDisplayDevice); return; }
#endif
        if (!hasConnectedDisplayDevice || HostDevices.SelectedItem is not DesktopToolbox.DeskLink.TrustedDeviceIdentity selected) return;
#if DISPLAY_LINK_CANDIDATE
        var requestedShared = HostSharedScreen.IsChecked == true;
        if (!requestedShared && !await PrepareSeparateDisplayAsync(selected)) return;
        displayModeSelections.Set(selected.Name, selected.Fingerprint, requestedShared);
#else
        displayModeSelections.Set(selected.Name, selected.Fingerprint, HostSharedScreen.IsChecked == true);
#endif
#if DISPLAY_LINK_CANDIDATE
        if (!requestedShared) InvalidateHostDisplaySetup();
#endif
        RefreshDisplayMode(hasConnectedDisplayDevice);
        if (hasConnectedDisplayDevice && HostSharedScreen.IsChecked == true)
            ShowSettingsPage("HostDisplayCard");
#if DISPLAY_LINK_CANDIDATE
        if (!requestedShared) await RemoveSelectedHostAnchorAsync(host, selected.Name);
#endif
    }

#if DISPLAY_LINK_CANDIDATE
    private async void UseSeparateDisplays_Click(object sender, RoutedEventArgs e)
#else
    private void UseSeparateDisplays_Click(object sender, RoutedEventArgs e)
#endif
    {
#if DISPLAY_LINK_CANDIDATE
        if (displayModeChangePending) { RefreshDisplayMode(hasConnectedDisplayDevice); return; }
#endif
        var selected = HostDevices.SelectedItem as DesktopToolbox.DeskLink.TrustedDeviceIdentity;
#if DISPLAY_LINK_CANDIDATE
        if (selected is not null && !await PrepareSeparateDisplayAsync(selected)) return;
        InvalidateHostDisplaySetup();
#endif
        if (selected is not null) displayModeSelections.Set(selected.Name, selected.Fingerprint, false);
        HostSeparateScreens.IsChecked = true;
        RefreshDisplayMode(hasConnectedDisplayDevice);
        ShowSettingsPage("HostDevicesCard");
#if DISPLAY_LINK_CANDIDATE
        if (selected is not null) await RemoveSelectedHostAnchorAsync(host, selected.Name);
#endif
    }

    private void ForgetDisplayMode(string name) => displayModeSelections.Forget(name);

    private static readonly string[] HostPages = ["HostConnectionCard", "HostPairingCard", "HostDevicesCard", "HostTopologyCard", "HostKeyboardCard", "HostDisplayCard", "HostPreviewCard", "HostFilesCard", "HostSettingsCard"];
    private static readonly string[] PeerPages = ["PeerSummaryCard", "PeerConnectionCard", "PeerPairingCard", "PeerDevicesCard", "PeerPreviewCard", "PeerFilesCard", "PeerDisplayCard", "PeerSettingsCard"];

    private void InitializeSettingsPages()
    {
        ShowSettingsPage("HostDevicesCard");
        ShowSettingsPage("PeerSummaryCard");
    }

    private void SelectWorkspaceRole_Click(object sender, RoutedEventArgs e)
    {
        if (productRole is AutomaticPackageRole.Host or AutomaticPackageRole.Peer) return;
        if (sender is not Button { Tag: string role } || !ModeTabs.IsEnabled) return;
        if (role == "0") ModeTabs.SelectedIndex = 0;
        else if (role == "1") { ModeTabs.SelectedIndex = 1; ShowSettingsPage("PeerConnectionCard"); }
    }

    private async void NavigateSettings_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string name }) return;
        try { await StopDiscoveryUiAsync(); ShowSettingsPage(name); }
        catch (System.Exception error) { ShowFailure(error, "停止局域网发现"); }
    }

    private void ShowSettingsPage(string name)
    {
        // 原型的侧栏没有独立“准备主控/配对”页：这两处旧入口并入发现与配对页。
        name = name switch { "HostConnectionCard" => "HostPairingCard", "PeerPairingCard" => "PeerConnectionCard", _ => name };
        bool isHost = System.Array.IndexOf(HostPages, name) >= 0;
        var pages = isHost ? HostPages : PeerPages;
        if (System.Array.IndexOf(pages, name) < 0) return;
        foreach (var page in pages)
            if (FindName(page) is FrameworkElement element)
                element.Visibility = page == name ? Visibility.Visible : Visibility.Collapsed;
        if (isHost) HostIntroCard.Visibility = name == "HostConnectionCard" ? Visibility.Visible : Visibility.Collapsed;
        var buttons = isHost ? HostSections : PeerSections;
        var navTag = name == "HostTopologyCard" ? "HostDevicesCard" : name;
        foreach (var child in buttons.Children)
        {
            if (child is not Button button) continue;
            NavState.SetActive(button, Equals(button.Tag, navTag));
        }
        (isHost ? HostScroll : PeerScroll).ScrollToTop();
    }
}
