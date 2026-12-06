using System.Collections.Generic;
using System.Linq;
using System.Net;

namespace NianLink.MultiDevice;

internal static class PeerDiscoveryNetworkPolicy
{
    internal static bool CanContinue(long capturedVisit, long currentVisit, bool onPage, bool minimized, bool busy,
        bool networkMatches, bool connectedOrPairing) => capturedVisit == currentVisit && onPage && !minimized && !busy && networkMatches && !connectedOrPairing;

    internal static IPAddress? Select(IPAddress? selected, IReadOnlyList<IPAddress> eligible)
    {
        if (selected is not null) return eligible.FirstOrDefault(address => address.Equals(selected));
        return eligible.Count == 1 ? eligible[0] : null;
    }
}
