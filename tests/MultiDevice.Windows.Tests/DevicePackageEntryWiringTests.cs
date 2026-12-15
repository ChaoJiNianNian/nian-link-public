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
    public void KeyboardEditorHasDistinctCommandsAndNoSampleTelemetry()
    {
        var document = XDocument.Load(Source("MainWindow.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var page = document.Descendants().Single(item => (string?)item.Attribute(x + "Name") == "HostKeyboardCard");
        foreach (var target in new[] { "Return", "Switch" })
        {
            var hint = page.Descendants().Single(item => (string?)item.Attribute(x + "Name") == $"Host{target}HotkeyHint");
            var row = hint.Ancestors().First(e => e.Name.LocalName == "DockPanel");
            Assert.Single(row.Descendants(), e => (string?)e.Attribute("Click") == $"Edit{target}Hotkey_Click");
        }
        Assert.DoesNotContain(document.Descendants(), e => (string?)e.Attribute("Text") is
            "12 ms" or "延迟 11 ms" or "1 fps" or "15:18" or "15:21" or "键鼠连接建立，指纹一致");
    }

    [Theory]
    [InlineData(false, true, "host", "等待连接")]
    [InlineData(true, false, "host", "位置待确认")]
    [InlineData(true, true, null, "位置待确认")]
    [InlineData(true, true, "local", "本机")]
    [InlineData(true, true, "host", "主控")]
    [InlineData(true, true, "third", "其他设备")]
    public void PeerDistinguishesConfirmedFocusFromUnknown(bool connected, bool ready, string? target, string expected)
        => Assert.Equal(expected, NianLink.MultiDevice.PeerControlPosition.Describe(connected, ready, target, "local", "host"));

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
