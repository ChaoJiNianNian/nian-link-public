using DesktopToolbox.DeskLink;

namespace DesktopToolbox.Mac.Tests;

public sealed partial class MacCollaborationIntegrationTests
{
    [Fact]
    public async Task RemovingPairedHostRequiresStoppingAndClearsLocalPairing()
    {
        await using var harness = await BoundaryHarness.OpenAsync();
        var reviewed = Assert.IsType<MultiPeerInvitation>(await harness.Owner.GetPairingForRemovalAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Owner.RemovePairingAsync(reviewed));
        await harness.Owner.StopAsync();
        Assert.True(await harness.Owner.RemovePairingAsync(reviewed));
        Assert.Null(await harness.Owner.GetPairingForRemovalAsync());
        Assert.False(await harness.Owner.RemovePairingAsync(reviewed));
    }
}
