using System.Globalization;
using System.Text;

namespace DesktopToolbox.DeskLink.Collaboration;

internal static class DisplayNameWire
{
    internal static bool Valid(string? value) => value is { Length: >= 1 and <= 32 } && value == value.Trim() &&
        !value.EnumerateRunes().Any(r => Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.Format);
}
