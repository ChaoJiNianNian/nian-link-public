using DesktopToolbox.Core;
using NianLink.MultiDevice;

public sealed class ProductPathPolicyTests
{
    [Theory]
    [InlineData("Host")]
    [InlineData("Peer")]
    public void DoubleClickAndShortcutUseTheSameValidatedProduct(string roleName)
    {
        using var work = SyntheticWorkDirectory.Create("entry-");
        var root = Path.Combine(work.Path, "profiles");
        var app = MakeApp(work.Path, "年年互联 " + roleName);
        var role = Enum.Parse<AutomaticPackageRole>(roleName);
        Assert.True(ProductPathPolicy.TryResolveUnderRoot([], root, app, role, out var direct));
        Assert.True(ProductPathPolicy.TryResolveUnderRoot(["--product"], root, app, role, out var shortcut));
        Assert.Equal(shortcut, direct);
        Assert.Equal(Path.Combine(root, roleName), direct[0]);
        Assert.False(ProductPathPolicy.TryResolveUnderRoot([], root, app, AutomaticPackageRole.Unknown, out _));
        foreach (var flag in new[] { "--display-link-test", "--discovery-portable", "--beta-portable", "--other" })
            Assert.False(ProductPathPolicy.TryResolveUnderRoot([flag], root, app, role, out _));
        File.Delete(direct[1]);
        Assert.False(ProductPathPolicy.TryResolveUnderRoot([], root, app, role, out _));
    }

    [Fact]
    public void ProductRoleHasStableSeparateProfilesAcrossInstallLocations()
    {
        using var work = SyntheticWorkDirectory.Create("product-launch-");
        var profileRoot = Path.Combine(work.Path, "资料", "Profiles");
        var app1 = MakeApp(work.Path, "安装 一");
        var app2 = MakeApp(work.Path, "安装 二");
        Assert.True(ProductPathPolicy.TryResolveUnderRoot(["--product"], profileRoot, app1, AutomaticPackageRole.Host, out var first));
        Assert.True(ProductPathPolicy.TryResolveUnderRoot(["--product"], profileRoot, app2, AutomaticPackageRole.Host, out var upgraded));
        Assert.Equal(Path.Combine(profileRoot, "Host"), first[0]);
        Assert.Equal(first[0], upgraded[0]);
        Assert.NotEqual(first[1], upgraded[1]);
        Assert.True(ProductPathPolicy.TryResolveUnderRoot(["--product"], profileRoot, app2, AutomaticPackageRole.Peer, out var peer));
        Assert.Equal(Path.Combine(profileRoot, "Peer"), peer[0]);
        Assert.NotEqual(first[0], peer[0]);
        Assert.False(ProductPathPolicy.TryResolveUnderRoot(["--product", "elsewhere"], profileRoot, app1, AutomaticPackageRole.Host, out _));
        Assert.False(ProductPathPolicy.TryResolveUnderRoot(["--product"], profileRoot, app1, AutomaticPackageRole.Unknown, out _));
    }

    [Fact]
    public void ProductNeverAdoptsUnownedProfilesAndReopensOnlyItsOwn()
    {
        using var work = SyntheticWorkDirectory.Create("product-owner-");
        var profileRoot = Path.Combine(work.Path, "profiles");
        var host = Path.Combine(profileRoot, "Host");
        Directory.CreateDirectory(host);
        File.WriteAllText(Path.Combine(host, "unrelated.txt"), "preserve");
        Assert.ThrowsAny<IOException>(() => ProductPathPolicy.ClaimUnderRoot(profileRoot, AutomaticPackageRole.Host));
        Assert.Equal("preserve", File.ReadAllText(Path.Combine(host, "unrelated.txt")));
        using (var lease = ProductPathPolicy.ClaimUnderRoot(profileRoot, AutomaticPackageRole.Peer))
            Assert.True(lease.Exists);
        using (var reopened = ProductPathPolicy.ClaimUnderRoot(profileRoot, AutomaticPackageRole.Peer))
            Assert.True(reopened.Exists);
    }

    [Fact]
    public void MissingCoreAndLinkedInstallDirectoryAreRejected()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var work = SyntheticWorkDirectory.Create("product-engine-");
        var root = Path.Combine(work.Path, "profiles");
        var app = MakeApp(work.Path, "real");
        var engine = Path.GetFullPath(Path.Combine(app, "..", "Keyboard", "deskflow-core.exe"));
        File.Delete(engine);
        Assert.False(ProductPathPolicy.TryResolveUnderRoot(["--product"], root, app, AutomaticPackageRole.Host, out _));
        File.WriteAllText(engine, "synthetic");
        var link = Path.Combine(work.Path, "junction");
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
            ArgumentList = { "/c", "mklink", "/J", link, Path.Combine(work.Path, "real") },
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        })!;
        process.WaitForExit(); Assert.Equal(0, process.ExitCode);
        try { Assert.False(ProductPathPolicy.TryResolveUnderRoot(["--product"], root, Path.Combine(link, "App"), AutomaticPackageRole.Host, out _)); }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public void ChangedOwnerAndLinkedProfileRootAreNeverAdopted()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var work = SyntheticWorkDirectory.Create("product-profile-");
        var root = Path.Combine(work.Path, "profiles");
        using (var lease = ProductPathPolicy.ClaimUnderRoot(root, AutomaticPackageRole.Host))
            Assert.True(lease.Exists);
        File.WriteAllText(Path.Combine(root, "Host", ".product-owner"), "unrelated owner");
        Assert.ThrowsAny<IOException>(() => ProductPathPolicy.ClaimUnderRoot(root, AutomaticPackageRole.Host));
        Assert.Equal("unrelated owner", File.ReadAllText(Path.Combine(root, "Host", ".product-owner")));

        var link = Path.Combine(work.Path, "linked-profiles");
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
            ArgumentList = { "/c", "mklink", "/J", link, root },
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        })!;
        process.WaitForExit(); Assert.Equal(0, process.ExitCode);
        try { Assert.Throws<InvalidDataException>(() => ProductPathPolicy.ClaimUnderRoot(link, AutomaticPackageRole.Peer)); }
        finally { Directory.Delete(link); }
        Assert.False(Directory.Exists(Path.Combine(root, "Peer")));
    }

    private static string MakeApp(string root, string name)
    {
        var app = Path.Combine(root, name, "App");
        var keyboard = Path.Combine(root, name, "Keyboard");
        Directory.CreateDirectory(app); Directory.CreateDirectory(keyboard);
        File.WriteAllText(Path.Combine(keyboard, "deskflow-core.exe"), "synthetic core");
        return app;
    }
}
