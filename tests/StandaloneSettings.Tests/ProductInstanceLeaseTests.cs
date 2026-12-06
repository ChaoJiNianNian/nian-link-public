using NianLink.MultiDevice;

public sealed class ProductInstanceLeaseTests
{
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
