using NianLink.MultiDevice;

public sealed class ProductInstanceLeaseTests
{
    [Fact]
    public void OnlyTheRequestedRoleReceivesTheRestoreSignal()
    {
        if (!OperatingSystem.IsWindows()) return;
        var prefix = "Local\\NianLinkProductQa-" + Guid.NewGuid().ToString("N");
        using var host = new AutoResetEvent(false);
        using var peer = new AutoResetEvent(false);
        Assert.False(ProductActivation.Request(prefix, AutomaticPackageRole.Host));
        using var hostUi = new ProductActivation(prefix, AutomaticPackageRole.Host, () => host.Set());
        using var peerUi = new ProductActivation(prefix, AutomaticPackageRole.Peer, () => peer.Set());
        Assert.True(ProductActivation.Request(prefix, AutomaticPackageRole.Peer));
        Assert.True(peer.WaitOne(TimeSpan.FromSeconds(5)));
        Assert.False(host.WaitOne(0));
        Assert.True(ProductActivation.Request(prefix, AutomaticPackageRole.Host));
        Assert.True(host.WaitOne(TimeSpan.FromSeconds(5)));
        Assert.False(peer.WaitOne(0));
    }

    [Fact]
    public void SameRoleIsExclusiveAndDifferentRolesAreIndependent()
    {
        var prefix = "Local\\NianLinkProductQa-" + Guid.NewGuid().ToString("N");
        Assert.True(ProductInstanceLease.TryAcquire(prefix, AutomaticPackageRole.Host, out var host));
        using (host!)
        {
            Assert.False(ProductInstanceLease.TryAcquire(prefix, AutomaticPackageRole.Host, out _));
            Assert.True(ProductInstanceLease.TryAcquire(prefix, AutomaticPackageRole.Peer, out var peer));
            peer!.Dispose();
        }
        Assert.True(ProductInstanceLease.TryAcquire(prefix, AutomaticPackageRole.Host, out var reopened));
        reopened!.Dispose();
        Assert.False(ProductInstanceLease.TryAcquire(prefix, AutomaticPackageRole.Unknown, out _));
    }
}
