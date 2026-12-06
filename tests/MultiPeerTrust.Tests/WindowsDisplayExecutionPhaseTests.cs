using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Collaboration;
using DesktopToolbox.DeskLink.Coordination;
using NianLink.Windows;

namespace MultiPeerTrust.Tests;

public sealed partial class VaultTests
{
    [Fact]
    public async Task SetupAndExecutionPhasesReuseSamePortsAndFileServicesOnLoopback()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var tokenText = await vault.AddConfirmedAsync("one", new string('1', 64));
        var bytes = Convert.FromBase64String(tokenText);
        var grant = Convert.ToHexString(SHA256.HashData(bytes));
        CryptographicOperations.ZeroMemory(bytes);
        var share = Path.Combine(folder.Path, "share"); Directory.CreateDirectory(share);
        await File.WriteAllTextAsync(Path.Combine(share, "visible.txt"), "synthetic share");
        await using var settings = await MultiPeerSettingsStore.OpenAsync(Path.Combine(folder.Path, "settings"), new WindowsCredentialProtector());
        await settings.SetAsync(grant, new MultiPeerFileSettings(Shares: [new("share", "share", share)], ClipboardEnabled: true));
        var root = Path.Combine(folder.Path, "runtime");
        var (controlPort, dataPort) = LoopbackPorts();
        DisplayOfferCandidate? offer = null;
        await using (var setupRuntime = MultiPeerRuntime.CreateForLoopbackDisplaySetupCandidate(vault, root, "host",
            _ => new StatefulKeyboard(), peer => offer = DisplayOfferCandidate.Create(vault, peer.Name), settings, controlPort, dataPort))
        {
            await setupRuntime.StartAsync(vault.GetTrustedDevices(), default);
            await using var setupClient = Client(controlPort, dataPort, setupRuntime.CertificateSha256!, tokenText);
            Assert.Equal("visible.txt", Assert.Single((await setupClient.ListSharedAsync("share")).Items).Name);
            var setup = await offer!.BeginWindowsSetupAsync("shared", true);
            Assert.Equal(setup, await setupClient.GetWindowsDisplaySetupAsync());
            await setupRuntime.StopAsync(default);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => offer.InspectAsync());
        }
        var config = new MultiScreenConfiguration("host", [new("one", grant)],
            [new("shared", false, [new("host", "host-screen", 15), new("one", "peer-screen", 17)]) { AutoSwitchEnabled = true }]);
        var epoch = Guid.NewGuid(); var keyboard = new StatefulKeyboard(); keyboard.ExternalFocus("one");
        var queue = GrantBoundDisplayCandidate.Create(vault, config, "shared", "one", epoch);
        var topology = MultiScreenTopology.Create("host", ["one"], config.Screens);
        var screens = new MultiScreenDisplayState(topology); screens.ConfirmVisible("shared", "one");
        var router = new GrantBoundScreenRouter(vault, config, _ => null, new Dictionary<string, GrantBoundDisplayCandidate> { ["one"] = queue });
        await using var execute = MultiPeerRuntime.CreateForLoopbackDisplayGraphCandidate(vault, root, "host", _ => keyboard,
            k => new CandidateDisplaySession(new MultiScreenDisplayCoordinator(topology, screens, k.GetStateAsync, router, TimeSpan.FromSeconds(3)), router),
            settings, controlPort, dataPort);
        await execute.StartAsync(vault.GetTrustedDevices(), default);
        Assert.Equal(controlPort, execute.ControlPort); Assert.Equal(dataPort, Assert.Single(execute.Devices).DataPort);
        await using var peer = Client(controlPort, dataPort, execute.CertificateSha256!, tokenText);
        Assert.Equal("visible.txt", Assert.Single((await peer.ListSharedAsync("share")).Items).Name);
        await peer.SetClipboardEnabledAsync(true);
        await peer.PublishClipboardAsync(new(Guid.NewGuid().ToString("N"), "one", DateTimeOffset.UtcNow, "synthetic"));
        Assert.Equal("synthetic", (await execute.GetClipboardAsync("one", default))?.Text);
        var switching = execute.SwitchKeyboardAsync("host", default);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        MultiPeerDisplayRequest? command = null;
        while (command is null)
        {
            command = (await peer.GetStatusAsync(timeout.Token, displayEpoch: epoch)).DisplayRequest;
            if (command is null) await Task.Delay(20, timeout.Token);
        }
        Assert.Equal((uint)17, command.ExpectedInput); Assert.Equal((uint)15, command.TargetInput);
        await peer.CompleteDisplayRequestAsync(command.Id, "acceptedUnverified", timeout.Token);
        Assert.Equal("acceptedUnverified", (await switching.WaitAsync(timeout.Token)).VideoStatus);
        Assert.Null(screens.VisibleDevice("shared"));
        Assert.Equal("host", await queue.ConfirmVisibleAsync(queue.SessionId, command.Id, "host", screens));
        await execute.StopAsync(default);
    }

    [Fact]
    public async Task ExecutionPhaseMustRejectGraphFromEarlierPairing()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var secret = await vault.AddConfirmedAsync("one", new string('1', 64));
        var bytes = Convert.FromBase64String(secret); var grant = Convert.ToHexString(SHA256.HashData(bytes));
        CryptographicOperations.ZeroMemory(bytes);
        var config = new MultiScreenConfiguration("host", [new("one", grant)],
            [new("shared", false, [new("host", "host-screen", 15), new("one", "peer-screen", 17)]) { AutoSwitchEnabled = true }]);
        var oldEndpoint = GrantBoundDisplayCandidate.Create(vault, config, "shared", "one", Guid.NewGuid());
        var topology = MultiScreenTopology.Create("host", ["one"], config.Screens);
        var screens = new MultiScreenDisplayState(topology); screens.ConfirmVisible("shared", "one");
        var router = new GrantBoundScreenRouter(vault, config, _ => null,
            new Dictionary<string, GrantBoundDisplayCandidate> { ["one"] = oldEndpoint });
        await vault.RevokeAsync("one");
        await vault.AddConfirmedAsync("one", new string('2', 64));
        await using var runtime = MultiPeerRuntime.CreateForLoopbackDisplayGraphCandidate(vault, Path.Combine(folder.Path, "runtime"), "host", _ => new StatefulKeyboard(),
            k => new CandidateDisplaySession(new MultiScreenDisplayCoordinator(topology, screens, k.GetStateAsync, router, TimeSpan.FromSeconds(3)), router));
        await Assert.ThrowsAnyAsync<Exception>(() => runtime.StartAsync(vault.GetTrustedDevices(), default));
        Assert.Empty(runtime.Devices);
        Assert.True(await oldEndpoint.TryRetireAsync(oldEndpoint.SessionId));
    }

    [Fact]
    public async Task ExecutionPhaseMustRejectGraphBoundToAnotherHost()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var secret = await vault.AddConfirmedAsync("one", new string('1', 64));
        var bytes = Convert.FromBase64String(secret); var grant = Convert.ToHexString(SHA256.HashData(bytes));
        CryptographicOperations.ZeroMemory(bytes);
        var config = new MultiScreenConfiguration("other-host", [new("one", grant)],
            [new("shared", false, [new("other-host", "host-screen", 15), new("one", "peer-screen", 17)]) { AutoSwitchEnabled = true }]);
        var endpoint = GrantBoundDisplayCandidate.Create(vault, config, "shared", "one", Guid.NewGuid());
        var topology = MultiScreenTopology.Create("other-host", ["one"], config.Screens);
        var screens = new MultiScreenDisplayState(topology); screens.ConfirmVisible("shared", "one");
        var router = new GrantBoundScreenRouter(vault, config, _ => null,
            new Dictionary<string, GrantBoundDisplayCandidate> { ["one"] = endpoint });
        await using var runtime = MultiPeerRuntime.CreateForLoopbackDisplayGraphCandidate(vault, Path.Combine(folder.Path, "runtime"), "host", _ => new StatefulKeyboard(),
            k => new CandidateDisplaySession(new MultiScreenDisplayCoordinator(topology, screens, k.GetStateAsync, router, TimeSpan.FromSeconds(3)), router));
        await Assert.ThrowsAnyAsync<Exception>(() => runtime.StartAsync(vault.GetTrustedDevices(), default));
        Assert.Empty(runtime.Devices);
        Assert.True(await endpoint.TryRetireAsync(endpoint.SessionId));
    }

    [Fact]
    public async Task ExecutionCandidateRejectsOverlappingAndOutOfRangePorts()
    {
        using var folder = new Fixture();
        await using var vault = await MultiDeviceCredentialVault.OpenAsync(folder.Path, new WindowsCredentialProtector());
        var root = Path.Combine(folder.Path, "runtime");
        Assert.Throws<ArgumentException>(() => MultiPeerRuntime.CreateForLoopbackDisplayGraphCandidate(vault, root, "host",
            _ => new StatefulKeyboard(), _ => throw new InvalidOperationException(), null, 30000, 30000));
        Assert.Throws<ArgumentException>(() => MultiPeerRuntime.CreateForLoopbackDisplayGraphCandidate(vault, root, "host",
            _ => new StatefulKeyboard(), _ => throw new InvalidOperationException(), null, 1234, 65533));
    }

    private static CollaborationClient Client(int control, int data, string fingerprint, string token) =>
        MultiPeerCollaborationClient.Open(new MultiPeerInvitation
        { Host = "127.0.0.1", Port = control, DataPort = data, HostName = "host", PeerName = "one", CertificateSha256 = fingerprint, Token = token }, true);

    private static (int Control, int Data) LoopbackPorts()
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var first = new TcpListener(IPAddress.Loopback, 0); var second = new TcpListener(IPAddress.Loopback, 0);
            try
            {
                first.Start(); second.Start();
                var control = ((IPEndPoint)first.LocalEndpoint).Port; var data = ((IPEndPoint)second.LocalEndpoint).Port;
                if (data <= 65532 && (control < data || control >= data + 4)) return (control, data);
            }
            finally { first.Stop(); second.Stop(); }
        }
        throw new IOException("Could not reserve separate loopback test ports.");
    }
}
