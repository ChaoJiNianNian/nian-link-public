namespace NianLink.MultiDevice;

internal static class PeerControlPosition
{
    internal static string Describe(bool connected, bool confirmed, string? active, string? local, string? host)
    {
        if (!connected) return "等待连接";
        if (!confirmed || string.IsNullOrWhiteSpace(active) || string.IsNullOrWhiteSpace(host) ||
            string.IsNullOrWhiteSpace(local)) return "位置待确认";
        if (active == local) return "本机";
        return active == host ? "主控" : "其他设备";
    }
}
