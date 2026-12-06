using System.IO;

namespace MultiDevice.Windows.Tests;

public sealed class DisplayStopRecoveryWiringTests
{
    [Fact]
    public void StoppedDisconnectedHostKeepsIndependentRecoveryOnDevicesPage()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "src", "NianLink.MultiDevice", "MainWindow.DisplaySetup.cs"))) root = root.Parent;
        Assert.NotNull(root);
        var setup = File.ReadAllText(Path.Combine(root.FullName, "src", "NianLink.MultiDevice", "MainWindow.DisplaySetup.cs"));
        var ui = File.ReadAllText(Path.Combine(root.FullName, "src", "NianLink.MultiDevice", "MainWindow.DisplayStopRecovery.cs"));
        Assert.Contains("HostDevicesCard.Child is not StackPanel", setup);
        Assert.Contains("InitializeCandidateDisplayStopRecovery(devicePanel)", setup);
        Assert.DoesNotContain("GroupMonitorChoice", ui);
        Assert.DoesNotContain("hasConnectedDisplayDevice", ui);
        Assert.Contains("GetCandidateDisplayStopObservationsAsync", ui);
        Assert.Contains("ConfirmCandidateDisplayObservationAsync", ui);
        Assert.Contains("StopHostCoreAsync", ui);
    }
}
