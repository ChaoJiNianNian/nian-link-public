#if DISPLAY_LINK_CANDIDATE
using System.IO;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Collaboration;
using NianLink.Windows;

namespace MultiPeerTrust.Tests;

public sealed partial class VaultTests
{
    [Fact]
    public async Task NewFocusWaitsForPendingScreenCommandBeforeDispatch()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedWithSlotAsync("one", new string('1', 64), "mac");
        await using var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        var keyboard = new StatefulKeyboard();
        await using var runtime = new MultiPeerRuntime(vault, Path.Combine(folder.Path, "runtime"), "host", System.Net.IPAddress.Loopback, 0, 0, _ => keyboard, settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false, [new("host", "host-monitor", 17), new("one", null, 15)])], default);
        var layout = (await runtime.GetScreenTopologyAsync(default))!;
        LiveAnchor? anchor = null;
        await runtime.InstallHostConfirmedAnchorAsync(layout, "shared", "one", () => 0, true,
            (_, admission, mapping) => anchor = new LiveAnchor(admission, mapping) { PauseAfterAdmission = true }, default);
        try
        {
            keyboard.ExternalFocus("one");
            await anchor!.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await WaitForFocusHandlerAsync(runtime);
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.RemoveHostConfirmedAnchorAsync(default));
            keyboard.ExternalFocus("host");
            await anchor.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(new[] { "one" }, anchor.Targets);
            anchor.Resume.TrySetResult();
            await WaitForFocusHandlerAsync(runtime);
            Assert.Equal(new[] { "one", "host" }, anchor.Targets);
            await runtime.RemoveHostConfirmedAnchorAsync(default);
        }
        finally { anchor!.Resume.TrySetResult(); if (anchor.Work is { } work) await work; }
    }
}
#endif
