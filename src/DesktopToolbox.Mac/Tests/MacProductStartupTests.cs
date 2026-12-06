using DesktopToolbox.Mac.Models;

namespace DesktopToolbox.Mac.Tests;

public sealed class MacProductStartupTests
{
    [Fact]
    public void ProductUsesStableProfileAndDoesNotAcceptOldProfiles()
    {
        var appData = Path.Combine(Path.GetTempPath(), "nian-mac-product-" + Guid.NewGuid().ToString("N"));
        var expected = Path.Combine(appData, "NianLink", "MacDevice");
        Assert.Equal(expected, MacStartupOptions.Parse([]).ResolveMacProductProfile(appData).DataDirectory);
        Assert.Equal(expected, MacStartupOptions.Parse(["-psn_0_12"]).ResolveMacProductProfile(appData).DataDirectory);
        var old = Path.Combine(appData, "NianLink", "DiscoveryCandidate");
        Assert.Throws<ArgumentException>(() => new MacStartupOptions(old, false).ResolveMacProductProfile(appData));
        Assert.False(Directory.Exists(appData));
    }

    [Fact]
    public void ProductPrefersBundledDeskflowAndRetainsExternalFallback()
    {
        var home = Path.Combine(Path.GetTempPath(), "nian-mac-home-" + Guid.NewGuid().ToString("N"));
        var app = Path.Combine(home, "Applications", "NianDeskLink.app", "Contents", "MacOS");
        var bundled = Path.GetFullPath(Path.Combine(app, "..", "Resources", "Deskflow.app", "Contents", "MacOS", "deskflow-core"));
        var userInstalled = Path.Combine(home, "Applications", "Deskflow.app", "Contents", "MacOS", "deskflow-core");
        Assert.Equal(bundled, MacDeskflowLocation.Resolve(app, home, path => path == bundled || path == userInstalled));
        Assert.Equal(userInstalled, MacDeskflowLocation.Resolve(app, home, path => path == userInstalled));
        Assert.Equal("/Applications/Deskflow.app/Contents/MacOS/deskflow-core", MacDeskflowLocation.Resolve(app, home, _ => false));
    }
}
