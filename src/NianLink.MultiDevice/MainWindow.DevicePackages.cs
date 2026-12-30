using System;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using DesktopToolbox.App.Hosting;

namespace NianLink.MultiDevice;

public partial class MainWindow
{
    private Button? windowsDevicePackageButton, macDevicePackageButton;
    private TextBlock? devicePackageStatus;
    private DevicePackageExport? devicePackageExporter;

    // Called once after InitializeComponent, on the WPF dispatcher.
    private void InitializeDevicePackagesUi()
    {
        if (devicePackageExporter is not null) return;
        if (HostConnectionCard.Child is not StackPanel panel)
            throw new InvalidOperationException("设备包入口不可用。");
        devicePackageExporter = DevicePackageExport.FromApplication(new NativePrompts(Dispatcher, () => this));
        // A previously packaged Mac export remains available as a clearly
        // labelled legacy test package until a current one is verified.
        MacExportButton.Content = "导出旧版 Mac 内测包";
        if (MacExportButton.IsEnabled) MacExportStatus.Text = "这是旧版内测包，可能不含当前版本的功能。";
        panel.Children.Add(new TextBlock { Text = "获取其他电脑的设备包", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 16, 0, 4) });
        panel.Children.Add(new TextBlock { Text = "保存设备包后，发送给要连接的 Windows 或 Mac 电脑。", TextWrapping = TextWrapping.Wrap });
        var buttons = new WrapPanel();
        windowsDevicePackageButton = new Button { Content = "保存 Windows 设备包", IsEnabled = false };
        macDevicePackageButton = new Button { Content = "保存 Mac 0.3.2（Apple 芯片）", IsEnabled = false };
        windowsDevicePackageButton.Click += (_, _) => ExportDevicePackage("Windows");
        macDevicePackageButton.Click += (_, _) => ExportDevicePackage("Mac");
        buttons.Children.Add(windowsDevicePackageButton); buttons.Children.Add(macDevicePackageButton);
        panel.Children.Add(buttons);
        devicePackageStatus = new TextBlock { Text = "正在检查本版本的设备包…", TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(devicePackageStatus);
        _ = RefreshDevicePackagesAsync();
    }

    private async System.Threading.Tasks.Task RefreshDevicePackagesAsync()
    {
        if (devicePackageExporter is not { } exporter) return;
        try
        {
            var windows = await exporter.IsAvailableAsync("Windows", CancellationToken.None);
            var mac = await exporter.IsAvailableAsync("Mac", CancellationToken.None);
            windowsDevicePackageButton!.IsEnabled = windows;
            macDevicePackageButton!.IsEnabled = mac;
            var presentation = DevicePackagePresentation.Describe(windows, mac, MacExportButton.IsEnabled);
            MacExportButton.Visibility = presentation.ShowLegacyMac ? Visibility.Visible : Visibility.Collapsed;
            MacExportStatus.Visibility = presentation.ShowLegacyMac ? Visibility.Visible : Visibility.Collapsed;
            MacExportButton.Content = presentation.LegacyMacLabel;
            if (presentation.LegacyMacStatus is not null) MacExportStatus.Text = presentation.LegacyMacStatus;
            devicePackageStatus!.Text = presentation.Status;
        }
        catch (Exception)
        {
            devicePackageStatus!.Text = "设备包检查未完成，请稍后重试。";
        }
    }

    private async void ExportDevicePackage(string platform)
    {
        if (devicePackageExporter is not { } exporter) return;
        try
        {
            windowsDevicePackageButton!.IsEnabled = false;
            macDevicePackageButton!.IsEnabled = false;
            devicePackageStatus!.Text = "正在检查设备包…";
            var saved = await exporter.ExportAsync(platform, CancellationToken.None);
            await RefreshDevicePackagesAsync();
            if (saved is not null) devicePackageStatus!.Text = $"已保存：{saved}。请发送给对应电脑。";
        }
        catch (Exception error)
        {
            await RefreshDevicePackagesAsync();
            devicePackageStatus!.Text = "设备包未保存：" + error.Message;
        }
    }
}
