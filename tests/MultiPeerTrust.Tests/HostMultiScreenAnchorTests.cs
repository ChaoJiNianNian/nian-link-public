#if DISPLAY_LINK_CANDIDATE
using System.IO;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Collaboration;
using DesktopToolbox.DeskLink.Coordination;
using NianLink.Windows;

namespace MultiPeerTrust.Tests;

public sealed partial class VaultTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StoppingOrRemovingActiveSharedScreenReturnsHostBeforeClosing(bool stop)
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedWithSlotAsync("one", new string('1', 64), "windows");
        await using var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        var keyboard = new MultiScreenTestKeyboard();
        await using var runtime = new MultiPeerRuntime(vault, Path.Combine(folder.Path, "runtime"), "host", System.Net.IPAddress.Loopback, 0, 0, _ => keyboard, settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false,
            [new("host", "host-monitor", 17), new("one", null, 15)])], default);
        var layout = (await runtime.GetScreenTopologyAsync(default))!;
        MultiScopeTestAnchor? anchor = null;
        await runtime.InstallHostConfirmedAnchorAsync(layout, "shared", ["one"], _ => 0, true,
            (_, admission, mappings) => anchor = new MultiScopeTestAnchor(admission, mappings), default);
        Assert.True((await runtime.SwitchKeyboardAsync("one", default)).InputTransferred);
        if (stop) await runtime.StopAsync(default);
        else await runtime.RemoveHostConfirmedAnchorAsync(default);
        Assert.Equal("host", (await keyboard.GetStateAsync(default)).ActiveComputer);
        Assert.Equal(new[] { "one", "host" }, anchor!.Targets);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HostFocusWithQueuedDisplayEventMustReturnScreenBeforeClosing(bool stop)
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedWithSlotAsync("one", new string('1', 64), "windows");
        await using var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        var keyboard = new MultiScreenTestKeyboard();
        await using var runtime = new MultiPeerRuntime(vault, Path.Combine(folder.Path, "runtime"), "host", System.Net.IPAddress.Loopback, 0, 0, _ => keyboard, settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false,
            [new("host", "host-monitor", 17), new("one", null, 15)])], default);
        var layout = (await runtime.GetScreenTopologyAsync(default))!;
        MultiScopeTestAnchor? anchor = null;
        await runtime.InstallHostConfirmedAnchorAsync(layout, "shared", ["one"], _ => 0, true,
            (_, admission, mappings) => anchor = new MultiScopeTestAnchor(admission, mappings), default);
        Assert.True((await runtime.SwitchKeyboardAsync("one", default)).InputTransferred);
        keyboard.SetFocus("host"); // Native focus changed before its display event is processed.
        if (stop) await runtime.StopAsync(default);
        else await runtime.RemoveHostConfirmedAnchorAsync(default);
        Assert.Equal(new[] { "one", "host" }, anchor!.Targets);
    }

    [Fact]
    public async Task StopSerializesDisplayCompletionBeforeDecidingWhetherToReturnHost()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedWithSlotAsync("one", new string('1', 64), "windows");
        await using var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        var keyboard = new MultiScreenTestKeyboard();
        await using var runtime = new MultiPeerRuntime(vault, Path.Combine(folder.Path, "runtime"), "host", System.Net.IPAddress.Loopback, 0, 0, _ => keyboard, settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false,
            [new("host", "host-monitor", 17), new("one", null, 15)])], default);
        var layout = (await runtime.GetScreenTopologyAsync(default))!;
        MultiScopeTestAnchor? anchor = null;
        await runtime.InstallHostConfirmedAnchorAsync(layout, "shared", ["one"], _ => 0, true,
            (_, admission, mappings) => anchor = new MultiScopeTestAnchor(admission, mappings) { PauseAfterRemoteDispatch = true }, default);
        try
        {
            keyboard.FireFocus("one");
            await anchor!.RemoteDispatched.Task.WaitAsync(TimeSpan.FromSeconds(3));
            keyboard.SetFocus("host");
            var stopping = runtime.StopAsync(default);
            await Task.WhenAny(stopping, Task.Delay(150));
            Assert.False(anchor.Closed);
            Assert.False(stopping.IsCompleted);
            anchor.FinishRemote.TrySetResult();
            await stopping.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(new[] { "one", "host" }, anchor.Targets);
        }
        finally { anchor!.FinishRemote.TrySetResult(); }
    }

    [Fact]
    public async Task ManualRecoveryDoesNotCloseOwnerWhileAnotherDisplayOperationFinishes()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedWithSlotAsync("one", new string('1', 64), "windows");
        await using var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        var keyboard = new MultiScreenTestKeyboard();
        await using var runtime = new MultiPeerRuntime(vault, Path.Combine(folder.Path, "runtime"), "host", System.Net.IPAddress.Loopback, 0, 0, _ => keyboard, settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false,
            [new("host", "host-monitor", 17), new("one", null, 15)])], default);
        var layout = (await runtime.GetScreenTopologyAsync(default))!;
        MultiScopeTestAnchor? anchor = null;
        await runtime.InstallHostConfirmedAnchorAsync(layout, "shared", ["one"], _ => 0, true,
            (_, admission, mappings) => anchor = new MultiScopeTestAnchor(admission, mappings), default);
        Assert.True((await runtime.SwitchKeyboardAsync("one", default)).InputTransferred);
        anchor!.RefuseNextHost = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.StopAsync(default));
        anchor.PauseAfterRemoteDispatch = true;
        try
        {
            keyboard.FireFocus("one");
            await anchor.RemoteDispatched.Task.WaitAsync(TimeSpan.FromSeconds(3));
            keyboard.SetFocus("host");
            var recovering = runtime.RecoverHostAnchorAfterManualCheckAsync(true);
            await Task.WhenAny(recovering, Task.Delay(150));
            Assert.False(anchor.Closed);
            Assert.False(recovering.IsCompleted);
            anchor.FinishRemote.TrySetResult();
            await Assert.ThrowsAsync<InvalidOperationException>(() => recovering);
            await runtime.RecoverHostAnchorAfterManualCheckAsync(true);
            Assert.True(anchor.Closed);
        }
        finally { anchor.FinishRemote.TrySetResult(); }
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("pending")]
    [InlineData("revoked")]
    [InlineData("refused-race")]
    public async Task FailedReturnDoesNotCloseOrBypassTheAnchor(string change)
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedWithSlotAsync("one", new string('1', 64), "windows");
        await using var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        var keyboard = new MultiScreenTestKeyboard();
        await using var runtime = new MultiPeerRuntime(vault, Path.Combine(folder.Path, "runtime"), "host", System.Net.IPAddress.Loopback, 0, 0, _ => keyboard, settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false,
            [new("host", "host-monitor", 17), new("one", null, 15)])], default);
        var layout = (await runtime.GetScreenTopologyAsync(default))!;
        MultiScopeTestAnchor? anchor = null;
        await runtime.InstallHostConfirmedAnchorAsync(layout, "shared", ["one"], _ => 0, true,
            (_, admission, mappings) => anchor = new MultiScopeTestAnchor(admission, mappings), default);
        Assert.True((await runtime.SwitchKeyboardAsync("one", default)).InputTransferred);
        if (change is "refused" or "refused-race") anchor!.RefuseNextHost = true;
        else if (change == "pending") anchor!.Pending = true;
        else await vault.RevokeAsync("one");
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.StopAsync(default));
        Assert.False(anchor!.Closed);
        Assert.Equal(new[] { "one" }, anchor.Targets);
        if (change == "refused-race")
        {
            var reads = 0;
            keyboard.BeforeGetState = () => { if (Interlocked.Increment(ref reads) == 2) keyboard.SetFocus("two"); };
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => runtime.StopAsync(default));
            keyboard.BeforeGetState = null;
            Assert.True(runtime.HostAnchorRecoveryRequired);
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.RecoverHostAnchorAfterManualCheckAsync(true));
            keyboard.SetFocus("host");
            await runtime.RecoverHostAnchorAfterManualCheckAsync(true);
            await runtime.StopAsync(default);
        }
        else if (change != "revoked")
        {
            anchor.Pending = false;
            await runtime.StopAsync(default);
            Assert.Equal(new[] { "one", "host" }, anchor.Targets);
        }
    }

    [Fact]
    public async Task RevokedFocusedPeerCannotBorrowAnotherPeersGrantForReturn()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedWithSlotAsync("one", new string('1', 64), "windows");
        await vault.AddConfirmedWithSlotAsync("two", new string('2', 64), "mac");
        await using var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        var keyboard = new MultiScreenTestKeyboard();
        await using var runtime = new MultiPeerRuntime(vault, Path.Combine(folder.Path, "runtime"), "host", System.Net.IPAddress.Loopback, 0, 0, _ => keyboard, settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false,
            [new("host", "host-monitor", 17), new("one", null, 15), new("two", null, 18)])], default);
        var layout = (await runtime.GetScreenTopologyAsync(default))!;
        MultiScopeTestAnchor? anchor = null;
        await runtime.InstallHostConfirmedAnchorAsync(layout, "shared", ["one", "two"], _ => 0, true,
            (_, admission, mappings) => anchor = new MultiScopeTestAnchor(admission, mappings), default);
        Assert.True((await runtime.SwitchKeyboardAsync("one", default)).InputTransferred);
        await vault.RevokeAsync("one");
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.StopAsync(default));
        Assert.Equal("one", (await keyboard.GetStateAsync(default)).ActiveComputer);
        Assert.Equal(new[] { "one" }, anchor!.Targets);
        Assert.False(anchor.Closed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovingSharedAnchorDoesNotStealIndependentOrNewFocus(bool changesDuringReturn)
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedWithSlotAsync("one", new string('1', 64), "windows");
        await vault.AddConfirmedWithSlotAsync("two", new string('2', 64), "mac");
        await using var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        var keyboard = new MultiScreenTestKeyboard();
        await using var runtime = new MultiPeerRuntime(vault, Path.Combine(folder.Path, "runtime"), "host", System.Net.IPAddress.Loopback, 0, 0, _ => keyboard, settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false,
            [new("host", "host-monitor", 17), new("one", null, 15)])], default);
        var layout = (await runtime.GetScreenTopologyAsync(default))!;
        MultiScopeTestAnchor? anchor = null;
        await runtime.InstallHostConfirmedAnchorAsync(layout, "shared", ["one"], _ => 0, true,
            (_, admission, mappings) => anchor = new MultiScopeTestAnchor(admission, mappings), default);
        Assert.True((await runtime.SwitchKeyboardAsync(changesDuringReturn ? "one" : "two", default)).InputTransferred);
        if (changesDuringReturn)
        {
            var reads = 0;
            keyboard.BeforeGetState = () => { if (Interlocked.Increment(ref reads) == 2) keyboard.SetFocus("two"); };
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => runtime.RemoveHostConfirmedAnchorAsync(default));
            keyboard.BeforeGetState = null;
        }
        else await runtime.RemoveHostConfirmedAnchorAsync(default);
        Assert.Equal("two", (await keyboard.GetStateAsync(default)).ActiveComputer);
        Assert.DoesNotContain("host", anchor!.Targets);
    }

    [Fact]
    public async Task RevocationBeforeReturnAdmissionAllowsManualRecoveryWithoutDispatch()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedWithSlotAsync("one", new string('1', 64), "windows");
        await using var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        var keyboard = new MultiScreenTestKeyboard();
        await using var runtime = new MultiPeerRuntime(vault, Path.Combine(folder.Path, "runtime"), "host", System.Net.IPAddress.Loopback, 0, 0, _ => keyboard, settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false,
            [new("host", "host-monitor", 17), new("one", null, 15)])], default);
        var layout = (await runtime.GetScreenTopologyAsync(default))!;
        MultiScopeTestAnchor? anchor = null;
        await runtime.InstallHostConfirmedAnchorAsync(layout, "shared", ["one"], _ => 0, true,
            (_, admission, mappings) => anchor = new MultiScopeTestAnchor(admission, mappings), default);
        Assert.True((await runtime.SwitchKeyboardAsync("one", default)).InputTransferred);
        anchor!.BeforeHostAdmission = async () => await vault.RevokeAsync("one");
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.StopAsync(default));
        Assert.Equal("host", (await keyboard.GetStateAsync(default)).ActiveComputer);
        Assert.Equal(new[] { "one" }, anchor.Targets);
        Assert.True(runtime.HostAnchorRecoveryRequired);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.RecoverHostAnchorAfterManualCheckAsync(false));
        await runtime.RecoverHostAnchorAfterManualCheckAsync(true);
        Assert.True(anchor.Closed);
        await runtime.StopAsync(default);
        Assert.Equal(new[] { "one" }, anchor.Targets);
    }

    [Fact]
    public async Task WindowsAndMacOnOneScreenFollowKeyboardWhileIndependentPeerDoesNotChangeScreen()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedWithSlotAsync("one", new string('1', 64), "windows");
        await vault.AddConfirmedWithSlotAsync("two", new string('2', 64), "mac");
        await vault.AddConfirmedWithSlotAsync("three", new string('3', 64), "windows");
        await using var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        var keyboard = new MultiScreenTestKeyboard();
        await using var runtime = new MultiPeerRuntime(vault, Path.Combine(folder.Path, "runtime"), "host", System.Net.IPAddress.Loopback, 0, 0, _ => keyboard, settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false,
            [new("host", "host-monitor", 17), new("one", null, 15), new("two", null, 18)])], default);
        var layout = (await runtime.GetScreenTopologyAsync(default))!;
        MultiScopeTestAnchor? anchor = null;
        await runtime.InstallHostConfirmedAnchorAsync(layout, "shared", ["one", "two"], _ => 0, true,
            (_, admission, mappings) => anchor = new MultiScopeTestAnchor(admission, mappings), default);
        Assert.Equal(new[] { ("one", 15u), ("two", 18u) }, anchor!.Mappings.Select(mapping => (mapping.Peer, mapping.PeerInput)));
        var untargetedWrites = 0;
        Assert.False(anchor.Admission.TryAdmit(() => untargetedWrites++));
        Assert.Equal(0, untargetedWrites);

        Assert.True((await runtime.SwitchKeyboardAsync("one", default)).InputTransferred);
        Assert.True((await runtime.SwitchKeyboardAsync("two", default)).InputTransferred);
        Assert.True((await runtime.SwitchKeyboardAsync("three", default)).InputTransferred);
        Assert.True((await runtime.SwitchKeyboardAsync("host", default)).InputTransferred);
        Assert.Equal(new[] { "one", "two", "host" }, anchor.Targets);
    }

    [Fact]
    public async Task ChangingMacToIndependentScreenLeavesWindowsSharedScreenWorking()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedWithSlotAsync("one", new string('1', 64), "windows");
        await vault.AddConfirmedWithSlotAsync("two", new string('2', 64), "mac");
        await using var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        var keyboard = new MultiScreenTestKeyboard();
        await using var runtime = new MultiPeerRuntime(vault, Path.Combine(folder.Path, "runtime"), "host", System.Net.IPAddress.Loopback, 0, 0, _ => keyboard, settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false,
            [new("host", "host-monitor", 17), new("one", null, 15), new("two", null, 18)])], default);
        var layout = (await runtime.GetScreenTopologyAsync(default))!;
        long macModeRevision = 0;
        MultiScopeTestAnchor? anchor = null;
        await runtime.InstallHostConfirmedAnchorAsync(layout, "shared", ["one", "two"],
            peer => peer == "two" ? Interlocked.Read(ref macModeRevision) : 0, true,
            (_, admission, mappings) => anchor = new MultiScopeTestAnchor(admission, mappings), default);

        Assert.True((await runtime.SwitchKeyboardAsync("one", default)).InputTransferred);
        Interlocked.Increment(ref macModeRevision); // Mac now has its own display.
        Assert.True((await runtime.SwitchKeyboardAsync("two", default)).InputTransferred);
        Assert.True((await runtime.SwitchKeyboardAsync("host", default)).InputTransferred);
        Assert.True((await runtime.SwitchKeyboardAsync("one", default)).InputTransferred);
        Assert.Equal(new[] { "one", "host", "one" }, anchor!.Targets);
    }

    [Fact]
    public async Task SavedSharedScreenCanAddThenRemoveAnotherConfirmedPeerWithoutChangingOtherInputs()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedWithSlotAsync("one", new string('1', 64), "windows");
        await vault.AddConfirmedWithSlotAsync("two", new string('2', 64), "mac");
        await using var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        var keyboard = new MultiScreenTestKeyboard();
        await using var runtime = new MultiPeerRuntime(vault, Path.Combine(folder.Path, "runtime"), "host", System.Net.IPAddress.Loopback, 0, 0, _ => keyboard, settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false,
            [new("host", "host-monitor", 17), new("one", null, 15)])], default);
        var original = Assert.Single((await runtime.GetScreenTopologyAsync(default))!.Screens);
        var withMac = original with { Attachments = [new("host", "host-monitor", 17), new("one", null, 15), new("two", null, 18)] };

        await runtime.UpdateDisabledScreenDraftAsync(original, withMac, default);
        var added = Assert.Single((await runtime.GetScreenTopologyAsync(default))!.Screens);
        Assert.Equal(18u, added.Attachments.Single(item => item.DeviceName == "two").Input);
        Assert.Equal(15u, added.Attachments.Single(item => item.DeviceName == "one").Input);
        var removed = added with { Attachments = added.Attachments.Where(item => item.DeviceName != "two").ToArray() };
        await runtime.UpdateDisabledScreenDraftAsync(added, removed, default);
        var saved = Assert.Single((await runtime.GetScreenTopologyAsync(default))!.Screens);
        Assert.Equal(new[] { "host", "one" }, saved.Attachments.Select(item => item.DeviceName));
        Assert.Equal(15u, saved.Attachments.Single(item => item.DeviceName == "one").Input);
    }

    [Fact]
    public async Task ScreenWiringCannotChangeUntilActiveAnchorIsSafelyRemoved()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedWithSlotAsync("one", new string('1', 64), "windows");
        await vault.AddConfirmedWithSlotAsync("two", new string('2', 64), "mac");
        await using var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        var keyboard = new MultiScreenTestKeyboard();
        await using var runtime = new MultiPeerRuntime(vault, Path.Combine(folder.Path, "runtime"), "host", System.Net.IPAddress.Loopback, 0, 0, _ => keyboard, settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false,
            [new("host", "host-monitor", 17), new("one", null, 15)])], default);
        var layout = (await runtime.GetScreenTopologyAsync(default))!;
        var original = Assert.Single(layout.Screens);
        LiveAnchor? anchor = null;
        await runtime.InstallHostConfirmedAnchorAsync(layout, "shared", "one", () => 0, true,
            (_, admission, mapping) => anchor = new LiveAnchor(admission, mapping), default);
        var withMac = original with { Attachments = [new("host", "host-monitor", 17), new("one", null, 15), new("two", null, 18)] };
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.UpdateDisabledScreenDraftAsync(original, withMac, default));
        Assert.True((await runtime.SwitchKeyboardAsync("one", default)).InputTransferred);
        Assert.Equal(new[] { "one" }, anchor!.Targets);
        await runtime.RemoveHostConfirmedAnchorAsync(default);
        await runtime.UpdateDisabledScreenDraftAsync(original, withMac, default);
        Assert.Equal(3, Assert.Single((await runtime.GetScreenTopologyAsync(default))!.Screens).Attachments.Count);
    }

    [Fact]
    public async Task RevokeOneSharedPeerDoesNotSendToItOrDisableAnotherPeer()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedWithSlotAsync("one", new string('1', 64), "windows");
        await vault.AddConfirmedWithSlotAsync("two", new string('2', 64), "mac");
        await using var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        var keyboard = new MultiScreenTestKeyboard();
        await using var runtime = new MultiPeerRuntime(vault, Path.Combine(folder.Path, "runtime"), "host", System.Net.IPAddress.Loopback, 0, 0, _ => keyboard, settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false,
            [new("host", "host-monitor", 17), new("one", null, 15), new("two", null, 18)])], default);
        var layout = (await runtime.GetScreenTopologyAsync(default))!;
        MultiScopeTestAnchor? anchor = null;
        await runtime.InstallHostConfirmedAnchorAsync(layout, "shared", ["one", "two"], _ => 0, true,
            (_, admission, mappings) => anchor = new MultiScopeTestAnchor(admission, mappings), default);
        await vault.RevokeAsync("two");
        Assert.True((await runtime.SwitchKeyboardAsync("one", default)).InputTransferred);
        Assert.True((await runtime.SwitchKeyboardAsync("two", default)).InputTransferred);
        Assert.True((await runtime.SwitchKeyboardAsync("host", default)).InputTransferred);
        Assert.Equal(new[] { "one", "host" }, anchor!.Targets);
    }

    [Fact]
    public async Task MissingOrMismatchedOwnerMappingsAreRejectedWithoutPoisoningSession()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedWithSlotAsync("one", new string('1', 64), "windows");
        await vault.AddConfirmedWithSlotAsync("two", new string('2', 64), "mac");
        await using var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        var keyboard = new MultiScreenTestKeyboard();
        await using var runtime = new MultiPeerRuntime(vault, Path.Combine(folder.Path, "runtime"), "host", System.Net.IPAddress.Loopback, 0, 0, _ => keyboard, settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false,
            [new("host", "host-monitor", 17), new("one", null, 15), new("two", null, 18)])], default);
        var layout = (await runtime.GetScreenTopologyAsync(default))!;
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.InstallHostConfirmedAnchorAsync(layout, "shared", ["one", "two"], _ => 0, true,
            (_, admission, mappings) => new MultiScopeTestAnchor(admission, [mappings[0]]), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.InstallHostConfirmedAnchorAsync(layout, "shared", ["one", "two"], _ => 0, true,
            (_, admission, mappings) => new MultiScopeTestAnchor(admission, [mappings[0], mappings[1] with { PeerInput = 19 }]), default));
        MultiScopeTestAnchor? valid = null;
        await runtime.InstallHostConfirmedAnchorAsync(layout, "shared", ["one", "two"], _ => 0, true,
            (_, admission, mappings) => valid = new MultiScopeTestAnchor(admission, mappings), default);
        Assert.True((await runtime.SwitchKeyboardAsync("two", default)).InputTransferred);
        Assert.Equal(new[] { "two" }, valid!.Targets);
    }

    [Fact]
    public async Task PreviouslySavedPeerIsNotReenabledWhenOnlyOnePeerIsConfirmedForSharedScreen()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedWithSlotAsync("one", new string('1', 64), "windows");
        await vault.AddConfirmedWithSlotAsync("two", new string('2', 64), "mac");
        await using var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        var keyboard = new MultiScreenTestKeyboard();
        await using var runtime = new MultiPeerRuntime(vault, Path.Combine(folder.Path, "runtime"), "host", System.Net.IPAddress.Loopback, 0, 0, _ => keyboard, settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false,
            [new("host", "host-monitor", 17), new("one", null, 15), new("two", null, 18)])], default);
        var layout = (await runtime.GetScreenTopologyAsync(default))!;
        MultiScopeTestAnchor? anchor = null;
        await runtime.InstallHostConfirmedAnchorAsync(layout, "shared", ["one"], _ => 0, true,
            (_, admission, mappings) => anchor = new MultiScopeTestAnchor(admission, mappings), default);
        Assert.Equal("one", Assert.Single(anchor!.Mappings).Peer);
        await vault.RevokeAsync("two"); // The saved but independent peer no longer has access.
        Assert.True((await runtime.SwitchKeyboardAsync("two", default)).InputTransferred);
        Assert.True((await runtime.SwitchKeyboardAsync("one", default)).InputTransferred);
        Assert.Equal(new[] { "one" }, anchor.Targets);
    }

    [Fact]
    public async Task RepairedSameNameDoesNotInheritOldScreenGrantAndOtherScreensSurvive()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedWithSlotAsync("one", new string('1', 64), "windows");
        await vault.AddConfirmedWithSlotAsync("two", new string('2', 64), "mac");
        var settingsPath = Path.Combine(folder.Path, "settings");
        await using var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(settingsPath, new WindowsCredentialProtector());
        var keyboard = new MultiScreenTestKeyboard();
        await using var runtime = new MultiPeerRuntime(vault, Path.Combine(folder.Path, "runtime"), "host", System.Net.IPAddress.Loopback, 0, 0, _ => keyboard, settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await runtime.CreateScreenTopologyIfAbsentAsync([
            new("shared", false, [new("host", "host-monitor", 17), new("one", null, 15), new("two", null, 18)]),
            new("mac-panel", true, [new("two", "mac-internal", null)])], default);
        var oldGrant = settings.GetScreenConfiguration()!.Peers.Single(item => item.DeviceName == "one").GrantKey;

        await vault.RevokeAsync("one");
        await vault.AddConfirmedWithSlotAsync("one", new string('9', 64), "windows");
        var safe = await runtime.GetScreenTopologyAsync(default);
        Assert.NotNull(safe);
        Assert.DoesNotContain("one", safe!.Peers);
        var shared = safe.Screens.Single(item => item.ScreenId == "shared");
        Assert.Equal(new[] { "host", "two" }, shared.Attachments.Select(item => item.DeviceName));
        Assert.Equal(18u, shared.Attachments.Single(item => item.DeviceName == "two").Input);
        var panel = safe.Screens.Single(item => item.ScreenId == "mac-panel");
        Assert.Equal("mac-internal", Assert.Single(panel.Attachments).LocalMonitorId);
        Assert.DoesNotContain(settings.GetScreenConfiguration()!.Peers, item => item.DeviceName == "one" || item.GrantKey == oldGrant);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.InstallHostConfirmedAnchorAsync(safe, "shared", ["one", "two"], _ => 0, true,
            (_, admission, mappings) => new MultiScopeTestAnchor(admission, mappings), default));
    }

    [Fact]
    public async Task RevokedPeerIsHiddenWhileOtherActivePeerContinuesUntilSafeCleanup()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedWithSlotAsync("one", new string('1', 64), "windows");
        await vault.AddConfirmedWithSlotAsync("two", new string('2', 64), "mac");
        await using var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        var keyboard = new MultiScreenTestKeyboard();
        await using var runtime = new MultiPeerRuntime(vault, Path.Combine(folder.Path, "runtime"), "host", System.Net.IPAddress.Loopback, 0, 0, _ => keyboard, settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false,
            [new("host", "host-monitor", 17), new("one", null, 15), new("two", null, 18)])], default);
        var layout = (await runtime.GetScreenTopologyAsync(default))!;
        MultiScopeTestAnchor? anchor = null;
        await runtime.InstallHostConfirmedAnchorAsync(layout, "shared", ["one", "two"], _ => 0, true,
            (_, admission, mappings) => anchor = new MultiScopeTestAnchor(admission, mappings), default);
        await vault.RevokeAsync("one");
        var safe = await runtime.GetScreenTopologyAsync(default);
        Assert.NotNull(safe);
        Assert.DoesNotContain("one", safe!.Peers);
        Assert.Contains(settings.GetScreenConfiguration()!.Peers, item => item.DeviceName == "one"); // Live owner still owns this snapshot.
        Assert.True((await runtime.SwitchKeyboardAsync("two", default)).InputTransferred);
        Assert.Equal(new[] { "two" }, anchor!.Targets);
        await runtime.RemoveHostConfirmedAnchorAsync(default);
        var expected = safe!.Screens.Single(screen => screen.ScreenId == "shared");
        var replacement = expected with { Attachments = expected.Attachments.Select(item => item.DeviceName == "two" ? item with { Input = 19 } : item).ToArray() };
        await runtime.UpdateDisabledScreenDraftAsync(expected, replacement, default);
        safe = await runtime.GetScreenTopologyAsync(default);
        Assert.NotNull(safe);
        Assert.DoesNotContain(settings.GetScreenConfiguration()!.Peers, item => item.DeviceName == "one");
        Assert.Contains(settings.GetScreenConfiguration()!.Peers, item => item.DeviceName == "two");
        Assert.Equal(19u, safe!.Screens.Single().Attachments.Single(item => item.DeviceName == "two").Input);
    }

    [Fact]
    public async Task SafeProjectionCanAppendAnotherScreenAfterOwnerStops()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedWithSlotAsync("one", new string('1', 64), "windows");
        await vault.AddConfirmedWithSlotAsync("two", new string('2', 64), "mac");
        await vault.AddConfirmedWithSlotAsync("three", new string('3', 64), "windows");
        await using var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        var keyboard = new MultiScreenTestKeyboard();
        await using var runtime = new MultiPeerRuntime(vault, Path.Combine(folder.Path, "runtime"), "host", System.Net.IPAddress.Loopback, 0, 0, _ => keyboard, settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false,
            [new("host", "host-monitor", 17), new("one", null, 15), new("two", null, 18)])], default);
        var initial = (await runtime.GetScreenTopologyAsync(default))!;
        await runtime.InstallHostConfirmedAnchorAsync(initial, "shared", ["one", "two"], _ => 0, true,
            (_, admission, mappings) => new MultiScopeTestAnchor(admission, mappings), default);
        await vault.RevokeAsync("one");
        var safe = (await runtime.GetScreenTopologyAsync(default))!;
        await runtime.RemoveHostConfirmedAnchorAsync(default);
        await runtime.AppendDisabledScreenDraftAsync(safe, new("second", false,
            [new("host", "second-monitor", 21), new("three", null, 22)]), default);
        var result = (await runtime.GetScreenTopologyAsync(default))!;
        Assert.DoesNotContain("one", result.Peers);
        Assert.Contains("two", result.Peers);
        Assert.Contains("three", result.Peers);
        Assert.Equal(2, result.Screens.Count);
    }

    [Fact]
    public async Task UncertainVaultWriteDoesNotEraseScreenBindings()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedWithSlotAsync("one", new string('1', 64), "windows");
        await vault.AddConfirmedWithSlotAsync("two", new string('2', 64), "mac");
        await using var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        var keyboard = new MultiScreenTestKeyboard();
        await using var runtime = new MultiPeerRuntime(vault, Path.Combine(folder.Path, "runtime"), "host", System.Net.IPAddress.Loopback, 0, 0, _ => keyboard, settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false,
            [new("host", "host-monitor", 17), new("one", null, 15), new("two", null, 18)])], default);
        var before = settings.GetScreenConfiguration()!;
        using (new FileStream(Path.Combine(folder.Path, "multi-device-trust.bin"), FileMode.Open, FileAccess.Read, FileShare.Read))
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => vault.RevokeAsync("one"));
        Assert.Throws<InvalidOperationException>(() => vault.GetTrustedDevices());
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.GetScreenTopologyAsync(default));
        var after = settings.GetScreenConfiguration()!;
        Assert.Equal(before.Peers, after.Peers);
        Assert.Equal(before.Screens.Single().Attachments, after.Screens.Single().Attachments);
        await runtime.StopAsync(default);
        await settings.DisposeAsync();
        await using var reopened = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        var onDisk = reopened.GetScreenConfiguration()!;
        Assert.Equal(before.Peers, onDisk.Peers);
        Assert.Equal(before.Screens.Single().Attachments, onDisk.Screens.Single().Attachments);
    }

    [Theory]
    [InlineData("mode")]
    [InlineData("grant")]
    public async Task PeerModeOrGrantChangeBeforeAdmissionCannotDispatchItsOldScreenCommand(string change)
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedWithSlotAsync("one", new string('1', 64), "windows");
        await vault.AddConfirmedWithSlotAsync("two", new string('2', 64), "mac");
        await using var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        var keyboard = new MultiScreenTestKeyboard();
        await using var runtime = new MultiPeerRuntime(vault, Path.Combine(folder.Path, "runtime"), "host", System.Net.IPAddress.Loopback, 0, 0, _ => keyboard, settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false,
            [new("host", "host-monitor", 17), new("one", null, 15), new("two", null, 18)])], default);
        var layout = (await runtime.GetScreenTopologyAsync(default))!;
        long oneRevision = 0;
        MultiScopeTestAnchor? anchor = null;
        await runtime.InstallHostConfirmedAnchorAsync(layout, "shared", ["one", "two"],
            peer => peer == "one" ? Interlocked.Read(ref oneRevision) : 0, true,
            (_, admission, mappings) => anchor = new MultiScopeTestAnchor(admission, mappings) { PauseBeforeAdmission = true }, default);
        var switching = runtime.SwitchKeyboardAsync("one", default);
        try
        {
            await anchor!.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (change == "mode") Interlocked.Increment(ref oneRevision); // one becomes independent, two remains shared.
            else await vault.RevokeAsync("one");
            anchor.Resume.TrySetResult();
            Assert.True((await switching).InputTransferred);
            Assert.Empty(anchor.Targets);
        }
        finally { anchor!.Resume.TrySetResult(); await switching; }
    }

    private sealed class MultiScopeTestAnchor(ICandidateAnchorAdmission admission, IReadOnlyList<CandidateAnchorMapping> mappings) : IConfiguredCandidateAnchor
    {
        internal readonly List<string> Targets = [];
        internal bool PauseBeforeAdmission;
        internal bool RefuseNextHost, Pending, Closed;
        internal bool PauseAfterRemoteDispatch;
        internal readonly TaskCompletionSource RemoteDispatched = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource FinishRemote = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Func<Task>? BeforeHostAdmission;
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ICandidateAnchorAdmission Admission => admission;
        public CandidateAnchorMapping Mapping => mappings[0];
        public IReadOnlyList<CandidateAnchorMapping> Mappings => mappings;
        public bool HasUnresolvedOperation => Pending;
        public void BeginClose() { Closed = true; }
        public Task<DisplaySwitchOutcome?> WaitForTerminalAsync(CancellationToken ct) => Task.FromResult<DisplaySwitchOutcome?>(null);
        public async Task<DisplaySwitchOutcome> ApplyAsync(string target, CancellationToken ct)
        {
            if (PauseBeforeAdmission) { Entered.TrySetResult(); await Resume.Task.WaitAsync(ct); }
            if (target == Mapping.Host && RefuseNextHost) { RefuseNextHost = false; return new("notAttempted", "not admitted"); }
            if (target == Mapping.Host && BeforeHostAdmission is not null) await BeforeHostAdmission();
            if (!admission.TryAdmit(target, () => Targets.Add(target))) return new DisplaySwitchOutcome("notAttempted");
            if (PauseAfterRemoteDispatch && target != Mapping.Host) { RemoteDispatched.TrySetResult(); await FinishRemote.Task.WaitAsync(ct); }
            return new DisplaySwitchOutcome("acceptedUnverified");
        }
    }

    private sealed class MultiScreenTestKeyboard : IMultiPeerKeyboard, IMultiPeerKeyboardFocusEvents
    {
        private readonly object sync = new();
        private string active = "host";
        private long revision = 1;
        internal Action? BeforeGetState;
        internal void SetFocus(string target) { lock (sync) { active = target; revision++; } }
        public event EventHandler<FocusChangedEvent>? FocusChanged;
        internal void FireFocus(string target)
        {
            long current;
            lock (sync) { active = target; current = ++revision; }
            FocusChanged?.Invoke(this, new(target, current));
        }
        public Task<DeskLinkState> StartAsync(CancellationToken ct) => GetStateAsync(ct);
        public Task<DeskLinkState> GetStateAsync(CancellationToken ct)
        {
            BeforeGetState?.Invoke();
            lock (sync) return Task.FromResult(new DeskLinkState { ProcessState = DeskLinkProcessState.Running,
                NativeControlAvailable = true, ActiveComputer = active, Revision = revision,
                ConnectedComputers = ["one", "two", "three"] });
        }
        public Task<DeskLinkSwitchResult> SwitchIfCurrentAsync(string target, string expected, long expectedRevision, CancellationToken ct)
        {
            lock (sync)
            {
                if (active != expected || revision != expectedRevision) return Task.FromResult(new DeskLinkSwitchResult { Error = "stale" });
                active = target; revision++;
                return Task.FromResult(new DeskLinkSwitchResult { Ok = true, InputTransferred = true, ActiveComputer = target });
            }
        }
        public Task<DeskLinkState> StopAsync(CancellationToken ct) => GetStateAsync(ct);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
#endif
