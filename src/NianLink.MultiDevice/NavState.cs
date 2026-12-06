using System.Windows;

namespace NianLink.MultiDevice;

/// <summary>Marks the active sidebar navigation item so the nav style can show the
/// white selected pill without the page-switch code hard-coding brushes.</summary>
internal static class NavState
{
    public static readonly DependencyProperty ActiveProperty = DependencyProperty.RegisterAttached(
        "Active", typeof(bool), typeof(NavState), new PropertyMetadata(false));

    public static bool GetActive(DependencyObject element) => (bool)element.GetValue(ActiveProperty);
    public static void SetActive(DependencyObject element, bool value) => element.SetValue(ActiveProperty, value);
}
