using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Input;
using DesktopToolbox.DeskLink;
using DesktopToolbox.DeskLink.Collaboration;

namespace NianLink.MultiDevice;

public sealed class DeviceLabelConverter : IValueConverter
{
    public Func<string, string>? Resolve { get; set; }
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is string name ? Normalize(Resolve?.Invoke(name) ?? name) : "";

    /// <summary>旧配对资料里可能保存为全大写 "MAC"/"MACOS"；界面统一显示 "Mac"。</summary>
    internal static string Normalize(string name) =>
        name.Equals("MAC", StringComparison.OrdinalIgnoreCase) || name.Equals("MACOS", StringComparison.OrdinalIgnoreCase) ? "Mac" : name;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public partial class MainWindow
{
    private DeviceAliasStore? aliasStore;
    private DeviceAliasStore? remoteAliasStore;
    private string localIdentity = "";
    private static string DeviceKey(TrustedDeviceIdentity device) => "peer:" + DeskLinkFingerprint.Normalize(device.Fingerprint);

    private Dictionary<string, string> KnownDeviceNames()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal) { ["local"] = localIdentity };
        if (vault is not null)
            foreach (var device in vault.GetTrustedDevices()) result[DeviceKey(device)] = device.Name;
        try
        {
            if (peerStore?.Get() is { } saved)
                result["peer:" + DeskLinkFingerprint.Normalize(saved.CertificateSha256)] = saved.HostName;
        }
        catch (PairingRecoveryRequiredException) { }
        return result;
    }

    // ---- 发现与配对页：本机名称输入框（直接改名，回车/失焦保存） ----
    private bool committingLocalName;

    private string CurrentLocalDisplayName()
    {
        var name = string.IsNullOrWhiteSpace(localIdentity) ? HostName.Text : DisplayDeviceName(localIdentity);
        return (name ?? "").Trim();
    }

    private async void HostPairingNameInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await CommitLocalDisplayNameAsync();
            Keyboard.ClearFocus();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (HostPairingNameInput is not null) HostPairingNameInput.Text = CurrentLocalDisplayName();
            Keyboard.ClearFocus();
        }
    }

    private async void HostPairingNameInput_LostFocus(object sender, RoutedEventArgs e) => await CommitLocalDisplayNameAsync();

    private async System.Threading.Tasks.Task CommitLocalDisplayNameAsync()
    {
        if (committingLocalName || HostPairingNameInput is null || aliasStore is null) return;
        var current = CurrentLocalDisplayName();
        var proposed = (HostPairingNameInput.Text ?? "").Trim();
        if (string.Equals(proposed, current, StringComparison.Ordinal))
        {
            HostPairingNameInput.Text = current;
            return;
        }
        committingLocalName = true;
        try
        {
            var known = KnownDeviceNames();
            aliasStore.Names.Rename("local", proposed, known); // 先校验：1~32 字、不能与其它设备重名
            await aliasStore.RenameAsync("local", proposed, known);
            RefreshDisplayNames();
            if (hostMiniService is not null) await hostMiniService.RefreshAsync();
            Feedback.Text = "本机名称已保存，连接后会同步给对方。";
        }
        catch (Exception error)
        {
            if (HostPairingNameInput is not null) HostPairingNameInput.Text = current;
            ShowFailure(error, "修改本机名称");
        }
        finally { committingLocalName = false; }
    }

    private string DisplayDeviceName(string identity)
    {
        var names = aliasStore?.Names;
        if (names is null) return identity;
        if (string.Equals(identity, localIdentity, StringComparison.OrdinalIgnoreCase)) return names.Resolve("local", identity);
        var device = vault?.GetTrustedDevices().FirstOrDefault(item => string.Equals(item.Name, identity, StringComparison.OrdinalIgnoreCase));
        if (device is not null) return ResolvePeerName(DeviceKey(device), identity);
        try
        {
            if (peerStore?.Get() is { } saved && string.Equals(saved.HostName, identity, StringComparison.OrdinalIgnoreCase))
                return ResolvePeerName("peer:" + DeskLinkFingerprint.Normalize(saved.CertificateSha256), identity);
        }
        catch (PairingRecoveryRequiredException) { }
        return identity;
    }

    private string ResolvePeerName(string key, string fallback)
    {
        var local = aliasStore?.Names;
        if (local is not null && local.Snapshot().ContainsKey(key)) return local.Resolve(key, fallback);
        return remoteAliasStore?.Names.Resolve(key, fallback) ?? fallback;
    }

    private void RefreshDisplayNames()
    {
        HostDisplayName.Text = DisplayDeviceName(HostName.Text);
        PeerDisplayName.Text = DisplayDeviceName(PeerName.Text);
        HostDevices.Items.Refresh();
        RefreshSelectedTargetLabels();
    }

    private async void RenameLocal_Click(object sender, RoutedEventArgs e) => await WorkAsync(async () =>
    {
        await RenameAsync("local", HostName.Text);
    });

    private async void RenameSelected_Click(object sender, RoutedEventArgs e) => await WorkAsync(async () =>
    {
        if (HostDevices.SelectedItem is not TrustedDeviceIdentity device)
            throw new InvalidOperationException("请先在设备列表选择一台电脑。");
        await RenameAsync(DeviceKey(device), device.Name);
    });

    private async System.Threading.Tasks.Task RenameAsync(string key, string fallback)
    {
        var store = aliasStore ?? throw new InvalidOperationException("名称设置尚未准备好，请稍后重试。");
        var known = KnownDeviceNames();
        var dialog = new RenameDeviceDialog(store.Names.Resolve(key, fallback), value => store.Names.Rename(key, value, known)) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        await store.RenameAsync(key, dialog.DeviceName, known);
        RefreshDisplayNames();
        if (hostMiniService is not null) await hostMiniService.RefreshAsync();
        Feedback.Text = key == "local" ? "名称已保存，连接后会同步到对方。" : "名称已保存。";
    }

    private async System.Threading.Tasks.Task SyncHostDisplayNamesAsync(MultiPeerRuntime current)
    {
        var store = remoteAliasStore;
        if (store is null) return;
        var remote = await current.UpdateDisplayNamesAsync(DisplayDeviceName(localIdentity), System.Threading.CancellationToken.None);
        if (!ReferenceEquals(current, host) || !ReferenceEquals(store, remoteAliasStore)) return;
        foreach (var device in vault?.GetTrustedDevices() ?? Array.Empty<TrustedDeviceIdentity>())
            if (remote.TryGetValue(device.Name, out var name))
                await SaveRemoteDisplayNameAsync(store, DeviceKey(device), device.Name, name);
    }

    private async System.Threading.Tasks.Task SyncPeerDisplayNameAsync(CollaborationClient current, string? name)
    {
        if (name is null || !ReferenceEquals(current, peerData) || remoteAliasStore is not { } store) return;
        var saved = peerStore?.Get();
        if (saved is null) return;
        await SaveRemoteDisplayNameAsync(store, "peer:" + DeskLinkFingerprint.Normalize(saved.CertificateSha256), saved.HostName, name);
    }

    private async System.Threading.Tasks.Task SaveRemoteDisplayNameAsync(DeviceAliasStore store, string key, string fallback, string value)
    {
        if (store.Names.Resolve(key, fallback) == value) return;
        try
        {
            await store.RenameAsync(key, value, KnownDeviceNames());
            RefreshDisplayNames();
            RefreshPairingGuide();
        }
        catch (ArgumentException) { /* Ignore invalid or conflicting remote labels. */ }
    }
}

