using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DesktopToolbox.Core;

namespace NianLink.MultiDevice;

// Only fixed package files from this installation can be exported. The build ID
// must come from the application assembly, never from the package manifest.
internal sealed class DevicePackageExport(string packageRoot, string? expectedBuildId, IUserPrompts prompts,
    string? windowsDigest = null, string? macDigest = null)
{
    private const long MaximumBytes = 512L * 1024 * 1024;
    private readonly string root = Path.GetFullPath(packageRoot);

    // Production always takes the identifier from this compiled application,
    // never from an adjacent file or the device-package manifest.
    internal static DevicePackageExport FromApplication(IUserPrompts prompts) =>
        new(Path.Combine(AppContext.BaseDirectory, "DevicePackages"), EmbeddedBuildId(typeof(DevicePackageExport).Assembly), prompts,
            EmbeddedDigest(typeof(DevicePackageExport).Assembly, "NianDevicePackageWindowsSha256"),
            EmbeddedDigest(typeof(DevicePackageExport).Assembly, "NianDevicePackageMacSha256"));

    internal static string? EmbeddedBuildId(Assembly assembly) => EmbeddedDigest(assembly, "NianDevicePackageBuildId");

    private static string? EmbeddedDigest(Assembly assembly, string key)
    {
        var values = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Where(item => item.Key == key).Select(item => item.Value).ToArray();
        return values.Length == 1 && IsDigest(values[0]) ? values[0] : null;
    }

    internal async Task<bool> IsAvailableAsync(string platform, CancellationToken token)
    {
        try
        {
            await using var package = await OpenVerifiedAsync(platform, token);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException)
        { return false; }
    }

    internal async Task<string?> ExportAsync(string platform, CancellationToken token)
    {
        var (name, extension, title) = PackageDetails(platform);
        await using var source = await OpenVerifiedAsync(platform, token);
        var selected = await prompts.PickSaveFileAsync($"导出 {title} 设备包", $"{extension} 文件 (*.{extension})|*.{extension}", name);
        token.ThrowIfCancellationRequested();
        if (selected is null) return null;
        if (!Path.IsPathFullyQualified(selected)) throw new ArgumentException("请选择完整的保存位置。");
        var destination = Path.GetFullPath(selected);
        if (!string.Equals(Path.GetExtension(destination), "." + extension, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择正确的文件类型。");
        EnsurePlainPath(destination);
        var parent = Path.GetDirectoryName(destination);
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)) throw new DirectoryNotFoundException("保存位置不存在。");
        if (File.Exists(destination) || Directory.Exists(destination)) throw new IOException("保存位置已有同名文件，请换一个名称。");

        var temporary = Path.Combine(parent, ".nian-device-export-" + Guid.NewGuid().ToString("N") + ".tmp");
        var created = false;
        try
        {
            source.Position = 0;
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous))
            {
                created = true;
                await source.CopyToAsync(output, token);
                await output.FlushAsync(token);
            }
            source.Position = 0;
            var original = await SHA256.HashDataAsync(source, token);
            await using (var copied = new FileStream(temporary, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous))
            {
                var copiedDigest = await SHA256.HashDataAsync(copied, token);
                if (copied.Length != source.Length || !CryptographicOperations.FixedTimeEquals(original, copiedDigest))
                    throw new IOException("设备包复制校验失败，请重试。");
            }
            token.ThrowIfCancellationRequested();
            EnsurePlainPath(destination);
            File.Move(temporary, destination, overwrite: false);
            created = false;
            return destination;
        }
        finally { if (created && File.Exists(temporary)) File.Delete(temporary); }
    }

    private async Task<FileStream> OpenVerifiedAsync(string platform, CancellationToken token)
    {
        var (name, _, _) = PackageDetails(platform);
        var pinnedDigest = platform == "Windows" ? windowsDigest : macDigest;
        if (!IsDigest(expectedBuildId) || !IsDigest(pinnedDigest)) throw new InvalidDataException("当前版本未附带可核验的设备包。");
        var directory = Path.Combine(root, platform);
        var archive = Path.Combine(directory, name);
        var manifest = Path.Combine(directory, "manifest.json");
        EnsurePlainPath(archive); EnsurePlainPath(manifest);
        if (!File.Exists(archive) || !File.Exists(manifest)) throw new FileNotFoundException("当前版本未附带该设备包。");
        await using var input = new FileStream(manifest, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
        if (input.Length is < 1 or > 16384) throw new InvalidDataException("设备包清单无效。");
        using var document = await JsonDocument.ParseAsync(input, cancellationToken: token);
        var record = document.RootElement;
        if (record.ValueKind != JsonValueKind.Object ||
            !StringProperty(record, "file", name) || !StringProperty(record, "platform", platform) ||
            !StringProperty(record, "channel", PackageChannel(platform)) || !StringProperty(record, "buildId", expectedBuildId!) ||
            !record.TryGetProperty("bytes", out var size) || size.ValueKind != JsonValueKind.Number || !size.TryGetInt64(out var expectedSize) || expectedSize is < 1 or > MaximumBytes ||
            !record.TryGetProperty("sha256", out var sha) || sha.ValueKind != JsonValueKind.String || !IsDigest(sha.GetString()) ||
            !string.Equals(sha.GetString(), pinnedDigest, StringComparison.OrdinalIgnoreCase) ||
            (platform == "Mac" && (!record.TryGetProperty("includesDeskflow", out var dependency) || dependency.ValueKind != JsonValueKind.True)))
            throw new InvalidDataException("设备包与当前版本不匹配，暂时无法导出。");
        var expected = Convert.FromHexString(sha.GetString()!);
        var stream = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            if (stream.Length != expectedSize || !CryptographicOperations.FixedTimeEquals(await SHA256.HashDataAsync(stream, token), expected))
                throw new InvalidDataException("设备包校验失败，暂时无法导出。");
            return stream;
        }
        catch { await stream.DisposeAsync(); throw; }
    }

    private static (string Name, string Extension, string Title) PackageDetails(string platform) => platform switch
    {
#if PRODUCT_INSTALL
        "Windows" => ("NianLink-Windows-Device-Setup.exe", "exe", "Windows"),
#else
        "Windows" => ("NianLink-Windows-Device-TEST-Setup.exe", "exe", "Windows"),
#endif
        "Mac" => ("NianLink-Mac-Device-TEST.zip", "zip", "Mac"),
        _ => throw new ArgumentException("不支持的设备类型。", nameof(platform))
    };

    private static string PackageChannel(string platform)
    {
#if PRODUCT_INSTALL
        if (platform == "Windows") return "product";
#endif
        return "internal-test";
    }

    private static bool StringProperty(JsonElement item, string name, string expected) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
        string.Equals(value.GetString(), expected, StringComparison.Ordinal);

    private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static void EnsurePlainPath(string path)
    {
        for (string? part = path; !string.IsNullOrEmpty(part); part = Path.GetDirectoryName(part))
        {
            try { if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0) throw new IOException("设备包或保存位置包含文件链接。"); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
}
