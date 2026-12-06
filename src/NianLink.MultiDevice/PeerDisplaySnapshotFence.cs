#if DISPLAY_LINK_CANDIDATE
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DesktopToolbox.Windows.DeskSwitch;

namespace NianLink.MultiDevice;

// A snapshot is only an in-process, revocable UI selection, not display authorization.
internal sealed record PeerDisplaySnapshot(PeerDisplaySnapshotFence Owner, string MonitorId, uint Input, long EditGeneration, long FenceGeneration);

internal sealed class PeerDisplaySnapshotFence
{
    private long generation;
    internal PeerDisplaySnapshot Capture(PeerDisplaySelection selection) =>
        new(this, selection.MonitorId, selection.Input, selection.EditGeneration, Interlocked.Read(ref generation));
    internal void Invalidate() => Interlocked.Increment(ref generation);
    internal bool IsCurrent(PeerDisplaySnapshot? snapshot) => snapshot is not null && ReferenceEquals(snapshot.Owner, this) &&
        snapshot.FenceGeneration == Interlocked.Read(ref generation);

    // Re-enumeration is performed by the caller's owned helper. Current VCP
    // input and capability data are not used to establish visible picture.
    internal async Task<bool> VerifyAsync(PeerDisplaySnapshot snapshot,
        Func<CancellationToken, Task<DisplayMonitorInfo[]>> enumerate, Func<bool> hasUnfinishedChild, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(enumerate); ArgumentNullException.ThrowIfNull(hasUnfinishedChild);
        ct.ThrowIfCancellationRequested();
        if (!IsCurrent(snapshot) || hasUnfinishedChild()) return false;
        var monitors = await enumerate(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!IsCurrent(snapshot) || hasUnfinishedChild()) return false;
        return !string.IsNullOrWhiteSpace(snapshot.MonitorId) &&
            !snapshot.MonitorId.StartsWith(@"\\.\DISPLAY", StringComparison.OrdinalIgnoreCase) &&
            monitors.Count(item => string.Equals(item.Id, snapshot.MonitorId, StringComparison.OrdinalIgnoreCase)) == 1;
    }
}
#endif
