using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using DesktopToolbox.Mac.Views;
using Nian.Input.Security;

internal static partial class Program
{
    /// <summary>Renders the real multi-device window so page fidelity can be diffed against the design prototypes.</summary>
    private static async Task RunMultiDeviceRenderAsync(IClassicDesktopStyleApplicationLifetime application)
    {
        // A symlinked temp root is rejected by the device-identity guard, so keep the fixture root beside the output.
        var root = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(output))!, "fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Window? window = null;
        try
        {
            window = new MacMultiDeviceWindow(root, false, new FixtureIdentityVault())
            {
                Width = 1060, Height = 760, ShowActivated = false, ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual, Position = new PixelPoint(-6000, -6000),
            };
            window.Show();
            window.Position = new PixelPoint(-6000, -6000);
            await Task.Delay(500);
            window.Width = 1060; window.Height = 760; window.UpdateLayout(); await Task.Delay(150);

            // Present the paired state the prototypes document.
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            typeof(MacMultiDeviceWindow).GetMethod("UpdateDeviceCard", flags)?.Invoke(window, ["笔记本"]);
            var stateType = AppDomain.CurrentDomain.GetAssemblies()
                .Select(a => a.GetType("DesktopToolbox.DeskLink.DeskLinkConnectionState")).FirstOrDefault(t => t is not null);
            var updateStatus = typeof(MacMultiDeviceWindow).GetMethod("UpdateDeviceStatus", flags);
            if (stateType is not null && updateStatus is not null && Enum.TryParse(stateType, "Connected", out var connected))
                updateStatus.Invoke(window, [connected]);

            if (multiDevicePage != "设备")
            {
                var nav = window.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(b => AutomationProperties.GetName(b) == multiDevicePage);
                if (nav is null) throw new InvalidOperationException("Navigation button not found: " + multiDevicePage);
                nav.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            }
            window.UpdateLayout(); await Task.Delay(250);

            var surface = (Control)window.Content!;
            var width = (int)Math.Ceiling(surface.Bounds.Width == 0 ? 1060 : surface.Bounds.Width);
            var height = (int)Math.Ceiling(surface.Bounds.Height == 0 ? 760 : surface.Bounds.Height);
            using var bitmap = new RenderTargetBitmap(new PixelSize(width * 2, height * 2), new Vector(192, 192));
            bitmap.Render(surface);
            bitmap.Save(output);
            Console.WriteLine($"{{\"multiDeviceRender\":true,\"page\":\"{multiDevicePage}\",\"paired\":true,\"width\":{width},\"height\":{height}}}");
            window.Close();
            application.Shutdown(0);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.ToString());
            window?.Close();
            application.Shutdown(2);
        }
    }

    private sealed class FixtureIdentityVault : IIdentityVault
    {
        private readonly Dictionary<string, byte[]> store = new(StringComparer.Ordinal);
        public Task<byte[]?> LoadAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(store.TryGetValue(key, out var value) ? value : null);
        public Task StoreAsync(string key, ReadOnlyMemory<byte> value, CancellationToken cancellationToken = default)
        {
            store[key] = value.ToArray();
            return Task.CompletedTask;
        }
    }
}
