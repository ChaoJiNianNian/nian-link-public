using System.Text.Json;

namespace DesktopToolbox.DeskLink;

public sealed record DeskLinkHotkeySettings(string ReturnCombination = "control+alt+F11", string SwitchCombination = "control+alt+F12")
{
    public static DeskLinkHotkeySettings Default { get; } = new();
    [System.Text.Json.Serialization.JsonIgnore]
    public string ReturnLabel => Format(ReturnCombination);
    [System.Text.Json.Serialization.JsonIgnore]
    public string SwitchLabel => Format(SwitchCombination);

    public static string Format(string combination)
    {
        var parts = combination.Split('+');
        var formatted = new List<string>(parts.Length);
        foreach (var part in parts)
            formatted.Add(part switch
            {
                "control" => "Ctrl",
                "alt" => "Alt",
                "shift" => "Shift",
                "meta" or "super" => "Win",
                _ => part.ToUpperInvariant()
            });
        return string.Join(" + ", formatted);
    }
}

/// <summary>Process-wide hotkey preference read while engine profiles are generated.</summary>
public static class DeskLinkHotkeys
{
    public static DeskLinkHotkeySettings Current { get; private set; } = DeskLinkHotkeySettings.Default;

    public static DeskLinkHotkeySettings Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var loaded = JsonSerializer.Deserialize<DeskLinkHotkeySettings>(File.ReadAllText(path));
                if (loaded is not null && !string.IsNullOrWhiteSpace(loaded.ReturnCombination) && !string.IsNullOrWhiteSpace(loaded.SwitchCombination))
                    Current = loaded;
            }
        }
        catch (Exception) { }
        return Current;
    }

    public static void Save(string path, DeskLinkHotkeySettings settings)
    {
        Current = settings;
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(path, JsonSerializer.Serialize(settings));
        }
        catch (Exception) { }
    }
}
