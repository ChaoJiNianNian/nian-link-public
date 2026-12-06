#if DISPLAY_LINK_CANDIDATE
using System.IO;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Collaboration;
using DesktopToolbox.DeskLink.Coordination;
using NianLink.Windows;

namespace MultiPeerTrust.Tests;

public sealed partial class VaultTests
{
    [Fact]
    public async Task HostConfirmedAnchorWorksForPairedMacWithoutWindowsDisplayHandshake()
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
            (_, admission, mapping) => anchor = new LiveAnchor(admission, mapping), default);
        Assert.Equal("mac", Assert.Single(runtime.Devices).Platform);
        Assert.Equal(new CandidateAnchorMapping("shared", "host", "one", "host-monitor", 17, 15), anchor!.Mapping);
        keyboard.ExternalFocus("one"); await WaitForFocusHandlerAsync(runtime);
        keyboard.ExternalFocus("host"); await WaitForFocusHandlerAsync(runtime);
        Assert.Equal(new[] { "one", "host" }, anchor.Targets);
        Assert.All(anchor.Outcomes, value => Assert.Equal("acceptedUnverified", value));
    }

    [Fact]
    public async Task PairedMacControlRequestsUseTheSameHostAnchorOverTls()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var grant = await vault.AddConfirmedWithSlotAsync("one", new string('1', 64), "mac");
        await using var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        var keyboard = new StatefulKeyboard();
        await using var runtime = new MultiPeerRuntime(vault, Path.Combine(folder.Path, "runtime"), "host", System.Net.IPAddress.Loopback, 0, 0, _ => keyboard, settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false, [new("host", "host-monitor", 17), new("one", null, 15)])], default);
        var layout = (await runtime.GetScreenTopologyAsync(default))!;
        LiveAnchor? anchor = null;
        await runtime.InstallHostConfirmedAnchorAsync(layout, "shared", "one", () => 0, true,
            (_, admission, mapping) => anchor = new LiveAnchor(admission, mapping), default);
        await using var client = new MultiPeerControlClient(new MultiPeerInvitation
        {
            Host = "127.0.0.1", Port = runtime.ControlPort, DataPort = runtime.Devices.Single().DataPort,
            HostName = "host", PeerName = "one", CertificateSha256 = runtime.CertificateSha256!, Token = grant.Token
        }, true);
        var toMac = await client.SwitchDetailedAsync("one");
        var toHost = await client.SwitchDetailedAsync("host");
        Assert.True(toMac.InputTransferred); Assert.True(toHost.InputTransferred);
        Assert.Equal("acceptedUnverified", toMac.VideoStatus); Assert.Equal("acceptedUnverified", toHost.VideoStatus);
        Assert.Equal(new[] { "one", "host" }, anchor!.Targets);
    }

    [Theory]
    [InlineData("unconfirmed")]
    [InlineData("configuration")]
    [InlineData("grant")]
    [InlineData("disconnected")]
    [InlineData("mode")]
    public async Task HostConfirmedAnchorRejectsInvalidConfirmationOrChangedSetup(string change)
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
        if (change == "configuration")
        {
            var saved = settings.GetScreenConfiguration()!;
            await settings.SetScreenConfigurationAsync(saved with { Screens = [saved.Screens[0] with { Attachments = [new("host", "host-monitor", 18), new("one", null, 15)] }] });
        }
        if (change == "grant") await vault.RevokeAsync("one");
        if (change == "disconnected") keyboard.TestDisconnected = true;
        var created = false;
        await Assert.ThrowsAnyAsync<Exception>(() => runtime.InstallHostConfirmedAnchorAsync(layout, "shared", "one", () => change == "mode" ? 1 : 0,
            change != "unconfirmed", (_, admission, mapping) => { created = true; return new LiveAnchor(admission, mapping); }, default));
        Assert.False(created);
    }

    [Theory]
    [InlineData("grant")]
    [InlineData("mode")]
    [InlineData("configuration")]
    public async Task HostConfirmedAnchorStopsDispatchWhenSetupChanges(string change)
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
        long revision = 0;
        LiveAnchor? anchor = null;
        await runtime.InstallHostConfirmedAnchorAsync(layout, "shared", "one", () => Interlocked.Read(ref revision), true,
            (_, admission, mapping) => anchor = new LiveAnchor(admission, mapping), default);
        if (change == "grant") await vault.RevokeAsync("one");
        if (change == "mode") Interlocked.Increment(ref revision);
        if (change == "configuration")
        {
            var saved = settings.GetScreenConfiguration()!;
            await settings.SetScreenConfigurationAsync(saved with { Screens = [saved.Screens[0] with { Attachments = [new("host", "host-monitor", 18), new("one", null, 15)] }] });
        }
        keyboard.ExternalFocus("one"); await WaitForFocusHandlerAsync(runtime);
        Assert.Empty(anchor!.Targets);
    }

    [Fact]
    public async Task DuplicateInstallationDoesNotDiscardRunningAnchor()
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
            (_, admission, mapping) => anchor = new LiveAnchor(admission, mapping), default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.InstallHostConfirmedAnchorAsync(layout, "shared", "one", () => 0, true,
            (_, admission, mapping) => new LiveAnchor(admission, mapping), default));
        keyboard.ExternalFocus("one"); await WaitForFocusHandlerAsync(runtime);
        Assert.Equal(new[] { "one" }, anchor!.Targets);
    }

    [Fact]
    public async Task KnownUndispatchedCommandDoesNotPermanentlyBlockLaterSwitch()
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
            (_, admission, mapping) => anchor = new LiveAnchor(admission, mapping) { RejectNextBeforeAdmission = true }, default);
        keyboard.ExternalFocus("one"); await WaitForFocusHandlerAsync(runtime);
        Assert.Empty(anchor!.Targets);
        Assert.NotNull(runtime.LastError);
        keyboard.ExternalFocus("host"); await WaitForFocusHandlerAsync(runtime);
        Assert.Equal(new[] { "host" }, anchor.Targets);
        Assert.Null(runtime.LastError);
        await runtime.StopAsync(default);
    }

    [Fact]
    public async Task IndependentScreenPeerDoesNotTriggerAnchorOrError()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedWithSlotAsync("one", new string('1', 64), "mac");
        await vault.AddConfirmedWithSlotAsync("two", new string('2', 64), "windows");
        await using var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        var keyboard = new StatefulKeyboard();
        await using var runtime = new MultiPeerRuntime(vault, Path.Combine(folder.Path, "runtime"), "host", System.Net.IPAddress.Loopback, 0, 0, _ => keyboard, settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false, [new("host", "host-monitor", 17), new("one", null, 15)])], default);
        var layout = (await runtime.GetScreenTopologyAsync(default))!;
        LiveAnchor? anchor = null;
        await runtime.InstallHostConfirmedAnchorAsync(layout, "shared", "one", () => 0, true,
            (_, admission, mapping) => anchor = new LiveAnchor(admission, mapping), default);
        keyboard.ExternalFocus("two"); await WaitForFocusHandlerAsync(runtime);
        Assert.Empty(anchor!.Targets);
        Assert.Null(runtime.LastError);
    }

    [Fact]
    public async Task StoppingAnchorAllowsIndependentScreenAndLaterReenableWithoutRestartingKeyboard()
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
        LiveAnchor? first = null;
        await runtime.InstallHostConfirmedAnchorAsync(layout, "shared", "one", () => 0, true,
            (_, admission, mapping) => first = new LiveAnchor(admission, mapping), default);
        await runtime.RemoveHostConfirmedAnchorAsync(default);
        keyboard.ExternalFocus("one"); await WaitForFocusHandlerAsync(runtime);
        Assert.Empty(first!.Targets);
        keyboard.ExternalFocus("host"); await WaitForFocusHandlerAsync(runtime);
        LiveAnchor? second = null;
        await runtime.InstallHostConfirmedAnchorAsync(layout, "shared", "one", () => 0, true,
            (_, admission, mapping) => second = new LiveAnchor(admission, mapping), default);
        keyboard.ExternalFocus("one"); await WaitForFocusHandlerAsync(runtime);
        Assert.Empty(first.Targets); Assert.Equal(new[] { "one" }, second!.Targets);
        Assert.Same(keyboard, CurrentKeyboard(runtime));
    }

    [Fact]
    public async Task PendingAnchorMustFinishBeforeReturningAndRemoving()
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
            keyboard.ExternalFocus("one"); await anchor!.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await WaitForFocusHandlerAsync(runtime);
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.RemoveHostConfirmedAnchorAsync(default));
            Assert.Equal(new[] { "one" }, anchor.Targets);
            anchor.Resume.TrySetResult(); await anchor.Work!.WaitAsync(TimeSpan.FromSeconds(3));
            await runtime.RemoveHostConfirmedAnchorAsync(default);
            keyboard.ExternalFocus("host"); await WaitForFocusHandlerAsync(runtime);
            Assert.Equal(new[] { "one", "host" }, anchor.Targets);
        }
        finally { anchor!.Resume.TrySetResult(); if (anchor.Work is { } work) await work; }
    }

    [Fact]
    public async Task StopWaitsForHostDisplayReturnAndKeepsOwnerWhileHelperRuns()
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
            (_, admission, mapping) => anchor = new LiveAnchor(admission, mapping), default);
        keyboard.ExternalFocus("one"); await WaitForFocusHandlerAsync(runtime);
        anchor!.PauseAfterAdmission = true;
        try
        {
            var stopping = runtime.StopAsync(default);
            await anchor.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Assert.ThrowsAsync<InvalidOperationException>(() => stopping);
            Assert.True(runtime.HostAnchorHasPendingOperation);
            Assert.Equal(new[] { "one", "host" }, anchor.Targets);
            anchor.Resume.TrySetResult(); await anchor.Work!.WaitAsync(TimeSpan.FromSeconds(3));
            await WaitUntilAsync(() => !runtime.HostAnchorHasPendingOperation, TimeSpan.FromSeconds(3));
            await runtime.StopAsync(default);
            Assert.Equal("host", (await keyboard.GetStateAsync(default)).ActiveComputer);
        }
        finally { anchor.Resume.TrySetResult(); if (anchor.Work is { } work) await work; }
    }

    [Fact]
    public async Task DisconnectedMacMayReturnDisplayToHostButCannotSwitchBackToMac()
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
            (_, admission, mapping) => anchor = new LiveAnchor(admission, mapping), default);
        keyboard.ExternalFocus("one"); await WaitForFocusHandlerAsync(runtime);
        keyboard.TestDisconnected = true;
        keyboard.ExternalFocus("host"); await WaitForFocusHandlerAsync(runtime);
        Assert.Equal(new[] { "one", "host" }, anchor!.Targets);
        keyboard.ExternalFocus("one"); await WaitForFocusHandlerAsync(runtime);
        Assert.Equal(new[] { "one", "host" }, anchor.Targets);
    }

    [Fact]
    public async Task ConfirmedManualRecoveryRemovesOnlyFinishedUnknownAnchor()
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
            (_, admission, mapping) => anchor = new LiveAnchor(admission, mapping) { FailAfterAdmission = true }, default);
        keyboard.ExternalFocus("one"); await WaitForFocusHandlerAsync(runtime);
        Assert.True(runtime.HostAnchorRecoveryRequired);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.RecoverHostAnchorAfterManualCheckAsync(false, default));
        Assert.True(runtime.HostAnchorRecoveryRequired);
        await runtime.RecoverHostAnchorAfterManualCheckAsync(true, default);
        Assert.False(runtime.HostAnchorRecoveryRequired);
        Assert.Null(runtime.HostAnchorError);
        keyboard.ExternalFocus("host"); await WaitForFocusHandlerAsync(runtime);
        Assert.Equal(new[] { "one" }, anchor!.Targets);
        Assert.Same(keyboard, CurrentKeyboard(runtime));
    }

    [Fact]
    public async Task ManualRecoveryCannotReleaseAStillRunningOperation()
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
            (_, admission, mapping) => anchor = new LiveAnchor(admission, mapping) { PauseAfterAdmission = true, FailAfterAdmission = true }, default);
        try
        {
            keyboard.ExternalFocus("one"); await anchor!.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await WaitForFocusHandlerAsync(runtime);
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.RecoverHostAnchorAfterManualCheckAsync(true, default));
            anchor.Resume.TrySetResult(); await anchor.Work!.WaitAsync(TimeSpan.FromSeconds(3));
            await WaitUntilAsync(() => runtime.HostAnchorRecoveryRequired, TimeSpan.FromSeconds(3));
            await runtime.RecoverHostAnchorAfterManualCheckAsync(true, default);
            Assert.False(runtime.HostAnchorRecoveryRequired);
        }
        finally { anchor!.Resume.TrySetResult(); if (anchor.Work is { } work) await work; }
    }

    [Fact]
    public async Task ConfirmedAnchorRecoveryAfterBlockedStopAllowsCleanRestart()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedWithSlotAsync("one", new string('1', 64), "mac");
        await using var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        await using var runtime = new MultiPeerRuntime(vault, Path.Combine(folder.Path, "runtime"), "host", System.Net.IPAddress.Loopback, 0, 0, _ => new StatefulKeyboard(), settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false, [new("host", "host-monitor", 17), new("one", null, 15)])], default);
        var layout = (await runtime.GetScreenTopologyAsync(default))!;
        await runtime.InstallHostConfirmedAnchorAsync(layout, "shared", "one", () => 0, true,
            (_, admission, mapping) => new LiveAnchor(admission, mapping) { FailAfterAdmission = true }, default);
        CurrentKeyboard(runtime).ExternalFocus("one"); await WaitForFocusHandlerAsync(runtime);
        Assert.True(runtime.HostAnchorRecoveryRequired);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.StopAsync(default));
        Assert.Equal(HostNetworkLossStatus.None, runtime.NetworkLossStatus); // Return was refused before teardown began.
        await runtime.RecoverHostAnchorAfterManualCheckAsync(true, default);
        await runtime.StopAsync(default);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        Assert.Single(runtime.Devices);
    }

    [Fact]
    public async Task PendingAnchorStopCanBeRetriedAfterAcceptedTerminalResult()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedWithSlotAsync("one", new string('1', 64), "mac");
        await using var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        await using var runtime = new MultiPeerRuntime(vault, Path.Combine(folder.Path, "runtime"), "host", System.Net.IPAddress.Loopback, 0, 0, _ => new StatefulKeyboard(), settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false, [new("host", "host-monitor", 17), new("one", null, 15)])], default);
        var layout = (await runtime.GetScreenTopologyAsync(default))!;
        LiveAnchor? anchor = null;
        await runtime.InstallHostConfirmedAnchorAsync(layout, "shared", "one", () => 0, true,
            (_, admission, mapping) => anchor = new LiveAnchor(admission, mapping) { PauseAfterAdmission = true }, default);
        try
        {
            CurrentKeyboard(runtime).ExternalFocus("one"); await anchor!.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await WaitForFocusHandlerAsync(runtime);
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.StopAsync(default));
            anchor.Resume.TrySetResult(); await anchor.Work!.WaitAsync(TimeSpan.FromSeconds(3));
            await WaitUntilAsync(() => !anchor.HasUnresolvedOperation, TimeSpan.FromSeconds(3));
            await runtime.StopAsync(default);
            await runtime.StartAsync(vault.GetTrustedDevices(), default);
            Assert.Single(runtime.Devices);
        }
        finally { anchor!.Resume.TrySetResult(); if (anchor.Work is { } work) await work; }
    }

    [Fact]
    public async Task ManualAnchorRecoveryDoesNotEraseNetworkLossCleanupStatus()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedWithSlotAsync("one", new string('1', 64), "mac");
        await using var settings = await MultiPeerSettingsStore.OpenDisplayCandidateAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        await using var runtime = new MultiPeerRuntime(vault, Path.Combine(folder.Path, "runtime"), "host", System.Net.IPAddress.Loopback, 0, 0, _ => new StatefulKeyboard(), settings);
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        await runtime.CreateScreenTopologyIfAbsentAsync([new("shared", false, [new("host", "host-monitor", 17), new("one", null, 15)])], default);
        var layout = (await runtime.GetScreenTopologyAsync(default))!;
        await runtime.InstallHostConfirmedAnchorAsync(layout, "shared", "one", () => 0, true,
            (_, admission, mapping) => new LiveAnchor(admission, mapping) { FailAfterAdmission = true }, default);
        CurrentKeyboard(runtime).ExternalFocus("one"); await WaitForFocusHandlerAsync(runtime);
        await runtime.CaptureNetworkLoss()();
        Assert.Equal(HostNetworkLossStatus.CleanupUnconfirmed, runtime.NetworkLossStatus);
        await runtime.RecoverHostAnchorAfterManualCheckAsync(true, default);
        Assert.Equal(HostNetworkLossStatus.CleanupUnconfirmed, runtime.NetworkLossStatus);
        await runtime.StopAsync(default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.StartAsync(vault.GetTrustedDevices(), default));
    }

    [Fact]
    public async Task LaterPreviewTeardownFailureCannotBeClearedByRemovingAnchor()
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
            keyboard.ExternalFocus("one"); await anchor!.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await WaitForFocusHandlerAsync(runtime);
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.StopAsync(default));
            anchor.Resume.TrySetResult(); await anchor.Work!.WaitAsync(TimeSpan.FromSeconds(3));
            keyboard.ExternalFocus("host"); await WaitForFocusHandlerAsync(runtime);
            var manager = (MultiPeerPreviewManager)typeof(MultiPeerRuntime).GetField("previewManager", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(runtime)!;
            var preview = await manager.BeginAsync("host", "one");
            Assert.True(preview.HasSession);
            keyboard.FailTarget = "host";
            await Assert.ThrowsAnyAsync<Exception>(() => runtime.StopAsync(default));
            await runtime.CaptureNetworkLoss()(); // Teardown really starts and fails while preview owns input.
            Assert.Equal(HostNetworkLossStatus.CleanupUnconfirmed, runtime.NetworkLossStatus);
            keyboard.FailTarget = null;
            keyboard.ExternalFocus("host"); await WaitForFocusHandlerAsync(runtime);
            await runtime.RemoveHostConfirmedAnchorAsync(default);
            Assert.Equal(HostNetworkLossStatus.CleanupUnconfirmed, runtime.NetworkLossStatus);
        }
        finally
        {
            anchor!.Resume.TrySetResult(); if (anchor.Work is { } work) await work;
            keyboard.FailTarget = null;
        }
    }

    [Fact]
    public async Task FocusSocketErrorIsReportedWithoutEscapingAsyncEvent()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        await vault.AddConfirmedWithSlotAsync("one", new string('1', 64), "mac");
        await using var runtime = new MultiPeerRuntime(vault, Path.Combine(folder.Path, "runtime"), "host", System.Net.IPAddress.Loopback, 0, 0, _ => new StatefulKeyboard());
        await runtime.StartAsync(vault.GetTrustedDevices(), default);
        var keyboard = CurrentKeyboard(runtime);
        var captured = new CapturingContext();
        var previous = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(captured);
            keyboard.NextStateError = new System.Net.Sockets.SocketException();
            keyboard.ExternalFocus("one");
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        await WaitUntilAsync(() => captured.Escaped is not null || runtime.LastError is not null, TimeSpan.FromSeconds(3));
        Assert.Null(captured.Escaped);
        Assert.Contains("键鼠状态", runtime.LastError);
    }

    private sealed class CapturingContext : SynchronizationContext
    {
        private Exception? escaped;
        internal Exception? Escaped => Volatile.Read(ref escaped);
        public override void Post(SendOrPostCallback d, object? state) =>
            ThreadPool.QueueUserWorkItem(_ => { try { d(state); } catch (Exception error) { Volatile.Write(ref escaped, error); } });
    }
}
#endif
