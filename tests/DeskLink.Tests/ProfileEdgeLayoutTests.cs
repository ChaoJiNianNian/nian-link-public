using DesktopToolbox.DeskLink;

namespace DeskLink.Tests;

public sealed class ProfileEdgeLayoutTests
{
    [Theory]
    [InlineData(0, "Win-PC:right:My-Mac,My-Mac:left:Win-PC")]
    [InlineData(1, "Win-PC:right:My-Mac,Win-PC:left:Win-Two,My-Mac:left:Win-PC,Win-Two:right:Win-PC")]
    [InlineData(2, "Win-PC:right:My-Mac,Win-PC:left:Win-Two,My-Mac:left:Win-PC,My-Mac:right:Mac-Two,Win-Two:right:Win-PC,Mac-Two:left:My-Mac")]
    [InlineData(3, "Win-PC:right:My-Mac,Win-PC:left:Win-Two,Win-PC:up:Win-Three,My-Mac:left:Win-PC,My-Mac:right:Mac-Two,Win-Two:right:Win-PC,Mac-Two:left:My-Mac,Win-Three:down:Win-PC")]
    public async Task OptedInServerLinksOnlyAdjacentApprovedComputersInBothDirections(int extras, string expected)
    {
        using var folder = new TestFolder();
        var options = Options(folder.Path) with {
            EnableEdgeSwitching = true,
            AdditionalRemoteNames = new[] { "Win-Two", "Mac-Two", "Win-Three" }.Take(extras).ToArray()
        };
        await DeskflowProfile.PrepareAsync(options);
        var config = await File.ReadAllTextAsync(System.IO.Path.Combine(folder.Path, "server.conf"));
        Assert.Equal(expected.Split(',').Order(), ReadLinks(config).Order());
        Assert.Contains("keystroke(control+alt+F11) = switchToScreen(Win-PC)", config);
        Assert.Contains("keystroke(control+alt+F12) = switchToScreen(My-Mac)", config);
    }

    [Fact]
    public async Task LegacyServerAndClientKeepTheirOriginalHotkeyOnlyConfiguration()
    {
        using var serverFolder = new TestFolder();
        using var clientFolder = new TestFolder();
        await DeskflowProfile.PrepareAsync(Options(serverFolder.Path));
        await DeskflowProfile.PrepareAsync(Options(clientFolder.Path) with {
            Role = DeskLinkRole.Client, ServerAddress = "localhost", EnableEdgeSwitching = true
        });
        var server = await File.ReadAllTextAsync(System.IO.Path.Combine(serverFolder.Path, "server.conf"));
        var client = await File.ReadAllTextAsync(System.IO.Path.Combine(clientFolder.Path, "server.conf"));
        Assert.DoesNotContain("section: links", server);
        Assert.DoesNotContain("section: links", client);
        Assert.Contains("keystroke(control+alt+F11) = switchToScreen(Win-PC)", server);
        Assert.Contains("keystroke(control+alt+F12) = switchToScreen(My-Mac)", server);
        Assert.Contains("keystroke(control+alt+F11) = switchToScreen(My-Mac)", client);
        Assert.Contains("keystroke(control+alt+F12) = switchToScreen(Win-PC)", client);
    }

    private static string[] ReadLinks(string config)
    {
        var links = new List<string>();
        var inLinks = false;
        var source = "";
        foreach (var raw in config.Split('\n'))
        {
            var line = raw.Trim();
            if (line == "section: links") { inLinks = true; continue; }
            if (!inLinks) continue;
            if (line == "end") break;
            if (line.EndsWith(':')) { source = line[..^1]; continue; }
            var pair = line.Split('=', 2, StringSplitOptions.TrimEntries);
            Assert.Equal(2, pair.Length);
            links.Add($"{source}:{pair[0]}:{pair[1]}");
        }
        return links.ToArray();
    }

    private static DeskflowSessionOptions Options(string root) => new() {
        EnginePath = System.IO.Path.Combine(root, "engine.exe"), ProfileDirectory = root,
        LocalName = "Win-PC", RemoteName = "My-Mac", Role = DeskLinkRole.Server
    };
}
