using System.Net;
using DesktopToolbox.DeskLink;

namespace DeskLink.Tests;

public sealed class DiscoveryCandidateGraceTests
{
    [Fact]
    public void NearBoundaryCandidateStaysSelectableOnlyUntilItsOwnExpiry()
    {
        var now = new DateTimeOffset(2026, 11, 17, 12, 0, 0, TimeSpan.Zero);
        var start = now;
        var host = IPAddress.Parse("192.168.88.10");
        var peer = IPAddress.Parse("192.168.88.11");
        var mask = IPAddress.Parse("255.255.255.0");
        var scan = new DiscoveryScanState(new DiscoverySubnet(host, mask), 7, TimeSpan.FromSeconds(30), () => now, preserveLiveCandidates: true);
        now = start.AddSeconds(29);
        Assert.True(DiscoveryQuery.TryParse(scan.CreateQuery(), now, out var query));
        var offer = new PeerIdentityOffer { Name = "peer", Platform = "windows", KeyboardFingerprint = new string('A', 64),
            Nonce = Guid.NewGuid().ToString("N"), ExpiresAtUtc = start.AddMinutes(2) };
        var expires = now.AddSeconds(10);
        var announcement = DiscoveryAnnouncement.Encode(offer, query!.ScanNonce, now, expires);
        Assert.True(scan.Observe(announcement, new IPEndPoint(peer, DiscoveryProtocol.Port), host, 7));
        now = start.AddSeconds(31);
        Assert.Single(scan.GetCandidates());
        Assert.True(scan.Remaining() > TimeSpan.Zero);
        now = expires;
        Assert.Empty(scan.GetCandidates());
        Assert.Equal(TimeSpan.Zero, scan.Remaining());
    }

    [Fact]
    public void GraceDoesNotResurrectAnExpiredCandidateOrStopClockRollbackProtection()
    {
        var now = new DateTimeOffset(2026, 11, 17, 12, 0, 0, TimeSpan.Zero);
        var host = IPAddress.Parse("192.168.88.10");
        var scan = new DiscoveryScanState(new DiscoverySubnet(host, IPAddress.Parse("255.255.255.0")), 7,
            TimeSpan.FromSeconds(30), () => now, preserveLiveCandidates: true);
        _ = scan.CreateQuery();
        now = now.AddSeconds(-1);
        Assert.Throws<InvalidOperationException>(() => scan.CreateQuery());
        Assert.Empty(scan.GetCandidates());
    }

    [Fact]
    public void RepeatedFreshCandidatesCannotExtendARoundBeyondItsBound()
    {
        var start = new DateTimeOffset(2026, 11, 17, 12, 0, 0, TimeSpan.Zero);
        var now = start;
        var host = IPAddress.Parse("192.168.88.10");
        var peer = IPAddress.Parse("192.168.88.11");
        var scan = new DiscoveryScanState(new DiscoverySubnet(host, IPAddress.Parse("255.255.255.0")), 7,
            TimeSpan.FromSeconds(30), () => now, preserveLiveCandidates: true);
        now = start.AddSeconds(29);
        Assert.True(DiscoveryQuery.TryParse(scan.CreateQuery(), now, out var first));
        PeerIdentityOffer Offer() => new() { Name = "peer", Platform = "windows", KeyboardFingerprint = new string('A', 64),
            Nonce = Guid.NewGuid().ToString("N"), ExpiresAtUtc = start.AddMinutes(2) };
        Assert.True(scan.Observe(DiscoveryAnnouncement.Encode(Offer(), first!.ScanNonce, now, start.AddSeconds(59)),
            new IPEndPoint(peer, DiscoveryProtocol.Port), host, 7));
        now = start.AddSeconds(58);
        Assert.True(DiscoveryQuery.TryParse(scan.CreateQuery(), now, out var last));
        Assert.Equal(start.AddSeconds(60), last!.ExpiresAtUtc);
        Assert.True(scan.Observe(DiscoveryAnnouncement.Encode(Offer(), last.ScanNonce, now, start.AddSeconds(60)),
            new IPEndPoint(peer, DiscoveryProtocol.Port), host, 7));
        now = start.AddSeconds(60);
        Assert.Equal(TimeSpan.Zero, scan.Remaining());
        Assert.Empty(scan.GetCandidates());
    }

    [Fact]
    public void ExpiredAnnouncementRequiresNewScanNonceToRediscoverSameResponder()
    {
        var now = new DateTimeOffset(2026, 11, 17, 12, 0, 0, TimeSpan.Zero);
        var host = IPAddress.Parse("192.168.88.10");
        var peer = IPAddress.Parse("192.168.88.11");
        var mask = IPAddress.Parse("255.255.255.0");
        var offer = new PeerIdentityOffer { Name = "peer", Platform = "windows", KeyboardFingerprint = new string('A', 64),
            Nonce = Guid.NewGuid().ToString("N"), ExpiresAtUtc = now.AddMinutes(2) };
        var responder = new DiscoveryResponderState(offer, DiscoveryUdpSocket.Group, 9, new DiscoverySubnet(peer, mask), () => now);
        var scan = new DiscoveryScanState(new DiscoverySubnet(host, mask), 7, TimeSpan.FromSeconds(30), () => now, preserveLiveCandidates: true);
        var query = scan.CreateQuery();
        var reply = responder.Reply(query, new IPEndPoint(host, 52000), DiscoveryUdpSocket.Group, 9);
        Assert.NotNull(reply);
        Assert.True(scan.Observe(reply, new IPEndPoint(peer, DiscoveryProtocol.Port), host, 7));
        Assert.Single(scan.GetCandidates());
        now = now.AddSeconds(11);
        Assert.Empty(scan.GetCandidates());
        Assert.Null(responder.Reply(scan.CreateQuery(), new IPEndPoint(host, 52000), DiscoveryUdpSocket.Group, 9));
        var next = new DiscoveryScanState(new DiscoverySubnet(host, mask), 7, TimeSpan.FromSeconds(30), () => now, preserveLiveCandidates: true);
        var nextReply = responder.Reply(next.CreateQuery(), new IPEndPoint(host, 52000), DiscoveryUdpSocket.Group, 9);
        Assert.NotNull(nextReply);
        Assert.True(next.Observe(nextReply, new IPEndPoint(peer, DiscoveryProtocol.Port), host, 7));
        Assert.Single(next.GetCandidates());
    }
}
