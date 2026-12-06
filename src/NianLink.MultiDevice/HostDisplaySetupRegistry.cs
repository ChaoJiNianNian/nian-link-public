#if DISPLAY_LINK_CANDIDATE
using System;
using System.Collections.Generic;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Coordination;

namespace NianLink.MultiDevice;

// Entries belong to one running runtime session; replacing/clearing revokes
// every earlier UI owner before its asynchronous cleanup starts.
internal sealed class HostDisplaySetupRegistry(MultiDeviceCredentialVault vault)
{
    private readonly object sync = new();
    private readonly Dictionary<string, DisplayOfferCandidate> offers = new(StringComparer.Ordinal);
    internal DisplayOfferCandidate Create(TrustedDeviceIdentity peer)
    {
        var offer = DisplayOfferCandidate.Create(vault, peer.Name);
        lock (sync) offers[peer.Name] = offer;
        return offer;
    }
    internal DisplayOfferCandidate? Find(string peer)
    { lock (sync) return offers.TryGetValue(peer, out var offer) ? offer : null; }
    internal bool IsCurrent(string peer, DisplayOfferCandidate expected)
    { lock (sync) return offers.TryGetValue(peer, out var offer) && ReferenceEquals(offer, expected); }
    internal void Clear() { lock (sync) offers.Clear(); }
}
#endif
