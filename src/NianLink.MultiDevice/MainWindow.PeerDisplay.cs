#if DISPLAY_LINK_CANDIDATE
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Collaboration;
using DesktopToolbox.Windows.DeskSwitch;

namespace NianLink.MultiDevice;

// In-memory UI selection only. It does not grant access or assert physical screen identity.
internal sealed record PeerDisplaySelection(string MonitorId, uint Input, long EditGeneration);

public partial class MainWindow
{
    private ComboBox peerMonitorChoice = null!, peerInputChoice = null!;
    private CheckBox peerConfirmConnection = null!, peerManualInputMode = null!;
    private TextBox peerManualInput = null!;
    private TextBlock peerDisplayStatus = null!;
    private DisplayMonitorInfo[] peerDetectedDisplays = [];
    private long peerDisplayGeneration, peerDisplayEditGeneration;
    private readonly PeerDisplaySnapshotFence peerDisplayFence = new();
    private bool peerDisplayConfirmationBound;
    private PeerInvitationStore? peerDisplayConfirmedStore;
    private MultiPeerInvitation? peerDisplayConfirmedInvitation;
    private WindowsPeerLink? peerDisplayConfirmedPeer;
    private CollaborationClient? peerDisplayConfirmedData;

    private void InitializePeerDisplayDetectionUi()
    {
        if (PeerSettingsCard.Child is not StackPanel panel) throw new InvalidOperationException("被控端设置界面不可用。");
        var legacyStart = panel.Children.Count;
        panel.Children.Add(new TextBlock { Text = "本机显示器（测试）", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 18, 0, 4) });
        panel.Children.Add(new TextBlock { Text = "检测并核对本机显示器和接线。检测本身不会发送信息；点击下方“发送本机显示器信息”后才会发送。本次不保存授权，也不启用自动切屏。", TextWrapping = TextWrapping.Wrap });
        var detect = new Button { Content = "检测本机显示器", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 4) };
        detect.Click += DetectPeerDisplay_Click;
        panel.Children.Add(detect);
        peerMonitorChoice = new ComboBox { DisplayMemberPath = "Name" };
        peerMonitorChoice.SelectionChanged += PeerMonitorChoice_SelectionChanged;
        panel.Children.Add(peerMonitorChoice);
        panel.Children.Add(new TextBlock { Text = "本机连接的接口（请按实际接线核对）", Margin = new Thickness(0, 8, 0, 0) });
        peerInputChoice = new ComboBox { DisplayMemberPath = "Label", SelectedValuePath = "Value" };
        peerInputChoice.SelectionChanged += (_, _) => ResetPeerDisplayConfirmation();
        panel.Children.Add(peerInputChoice);
        peerManualInputMode = new CheckBox { Content = "手动填写接口编号", Margin = new Thickness(0, 6, 0, 0) };
        peerManualInputMode.Checked += PeerManualInputModeChanged;
        peerManualInputMode.Unchecked += PeerManualInputModeChanged;
        panel.Children.Add(peerManualInputMode);
        peerManualInput = new TextBox { Visibility = Visibility.Collapsed, ToolTip = "输入 1 到 255 的十进制数，或 0x 开头的十六进制数" };
        peerManualInput.TextChanged += (_, _) => ResetPeerDisplayConfirmation();
        panel.Children.Add(peerManualInput);
        peerConfirmConnection = new CheckBox { Content = "我已核对本机显示器和连接接口", IsEnabled = false, Margin = new Thickness(0, 6, 0, 0) };
        peerConfirmConnection.Checked += PeerDisplayConfirmation_Checked;
        peerConfirmConnection.Unchecked += (_, _) => ClearPeerDisplayConfirmationBinding();
        panel.Children.Add(peerConfirmConnection);
        peerDisplayStatus = new TextBlock { Text = "尚未检测；自动切屏尚未启用。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        panel.Children.Add(peerDisplayStatus);
        for (var i = legacyStart; i < panel.Children.Count; i++)
            if (panel.Children[i] is UIElement element) element.Visibility = Visibility.Collapsed;
    }

    private async void DetectPeerDisplay_Click(object sender, RoutedEventArgs e) => await WorkAsync(async () =>
    {
        InvalidatePeerDisplayDetection();
        var generation = peerDisplayGeneration;
        peerDetectedDisplays = [];
        peerMonitorChoice.ItemsSource = null;
        peerDisplayStatus.Text = "正在检测本机显示器…";
        displayBridge ??= new SafeDisplayBridgeProcess(Path.Combine(AppContext.BaseDirectory, "DisplayBridge.exe"));
        await FinishPeerDetectionAsync(displayBridge.ListAsync(CancellationToken.None), generation);
    });

    private async Task FinishPeerDetectionAsync(Task<DisplayMonitorInfo[]> detection, long generation)
    {
        DisplayMonitorInfo[] displays;
        try { displays = await detection; }
        catch (Exception) when (generation != peerDisplayGeneration) { return; }
        catch (Exception)
        {
            peerDisplayStatus.Text = "本机显示器检测未完成，请查看下方错误提示；自动切屏尚未启用。";
            throw;
        }
        if (generation != peerDisplayGeneration) return;
        peerDetectedDisplays = LabelDetectedDisplays(displays);
        peerMonitorChoice.ItemsSource = peerDetectedDisplays;
        peerMonitorChoice.SelectedItem = null;
        peerInputChoice.ItemsSource = null;
        ResetPeerDisplayConfirmation();
        peerDisplayStatus.Text = displays.Length == 0
            ? "未检测到显示器，请检查连接；自动切屏尚未启用。"
            : "请选择共用显示器和实际连接的接口；自动切屏尚未启用。";
    }

    private void InvalidatePeerDisplayDetection()
    {
        peerDisplayGeneration++;
        ResetPeerDisplayConfirmation();
    }

    private void InvalidatePeerDisplayBeforePairing() => InvalidatePeerDisplayDetection();

    private void PeerMonitorChoice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ResetPeerDisplayConfirmation();
        peerInputChoice.ItemsSource = null;
        if (peerMonitorChoice.SelectedItem is not DisplayMonitorInfo monitor) return;
        if (!HasReliableUniqueId(peerDetectedDisplays, monitor))
        {
            peerDisplayStatus.Text = "显示器身份无法唯一识别，请检查连接；自动切屏尚未启用。";
            return;
        }
        peerInputChoice.ItemsSource = monitor.Inputs;
        peerInputChoice.SelectedItem = null;
        peerDisplayStatus.Text = monitor.Inputs.Length == 0
            ? "显示器未报告接口列表，可根据可靠资料手动填写编号；自动切屏尚未启用。"
            : "请选择本机实际连接的接口；显示器报告的编号不能证明当前画面。自动切屏尚未启用。";
    }

    private void PeerManualInputModeChanged(object sender, RoutedEventArgs e)
    {
        if (peerManualInput is null) return;
        peerManualInput.Visibility = peerManualInputMode.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        peerInputChoice.Visibility = peerManualInputMode.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
        ResetPeerDisplayConfirmation();
    }

    private void ResetPeerDisplayConfirmation()
    {
        if (peerConfirmConnection is null) return;
        ClearPeerDisplayConfirmationBinding();
        peerConfirmConnection.IsChecked = false;
        var monitor = peerMonitorChoice.SelectedItem as DisplayMonitorInfo;
        var validInput = peerManualInputMode.IsChecked == true
            ? IsValidPeerManualInput(peerManualInput.Text)
            : peerInputChoice.SelectedValue is uint input && input is > 0 and <= 255;
        peerConfirmConnection.IsEnabled = monitor is not null && HasReliableUniqueId(peerDetectedDisplays, monitor) && validInput;
    }

    private void ClearPeerDisplayConfirmationBinding()
    {
        peerDisplayFence.Invalidate();
        RetirePeerDisplaySetup();
        peerDisplayEditGeneration++;
        peerDisplayConfirmationBound = false;
        peerDisplayConfirmedStore = null; peerDisplayConfirmedInvitation = null;
        peerDisplayConfirmedPeer = null; peerDisplayConfirmedData = null;
    }

    private void PeerDisplayConfirmation_Checked(object sender, RoutedEventArgs e)
    {
        ClearPeerDisplayConfirmationBinding();
        if (PeerDisplayPairingInProgress())
        {
            ResetPeerDisplayConfirmation();
            peerDisplayStatus.Text = "配对正在进行，请结束后重新核对显示器；自动切屏尚未启用。";
            return;
        }
        try
        {
            peerDisplayConfirmedStore = peerStore;
            peerDisplayConfirmedInvitation = peerStore?.Get();
            peerDisplayConfirmedPeer = peer;
            peerDisplayConfirmedData = peerData;
            peerDisplayConfirmationBound = true;
        }
        catch (Exception)
        {
            ResetPeerDisplayConfirmation();
            peerDisplayStatus.Text = "当前配对状态无法确认，请重新核对；自动切屏尚未启用。";
        }
    }

    private static bool IsValidPeerManualInput(string value)
    {
        try { _ = MultiDeviceDisplayTopologyDraft.ParseManualInput(value); return true; }
        catch (InvalidOperationException) { return false; }
    }

    private PeerDisplaySelection? GetPeerDisplaySelection()
    {
        if (PeerDisplayPairingInProgress()) { ResetPeerDisplayConfirmation(); return null; }
        if (peerConfirmConnection.IsChecked != true || !peerConfirmConnection.IsEnabled || !peerDisplayConfirmationBound ||
            peerMonitorChoice.SelectedItem is not DisplayMonitorInfo monitor || !HasReliableUniqueId(peerDetectedDisplays, monitor)) return null;
        try
        {
            if (!ReferenceEquals(peerDisplayConfirmedStore, peerStore) ||
                !ReferenceEquals(peerDisplayConfirmedInvitation, peerStore?.Get()) ||
                !ReferenceEquals(peerDisplayConfirmedPeer, peer) || !ReferenceEquals(peerDisplayConfirmedData, peerData))
            {
                ResetPeerDisplayConfirmation();
                return null;
            }
        }
        catch (Exception) { ResetPeerDisplayConfirmation(); return null; }
        uint input;
        if (peerManualInputMode.IsChecked == true)
        {
            if (!IsValidPeerManualInput(peerManualInput.Text)) return null;
            input = MultiDeviceDisplayTopologyDraft.ParseManualInput(peerManualInput.Text);
        }
        else if (peerInputChoice.SelectedValue is uint selected && selected is > 0 and <= 255)
            input = selected;
        else return null;
        return new(monitor.Id, input, peerDisplayEditGeneration);
    }

    private bool PeerDisplayPairingInProgress()
    {
#if FILELESS_PAIRING_CANDIDATE
        return incomingPromptOpen || filelessPeerHandoff || filelessDeliveryFinished is not null;
#else
        return false;
#endif
    }

    private bool IsPeerDisplaySelectionCurrent(PeerDisplaySelection? selection) => selection is not null && selection == GetPeerDisplaySelection();

    // Capture must happen on the window thread. Later validity checks and the
    // read-only helper operation do not touch controls from worker threads.
    private PeerDisplaySnapshot? CapturePeerDisplaySnapshot()
    {
        var selected = GetPeerDisplaySelection();
        return selected is null ? null : peerDisplayFence.Capture(selected);
    }

    private bool IsPeerDisplaySnapshotCurrent(PeerDisplaySnapshot? snapshot) => peerDisplayFence.IsCurrent(snapshot);

    private Task<bool> VerifyPeerDisplaySnapshotAsync(PeerDisplaySnapshot snapshot, CancellationToken ct)
    {
        var bridge = Volatile.Read(ref displayBridge);
        return bridge is null ? Task.FromResult(false) :
            peerDisplayFence.VerifyAsync(snapshot, bridge.ListAsync, () => bridge.HasUnfinishedChild, ct);
    }
}
#endif
