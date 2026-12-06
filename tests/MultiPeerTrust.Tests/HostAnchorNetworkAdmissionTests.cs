#if DISPLAY_LINK_CANDIDATE
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Reflection;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Collaboration;
using NianLink.Windows;

namespace MultiPeerTrust.Tests;

public sealed partial class VaultTests
{
    [Fact]
    public async Task LostApprovedNetworkBeforeAdmissionCannotDispatchScreenCommand()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedWithSlotAsync("one", new string('1', 64), "windows");
        await using var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        var keyboard = new MultiScreenTestKeyboard();
        await using var runtime = new MultiPeerRuntime(vault, Path.Combine(folder.Path, "runtime"), "host", IPAddress.Loopback, 0, 0, _ => keyboard, settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false,
            [new("host", "host-monitor", 17), new("one", null, 15)])], default);
        var layout = (await runtime.GetScreenTopologyAsync(default))!;
        MultiScopeTestAnchor? anchor = null;
        await runtime.InstallHostConfirmedAnchorAsync(layout, "shared", ["one"], _ => 0, true,
            (_, admission, mappings) => anchor = new MultiScopeTestAnchor(admission, mappings) { PauseBeforeAdmission = true }, default);
        var switching = runtime.SwitchKeyboardAsync("one", default);
        // Replace only this isolated loopback runtime's binding, after the earlier
        // checks, with an unavailable synthetic binding. No network is changed.
        var bindingField = typeof(MultiPeerRuntime).GetField("lanBinding", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var address = IPAddress.Parse("192.168.73.5");
        var binding = VerifiedLanBinding.FromSnapshots(address, true,
            [new("test", "test", NetworkInterfaceType.Ethernet, OperationalStatus.Up, [address], "test-id")]);
        try
        {
            await anchor!.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            bindingField.SetValue(runtime, binding);
            anchor.Resume.TrySetResult();
            Assert.True((await switching).InputTransferred);
            Assert.Empty(anchor.Targets);
        }
        finally { bindingField.SetValue(runtime, null); anchor!.Resume.TrySetResult(); await switching; }
    }

    [Fact]
    public async Task RevokingFirstPeerDoesNotPreventRemainingPeerReturningToHost()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedWithSlotAsync("one", new string('1', 64), "windows");
        await vault.AddConfirmedWithSlotAsync("two", new string('2', 64), "mac");
        await using var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        var keyboard = new MultiScreenTestKeyboard();
        await using var runtime = new MultiPeerRuntime(vault, Path.Combine(folder.Path, "runtime"), "host", IPAddress.Loopback, 0, 0, _ => keyboard, settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false,
            [new("host", "host-monitor", 17), new("one", null, 15), new("two", null, 18)])], default);
        var layout = (await runtime.GetScreenTopologyAsync(default))!;
        MultiScopeTestAnchor? anchor = null;
        await runtime.InstallHostConfirmedAnchorAsync(layout, "shared", ["one", "two"], _ => 0, true,
            (_, admission, mappings) => anchor = new MultiScopeTestAnchor(admission, mappings), default);
        Assert.True((await runtime.SwitchKeyboardAsync("two", default)).InputTransferred);
        await vault.RevokeAsync("one");
        Assert.True((await runtime.SwitchKeyboardAsync("host", default)).InputTransferred);
        Assert.Equal(new[] { "two", "host" }, anchor!.Targets);
    }
}
#endif
