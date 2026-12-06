using System.IO;
using System.Xml.Linq;

namespace MultiDevice.Windows.Tests;

public sealed class DevicePackageEntryWiringTests
{
    [Fact]
    public void DevicesPageProvidesAReachableDevicePackageEntry()
    {
        var document = XDocument.Load(Source("MainWindow.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var page = document.Descendants().Single(item => (string?)item.Attribute(x + "Name") == "HostDevicesCard");
        Assert.Contains(page.Descendants(), item => item.Name.LocalName == "Button" &&
            (string?)item.Attribute("Content") == "获取设备包" &&
            (string?)item.Attribute("Tag") == "HostConnectionCard" &&
            (string?)item.Attribute("Click") == "NavigateSettings_Click");
    }

    [Fact]
    public void SuccessfulPairingWaitsForConnectionWithoutPromisingAutomaticSuccess()
    {
        var code = File.ReadAllText(Source("MainWindow.FilelessPairing.cs"));
        Assert.Contains("等待对方连接", code);
        Assert.Contains("如未自动连接", code);
        Assert.DoesNotContain("共享已重启。请在对方电脑开始连接。", code);
    }

    private static string Source(string name)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "src", "NianLink.MultiDevice", name)))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return Path.Combine(directory.FullName, "src", "NianLink.MultiDevice", name);
    }
}
