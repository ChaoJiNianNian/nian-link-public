#if PEER_LOCAL_REVOCATION_RESEARCH
using DesktopToolbox.DeskLink;
using System.Security.Cryptography;

namespace DeskLink.Tests;

public sealed class PeerRevocationHistoryTests
{
    [Fact]
    public void HistoryRejectsCorruptionCollisionsAndCapacityOverflow()
    {
        PeerInvitationStore.LocalRevocationRecord Record() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
            Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), null);
        var first = Record(); var second = Record();
        var encoded = PeerInvitationStore.EncodeLocalRevocationHistoryForResearch([first, second]);
        Assert.Equal(new[] { first, second }, PeerInvitationStore.DecodeLocalRevocationHistoryForResearch(encoded));
        Assert.Throws<InvalidDataException>(() => PeerInvitationStore.DecodeLocalRevocationHistoryForResearch(encoded[..^1]));
        var damaged = encoded.ToArray(); damaged[0] ^= 1;
        Assert.Throws<InvalidDataException>(() => PeerInvitationStore.DecodeLocalRevocationHistoryForResearch(damaged));
        Assert.Throws<InvalidDataException>(() => PeerInvitationStore.EncodeLocalRevocationHistoryForResearch([first, second with { TokenHash = first.TokenHash }]));
        Assert.Throws<InvalidDataException>(() => PeerInvitationStore.EncodeLocalRevocationHistoryForResearch([first, second with { StageId = first.StageId }]));
        Assert.Throws<InvalidDataException>(() => PeerInvitationStore.EncodeLocalRevocationHistoryForResearch([first, second with { TransactionId = first.TransactionId }]));
        Assert.Throws<InvalidDataException>(() => PeerInvitationStore.EncodeLocalRevocationHistoryForResearch([first, second with { SessionId = first.SessionId }]));
        Assert.Throws<InvalidDataException>(() => PeerInvitationStore.EncodeLocalRevocationHistoryForResearch([first, second with { OfferNonce = first.OfferNonce }]));
        Assert.Throws<InvalidDataException>(() => PeerInvitationStore.EncodeLocalRevocationHistoryForResearch(Enumerable.Range(0, 129).Select(_ => Record()).ToArray()));
    }
}
#endif
