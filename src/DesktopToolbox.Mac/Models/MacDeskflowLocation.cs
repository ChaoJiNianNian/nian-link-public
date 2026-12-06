namespace DesktopToolbox.Mac.Models;

/// <summary>Locates the bundled keyboard engine without changing existing Deskflow installations.</summary>
internal static class MacDeskflowLocation
{
    public static string Resolve(string applicationDirectory, string homeDirectory, Func<string, bool> fileExists)
    {
        ArgumentNullException.ThrowIfNull(fileExists);
        if (!Path.IsPathFullyQualified(applicationDirectory) || !Path.IsPathFullyQualified(homeDirectory))
            throw new ArgumentException("无法确认年年互联或用户目录。");
        var bundled = Path.GetFullPath(Path.Combine(applicationDirectory, "..", "Resources", "Deskflow.app", "Contents", "MacOS", "deskflow-core"));
        var userInstalled = Path.Combine(homeDirectory, "Applications", "Deskflow.app", "Contents", "MacOS", "deskflow-core");
        const string systemInstalled = "/Applications/Deskflow.app/Contents/MacOS/deskflow-core";
        if (fileExists(bundled)) return bundled;
        return fileExists(userInstalled) ? userInstalled : systemInstalled;
    }
}
