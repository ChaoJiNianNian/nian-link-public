using NianLink.MultiDevice;

public sealed class ProductSessionLeaseTests
{
    [Fact]
    public void LockIsExclusiveByRoleAndCanBeReacquiredAfterExit()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var work = SyntheticWorkDirectory.Create("product-lock-");
        var root = Path.Combine(work.Path, "Locks");
        using (var host = ProductSessionLease.Acquire(root, AutomaticPackageRole.Host))
        {
            Assert.ThrowsAny<IOException>(() => ProductSessionLease.Acquire(root, AutomaticPackageRole.Host));
            using var peer = ProductSessionLease.Acquire(root, AutomaticPackageRole.Peer);
        }
        using var reopened = ProductSessionLease.Acquire(root, AutomaticPackageRole.Host);
        Assert.Throws<ArgumentException>(() => ProductSessionLease.Acquire(root, AutomaticPackageRole.Unknown));
    }

    [Fact]
    public void LockDoesNotAdoptDirectoryAtFilePath()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var work = SyntheticWorkDirectory.Create("product-lock-file-");
        var root = Path.Combine(work.Path, "Locks");
        Directory.CreateDirectory(Path.Combine(root, "Host.lock"));
        Assert.ThrowsAny<IOException>(() => ProductSessionLease.Acquire(root, AutomaticPackageRole.Host));
        Assert.True(Directory.Exists(Path.Combine(root, "Host.lock")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LocksRejectJunctionsWithoutTouchingTheirTarget(bool rootIsLink)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var work = SyntheticWorkDirectory.Create("product-lock-link-");
        var root = Path.Combine(work.Path, "Locks");
        var target = Path.Combine(work.Path, "target");
        Directory.CreateDirectory(target);
        var sentinel = Path.Combine(target, "sentinel.txt");
        File.WriteAllText(sentinel, "preserve");
        if (!rootIsLink) Directory.CreateDirectory(root);
        var link = rootIsLink ? root : Path.Combine(root, "Host.lock");
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
            ArgumentList = { "/c", "mklink", "/J", link, target },
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        })!;
        process.WaitForExit(); Assert.Equal(0, process.ExitCode);
        try
        {
            if (rootIsLink) Assert.Throws<InvalidDataException>(() => ProductSessionLease.Acquire(root, AutomaticPackageRole.Host));
            else Assert.ThrowsAny<IOException>(() => ProductSessionLease.Acquire(root, AutomaticPackageRole.Host));
        }
        finally { Directory.Delete(link); }
        Assert.Equal("preserve", File.ReadAllText(sentinel));
        Assert.False(File.Exists(Path.Combine(target, "Host.lock")));
    }
}
