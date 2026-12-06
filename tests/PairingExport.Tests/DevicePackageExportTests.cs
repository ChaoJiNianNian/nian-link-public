using System.Security.Cryptography;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using DesktopToolbox.Core;
using NianLink.MultiDevice;

public sealed class DevicePackageExportTests : IDisposable
{
    private static readonly string Root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.work/device-package-export-current"));
    private const string BuildId = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private readonly Prompts prompts = new();

    public DevicePackageExportTests()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Path.Combine(Root, "Windows"));
        Directory.CreateDirectory(Path.Combine(Root, "Mac"));
        Clear();
    }

    [Theory]
    [InlineData("Windows")]
    [InlineData("Mac")]
    public async Task MissingOrUnboundPackageIsUnavailable(string platform)
    {
        Assert.False(await Exporter(BuildId).IsAvailableAsync(platform, CancellationToken.None));
        WritePackage(platform, BuildId);
        Assert.False(await Exporter(null).IsAvailableAsync(platform, CancellationToken.None));
        Assert.False(await Exporter(new string('B', 64)).IsAvailableAsync(platform, CancellationToken.None));
        Assert.Equal(0, prompts.SavePrompts);
    }

    [Fact]
    public async Task ManifestAndPackageAloneCannotAuthorizeAnUnpinnedPayload()
    {
        WritePackage("Windows", BuildId);
        Assert.False(await new DevicePackageExport(Root, BuildId, prompts).IsAvailableAsync("Windows", CancellationToken.None));
    }

    [Fact]
    public async Task AlteredManifestAndPayloadCannotOverrideCompiledDigest()
    {
        WritePackage("Windows", BuildId);
        var changed = new byte[] { 9, 9, 9, 9 };
        await File.WriteAllBytesAsync(Path.Combine(Root, "Windows", "NianLink-Windows-Device-TEST-Setup.exe"), changed);
        var manifest = Path.Combine(Root, "Windows", "manifest.json");
        var before = Convert.ToHexString(SHA256.HashData([1, 3, 5, 7]));
        var text = await File.ReadAllTextAsync(manifest);
        await File.WriteAllTextAsync(manifest, text.Replace(before, Convert.ToHexString(SHA256.HashData(changed)), StringComparison.Ordinal));
        var exporter = Exporter(BuildId);
        Assert.False(await exporter.IsAvailableAsync("Windows", CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => exporter.ExportAsync("Windows", CancellationToken.None));
        Assert.Equal(0, prompts.SavePrompts);
    }

    [Fact]
    public void ApplicationBuildIdentityRequiresOneValidEmbeddedValue()
    {
        static Assembly Make(params string[] values)
        {
            var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("DevicePackageTest" + Guid.NewGuid().ToString("N")), AssemblyBuilderAccess.Run);
            var constructor = typeof(AssemblyMetadataAttribute).GetConstructor([typeof(string), typeof(string)])!;
            foreach (var value in values)
                assembly.SetCustomAttribute(new CustomAttributeBuilder(constructor, ["NianDevicePackageBuildId", value]));
            return assembly;
        }
        Assert.Null(DevicePackageExport.EmbeddedBuildId(Make()));
        Assert.Null(DevicePackageExport.EmbeddedBuildId(Make("not-a-build-id")));
        Assert.Null(DevicePackageExport.EmbeddedBuildId(Make(BuildId, BuildId)));
        Assert.Equal(BuildId, DevicePackageExport.EmbeddedBuildId(Make(BuildId)));
    }

    [Theory]
    [InlineData("Windows")]
    [InlineData("Mac")]
    public async Task OnlyExactMatchingVerifiedPackageCanBeSaved(string platform)
    {
        var bytes = WritePackage(platform, BuildId);
        prompts.Chosen = Path.Combine(Root, platform == "Windows" ? "saved.exe" : "saved.zip");
        var exporter = Exporter(BuildId);
        Assert.True(await exporter.IsAvailableAsync(platform, CancellationToken.None));
        Assert.Equal(prompts.Chosen, await exporter.ExportAsync(platform, CancellationToken.None));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(prompts.Chosen));
    }

    [Fact]
    public async Task WrongPlatformAndDamagedPackageAreRejectedBeforeAskingToSave()
    {
        WritePackage("Windows", BuildId, manifestPlatform: "Mac");
        var exporter = Exporter(BuildId);
        Assert.False(await exporter.IsAvailableAsync("Windows", CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => exporter.ExportAsync("Windows", CancellationToken.None));
        WritePackage("Windows", BuildId);
        await File.WriteAllBytesAsync(Path.Combine(Root, "Windows", "NianLink-Windows-Device-TEST-Setup.exe"), [9, 9, 9]);
        await Assert.ThrowsAsync<InvalidDataException>(() => exporter.ExportAsync("Windows", CancellationToken.None));
        Assert.Equal(0, prompts.SavePrompts);
    }

    [Fact]
    public async Task ExistingDestinationRemainsUntouched()
    {
        WritePackage("Windows", BuildId);
        prompts.Chosen = Path.Combine(Root, "saved.exe");
        await File.WriteAllTextAsync(prompts.Chosen, "original");
        await Assert.ThrowsAsync<IOException>(() => Exporter(BuildId).ExportAsync("Windows", CancellationToken.None));
        Assert.Equal("original", await File.ReadAllTextAsync(prompts.Chosen));
    }

    [Fact]
    public async Task MacPackageWithoutRequiredKeyboardDependencyIsUnavailable()
    {
        WritePackage("Mac", BuildId);
        var manifest = Path.Combine(Root, "Mac", "manifest.json");
        var text = await File.ReadAllTextAsync(manifest);
        await File.WriteAllTextAsync(manifest, text.Replace("\"includesDeskflow\":true", "\"includesDeskflow\":false", StringComparison.Ordinal));
        Assert.False(await Exporter(BuildId).IsAvailableAsync("Mac", CancellationToken.None));
    }

    [Fact]
    public async Task MalformedLengthIsUnavailableWithoutAUserPrompt()
    {
        WritePackage("Windows", BuildId);
        var manifest = Path.Combine(Root, "Windows", "manifest.json");
        var text = await File.ReadAllTextAsync(manifest);
        await File.WriteAllTextAsync(manifest, text.Replace("\"bytes\":4", "\"bytes\":\"4\"", StringComparison.Ordinal));
        Assert.False(await Exporter(BuildId).IsAvailableAsync("Windows", CancellationToken.None));
        Assert.Equal(0, prompts.SavePrompts);
    }

    private DevicePackageExport Exporter(string? build)
    {
        var digest = Convert.ToHexString(SHA256.HashData([1, 3, 5, 7]));
        return new DevicePackageExport(Root, build, prompts, digest, digest);
    }

    private static byte[] WritePackage(string platform, string build, string? manifestPlatform = null)
    {
        var directory = Path.Combine(Root, platform);
        var name = platform == "Windows" ? "NianLink-Windows-Device-TEST-Setup.exe" : "NianLink-Mac-Device-TEST.zip";
        byte[] bytes = [1, 3, 5, 7];
        File.WriteAllBytes(Path.Combine(directory, name), bytes);
        File.WriteAllText(Path.Combine(directory, "manifest.json"), JsonSerializer.Serialize(new
        { file = name, platform = manifestPlatform ?? platform, buildId = build, channel = "internal-test", bytes = bytes.Length,
          sha256 = Convert.ToHexString(SHA256.HashData(bytes)), includesDeskflow = true }));
        return bytes;
    }

    private static void Clear()
    {
        foreach (var name in new[] { "Windows/manifest.json", "Mac/manifest.json", "Windows/NianLink-Windows-Device-TEST-Setup.exe", "Mac/NianLink-Mac-Device-TEST.zip", "saved.exe", "saved.zip" })
        {
            var path = Path.Combine(Root, name);
            if (File.Exists(path)) File.Delete(path);
        }
    }

    public void Dispose() => Clear();

    private sealed class Prompts : IUserPrompts
    {
        public string? Chosen;
        public int SavePrompts;
        public Task<string?> PickSaveFileAsync(string title, string filter, string suggestedName) { SavePrompts++; return Task.FromResult(Chosen); }
        public Task RevealAsync(string path, bool selectFile = false) => Task.CompletedTask;
        public Task<bool> ConfirmAsync(string title, string message) => Task.FromResult(false);
        public Task<string?> PickFolderAsync(string title, string? initialDirectory = null) => Task.FromResult<string?>(null);
        public Task<string?> PickFileAsync(string title, string filter) => Task.FromResult<string?>(null);
    }
}
