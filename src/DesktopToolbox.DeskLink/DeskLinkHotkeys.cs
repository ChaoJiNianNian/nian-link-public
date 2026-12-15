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
                if (loaded is not null)
                {
                    DeskflowProfile.ValidateHotkeys(loaded.ReturnCombination, loaded.SwitchCombination);
                    Current = loaded;
                    return loaded;
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { }
        return Current = DeskLinkHotkeySettings.Default;
    }

    public static void Save(string path, DeskLinkHotkeySettings settings)
    {
        DeskflowProfile.ValidateHotkeys(settings.ReturnCombination, settings.SwitchCombination);
        var file = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(settings));
            File.Move(temp, file, overwrite: true);
            Current = settings;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
