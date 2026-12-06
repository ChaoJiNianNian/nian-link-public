#if !PEER_LOCAL_REVOCATION_RESEARCH
using System.Reflection;
using DesktopToolbox.DeskLink;

namespace DeskLink.Tests;

public sealed class PeerResearchGateTests
{
    [Fact]
    public void DefaultBuildDoesNotExposeResearchRecoveryOrEnableFilelessCompletion()
    {
        var methods = typeof(PeerInvitationStore).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.DoesNotContain(methods, method => method.Name.Contains("ForResearch", StringComparison.Ordinal));
        Assert.Throws<NotSupportedException>(() => FilelessPairingAvailability.EnsureCompletionAvailable());
    }
}
#endif
