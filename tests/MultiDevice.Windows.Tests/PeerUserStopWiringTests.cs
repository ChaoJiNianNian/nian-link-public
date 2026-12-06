using System.IO;
using NianLink.MultiDevice;

namespace MultiDevice.Windows.Tests;

public sealed class PeerUserStopWiringTests
{
    [Fact]
    public void ExplicitStopSuppressesAnAsYetUnusedAutomaticConnectionOpportunity()
    {
        var gate = new AutoPeerConnectionGate();
        // A manually started session does not consume the automatic opportunity.
        gate.StoppedByUser();
        Assert.False(gate.TryBegin(hasPairing: true, ready: true));
    }

    [Fact]
    public void BothUserStopEntrancesSuppressAutoReconnectBeforeStopping()
    {
        var ordinary = Section("MainWindow.xaml.cs", "private async void StopPeer_Click", "private async Task StopPeerInsideAsync");
        var mini = Section("MainWindow.PeerMini.cs", "public async Task StopAsync(CancellationToken token)", "public Task SetPreviewEnabledAsync");
        AssertBefore(ordinary, "autoPeerConnection.StoppedByUser()", "StopPeerInsideAsync()");
        AssertBefore(mini, "autoPeerConnection.StoppedByUser()", "StopPeerInsideAsync()");
    }

    [Fact]
    public void InternalCleanupDoesNotBecomeAUserStop()
    {
        var cleanup = Section("MainWindow.xaml.cs", "private async Task StopPeerInsideAsync", "private async void");
        Assert.DoesNotContain("StoppedByUser()", cleanup);
    }

    private static void AssertBefore(string source, string marker, string stop)
    {
        var markerIndex = source.IndexOf(marker, StringComparison.Ordinal);
        var stopIndex = source.IndexOf(stop, StringComparison.Ordinal);
        Assert.True(markerIndex >= 0 && stopIndex > markerIndex, "User stop must suppress automatic reconnect before cleanup starts.");
    }

    private static string Section(string file, string start, string end)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "NianLink.MultiDevice", file))) dir = dir.Parent;
        Assert.NotNull(dir);
        var text = File.ReadAllText(Path.Combine(dir.FullName, "src", "NianLink.MultiDevice", file));
        var first = text.IndexOf(start, StringComparison.Ordinal);
        Assert.True(first >= 0, $"Missing source section: {start}");
        var last = text.IndexOf(end, first + start.Length, StringComparison.Ordinal);
        Assert.True(last > first, $"Missing source section end: {end}");
        return text[first..last];
    }
}
