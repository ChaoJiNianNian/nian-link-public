using System.IO;
using System.Text.Json;
using DesktopToolbox.Windows.DeskSwitch;
using NianLink.MultiDevice;

namespace MultiDevice.Windows.Tests;

public sealed class CandidateDisplayConfigurationTests
{
    private const string Id = "0123456789abcdef0123456789abcdef";

    [Fact]
    public async Task WritesApprovedMappingAndReusesTheSameIsolatedFile()
    {
        using var fixture = new TestProfile();
        var writer = fixture.Create("host");
        var first = await writer.PrepareAsync("monitor-id", 15, default);
        var firstSettings = await ReadAsync(first);
        Assert.Equal("monitor-id", firstSettings.MonitorId);
        Assert.Equal(17u, firstSettings.LocalInput);
        Assert.Equal(15u, firstSettings.RemoteInput);
        Assert.True(firstSettings.LinkDisplay);
        Assert.False(firstSettings.ClipboardEnabled);
        var second = await writer.PrepareAsync("monitor-id", 18, default);
        Assert.Equal(first, second);
        Assert.Equal(18u, (await ReadAsync(second)).RemoteInput);
        Assert.StartsWith(fixture.Profile + Path.DirectorySeparatorChar, first, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("wrong-monitor", 15u)]
    [InlineData("monitor-id", 17u)]
    [InlineData("monitor-id", 0u)]
    [InlineData("monitor-id", 256u)]
    [InlineData("monitor-id", 16u)]
    public async Task RejectsUnapprovedOrUnchangedMappingWithoutWriting(string monitor, uint target)
    {
        using var fixture = new TestProfile();
        var writer = fixture.Create("host");
        await Assert.ThrowsAnyAsync<Exception>(() => writer.PrepareAsync(monitor, target, default));
        Assert.False(Directory.Exists(Path.Combine(fixture.Profile, "display-link-candidate")));
    }

    [Fact]
    public async Task RejectsUnownedExistingDirectoryAndPreservesItsContents()
    {
        using var fixture = new TestProfile();
        var folder = Path.Combine(fixture.Profile, "display-link-candidate", "host");
        Directory.CreateDirectory(folder);
        var userFile = Path.Combine(folder, "desk-switch.json");
        await File.WriteAllTextAsync(userFile, "do-not-overwrite");
        await Assert.ThrowsAnyAsync<Exception>(() => fixture.Create("host").PrepareAsync("monitor-id", 15, default));
        Assert.Equal("do-not-overwrite", await File.ReadAllTextAsync(userFile));
    }

    [Fact]
    public async Task RejectsWrongOrMissingCandidateProfileOwnership()
    {
        using var fixture = new TestProfile();
        File.WriteAllText(Path.Combine(fixture.Profile, ".discovery-owner"), "wrong");
        await Assert.ThrowsAnyAsync<Exception>(() => fixture.Create("host").PrepareAsync("monitor-id", 15, default));
        Assert.False(Directory.Exists(Path.Combine(fixture.Profile, "display-link-candidate")));
    }

    [Fact]
    public async Task RefusesTamperedOwnerMarkerAndDoesNotChangeExistingConfiguration()
    {
        using var fixture = new TestProfile();
        var writer = fixture.Create("host");
        var path = await writer.PrepareAsync("monitor-id", 15, default);
        var before = await File.ReadAllTextAsync(path);
        await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(path)!, ".owner"), "other");
        await Assert.ThrowsAnyAsync<Exception>(() => writer.PrepareAsync("monitor-id", 18, default));
        Assert.Equal(before, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task DistinguishesHostAndPeerFiles()
    {
        using var fixture = new TestProfile();
        var host = await fixture.Create("host").PrepareAsync("monitor-id", 15, default);
        var peer = await fixture.Create("peer").PrepareAsync("monitor-id", 18, default);
        Assert.NotEqual(host, peer);
        Assert.Equal(15u, (await ReadAsync(host)).RemoteInput);
        Assert.Equal(18u, (await ReadAsync(peer)).RemoteInput);
    }

    private static async Task<DeskSwitchSettings> ReadAsync(string file) =>
        (JsonSerializer.Deserialize<DeskSwitchSettings>(await File.ReadAllTextAsync(file), new JsonSerializerOptions(JsonSerializerDefaults.Web))!).Validate();

    private sealed class TestProfile : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "nian-config-fixture-" + Guid.NewGuid().ToString("N"));
        internal string Profile { get; }
        internal TestProfile()
        {
            Profile = Path.Combine(root, "test-" + Id);
            Directory.CreateDirectory(Profile);
            File.WriteAllText(Path.Combine(Profile, ".discovery-owner"), Id);
        }
        internal CandidateDisplayConfiguration Create(string role) => new(Profile, root, role, "Laptop", "Desktop", "monitor-id", 17, [17u, 15u, 18u]);
        public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
