#if DISPLAY_LINK_CANDIDATE
using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Coordination;
using DesktopToolbox.Windows.DeskSwitch;

namespace NianLink.MultiDevice;

public partial class MainWindow
{
    private StackPanel candidateObservationPanel = null!;
    private TextBlock candidateObservationText = null!;
    private Button candidateObservationSource = null!, candidateObservationTarget = null!;
    private (MultiPeerRuntime Runtime, string Screen, string Monitor, long Generation, CandidateDisplaySession.Observation Value)? candidateObservation;
    private bool candidateObservationRefreshing;
    private long candidateObservationGeneration;

    private void InitializeCandidateDisplayObservation(StackPanel panel)
    {
        candidateObservationPanel = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 12, 0, 0) };
        candidateObservationText = new TextBlock { TextWrapping = TextWrapping.Wrap };
        candidateObservationPanel.Children.Add(candidateObservationText);
        var buttons = new WrapPanel();
        candidateObservationSource = new Button { Margin = new Thickness(0, 4, 8, 0) };
        candidateObservationTarget = new Button { Margin = new Thickness(0, 4, 0, 0) };
        candidateObservationSource.Click += async (_, _) => await ConfirmCandidateObservationAsync(false);
        candidateObservationTarget.Click += async (_, _) => await ConfirmCandidateObservationAsync(true);
        buttons.Children.Add(candidateObservationSource);
        buttons.Children.Add(candidateObservationTarget);
        candidateObservationPanel.Children.Add(buttons);
        panel.Children.Add(candidateObservationPanel);
        GroupMonitorChoice.SelectionChanged += (_, _) => HideCandidateObservation();
        timer.Tick += async (_, _) => await RefreshCandidateObservationAsync();
    }

    private async Task RefreshCandidateObservationAsync()
    {
        if (candidateObservationRefreshing) return;
        var current = host;
        if (current is null || GroupMonitorChoice.SelectedItem is not DisplayMonitorInfo monitor)
        {
            HideCandidateObservation();
            return;
        }
        candidateObservationRefreshing = true;
        var generation = Interlocked.Read(ref candidateObservationGeneration);
        try
        {
            var screen = MultiDeviceDisplayTopologyDraft.ScreenIdFor(monitor.Id);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var observation = await current.GetCandidateDisplayObservationAsync(screen, timeout.Token);
            if (generation != Interlocked.Read(ref candidateObservationGeneration) || !ReferenceEquals(host, current) ||
                GroupMonitorChoice.SelectedItem is not DisplayMonitorInfo selected || selected.Id != monitor.Id)
                return;
            if (observation is null) { HideCandidateObservation(); return; }
            candidateObservation = (current, screen, monitor.Id, generation, observation);
            candidateObservationText.Text = "请看共用显示器：现在显示的是哪台电脑？确认后才能继续切换。";
            candidateObservationSource.Content = DisplayDeviceName(observation.Command.Plan.SourceDevice);
            candidateObservationTarget.Content = DisplayDeviceName(observation.Command.TargetDevice);
            candidateObservationPanel.Visibility = Visibility.Visible;
        }
        catch (Exception)
        {
            if (ReferenceEquals(host, current)) HideCandidateObservation();
        }
        finally { candidateObservationRefreshing = false; }
    }

    private void HideCandidateObservation()
    {
        Interlocked.Increment(ref candidateObservationGeneration);
        candidateObservation = null;
        candidateObservationPanel.Visibility = Visibility.Collapsed;
    }

    private async Task ConfirmCandidateObservationAsync(bool target)
    {
        var observation = candidateObservation;
        if (observation is null) return;
        await WorkAsync(async () =>
        {
            var item = observation.Value;
            if (!ReferenceEquals(host, item.Runtime)) throw new InvalidOperationException("显示器连接已变化，请重新核对。");
            var selected = GroupMonitorChoice.SelectedItem as DisplayMonitorInfo;
            if (!DisplayModePolicy.ObservationSelectionMatches(selected?.Id, item.Monitor, Interlocked.Read(ref candidateObservationGeneration), item.Generation))
                throw new InvalidOperationException("显示器选择已变化，请重新核对。");
            var device = target ? item.Value.Command.TargetDevice : item.Value.Command.Plan.SourceDevice;
            await item.Runtime.ConfirmCandidateDisplayObservationAsync(item.Value.SessionId, item.Screen, item.Value.Command.Id, device, CancellationToken.None,
                () => Interlocked.Read(ref candidateObservationGeneration) == item.Generation && ReferenceEquals(Volatile.Read(ref host), item.Runtime));
            if (ReferenceEquals(host, item.Runtime)) HideCandidateObservation();
        });
    }
}
#endif