internal sealed class RenameDeviceDialog : Window
{
    private readonly TextBox input;
    private readonly TextBlock error;
    private readonly Func<string, DeviceAliases> validate;
    public string DeviceName => input.Text;

    public RenameDeviceDialog(string current, Func<string, DeviceAliases> validate)
    {
        this.validate = validate;
        Title = "修改电脑名称"; Width = 430; SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(247, 250, 255));
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
        var content = new StackPanel { Margin = new Thickness(26) };
        content.Children.Add(new TextBlock { Text = "给电脑起个好记的名字", FontSize = 18, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(30, 50, 82)) });
        content.Children.Add(new TextBlock { Text = "例如：台式机、笔记本、工作 Mac。修改本机名称后会同步给已连接的电脑，不影响配对。", Margin = new Thickness(0, 8, 0, 16), TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromRgb(93, 114, 145)) });
        input = new TextBox { Text = current, MaxLength = 32, Padding = new Thickness(10), FontSize = 15 };
        content.Children.Add(input);
        error = new TextBlock { Margin = new Thickness(0, 8, 0, 0), Foreground = Brushes.Firebrick, TextWrapping = TextWrapping.Wrap };
        content.Children.Add(error);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var cancel = new Button { Content = "取消", IsCancel = true, Padding = new Thickness(18, 8, 18, 8), Margin = new Thickness(0, 0, 8, 0) };
        var save = new Button { Content = "保存名称", IsDefault = true, Padding = new Thickness(18, 8, 18, 8), Background = new SolidColorBrush(Color.FromRgb(54, 113, 229)), Foreground = Brushes.White };
        save.Click += (_, _) =>
        {
            try { _ = this.validate(input.Text); DialogResult = true; }
            catch (ArgumentException ex) { error.Text = ex.Message; }
        };
        buttons.Children.Add(cancel); buttons.Children.Add(save); content.Children.Add(buttons);
        Content = content;
        Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
    }
}
