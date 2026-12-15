using System;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;

namespace NianLink.MultiDevice;

internal enum AutomaticPackageRole { Unknown, Host, Peer }

internal static class AutoConnectionPolicy
{
    private static bool Digest(string? value) => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');
    internal static AutomaticPackageRole Role(string? build, string? role)
    {
        if (!Digest(build)) return AutomaticPackageRole.Unknown;
        return role switch { "Host" => AutomaticPackageRole.Host, "Peer" => AutomaticPackageRole.Peer, _ => AutomaticPackageRole.Unknown };
    }
    internal static AutomaticPackageRole Role(Assembly assembly)
    {
        var metadata = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToArray();
        string? Single(string key) { var values = metadata.Where(x => x.Key == key).ToArray(); return values.Length == 1 ? values[0].Value : null; }
        return Role(Single("NianDevicePackageBuildId"), Single("NianDevicePackageRole"));
    }
    internal static bool CanPrepareHost(bool isHost, int networkCount) => isHost && networkCount == 1;
    internal static bool CanStartHost(int trustedCount, bool settled) => trustedCount > 0 && settled;
    internal static bool MayConnectSaved(AutomaticPackageRole role, bool peerMode, bool foreground, bool unresolved) =>
        peerMode && !unresolved && (foreground || role == AutomaticPackageRole.Peer);
    internal static bool IsTransientNetworkFailure(Exception error) => error is SocketException socket && socket.SocketErrorCode is
        SocketError.NetworkDown or SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.ConnectionRefused or SocketError.TimedOut;
}
