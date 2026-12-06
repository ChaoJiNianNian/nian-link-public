namespace NianLink.MultiDevice;

internal sealed record DevicePackagePresentation(bool ShowLegacyMac, string LegacyMacLabel, string? LegacyMacStatus, string Status)
{
    internal static DevicePackagePresentation Describe(bool windows, bool mac, bool legacyMacAvailable)
    {
        var status = (windows, mac) switch
        {
            (true, true) => "Windows 和 Mac 设备包可保存。",
            (true, false) => "Windows 设备包可保存；本版本尚未附带可核验的 Mac 设备包。",
            (false, true) => "Mac 设备包可保存；本版本尚未附带可核验的 Windows 设备包。",
            _ => "本版本尚未附带可核验的设备包。"
        };
        return new(!mac, "导出旧版 Mac 内测包",
            legacyMacAvailable && !mac ? "这是旧版内测包，可能不含当前版本的功能。" : null, status);
    }
}
