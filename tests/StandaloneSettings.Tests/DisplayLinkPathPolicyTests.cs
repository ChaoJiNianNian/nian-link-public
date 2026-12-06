using NianLink.MultiDevice;

public sealed class DisplayLinkPathPolicyTests
{
    [Fact]
    public void ResolvesOnlyTheDedicatedProfileAndBundledCore()
    {
        var root = Path.Combine(Path.GetTempPath(), "nian-display-launch-" + Guid.NewGuid().ToString("N"));
        var app = Path.Combine(root, "package", "App");
        var core = Path.Combine(root, "package", "Keyboard", "deskflow-core.exe");
        var profiles = Path.Combine(root, "display-test", "Profiles");
        Directory.CreateDirectory(app);
        Directory.CreateDirectory(Path.GetDirectoryName(core)!);
        File.WriteAllText(core, "synthetic");
        File.WriteAllText(Path.Combine(app, "display-link-test-id.txt"), DisplayLinkPathPolicy.PackageId);
        try
        {
            Assert.True(DisplayLinkPathPolicy.TryResolveUnderRoot(["--display-link-test"], profiles, app, out var args));
            Assert.Equal(Path.Combine(profiles, "test-" + DisplayLinkPathPolicy.PackageId), args[0]);
            Assert.Equal(core, args[1]);
            Assert.True(DisplayLinkPathPolicy.IsLaunchUnderRoot(args, profiles, app));
            Assert.False(DisplayLinkPathPolicy.IsLaunchUnderRoot([Path.Combine(root, "old-profile"), core, "--display-link-test"], profiles, app));
            Assert.False(DisplayLinkPathPolicy.IsLaunchUnderRoot([args[0], Path.Combine(root, "other.exe"), "--display-link-test"], profiles, app));
            File.WriteAllText(Path.Combine(app, "display-link-test-id.txt"), new string('a', 32));
            Assert.False(DisplayLinkPathPolicy.TryResolveUnderRoot(["--display-link-test"], profiles, app, out _));
            Assert.False(Directory.Exists(profiles));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ExistingUnownedProfileIsRejected()
    {
        var root = Path.Combine(Path.GetTempPath(), "nian-display-owner-" + Guid.NewGuid().ToString("N"));
        var profile = Path.Combine(root, "test-" + DisplayLinkPathPolicy.PackageId);
        Directory.CreateDirectory(profile);
        try { Assert.False(DisplayLinkPathPolicy.ClaimProfileUnderRoot(profile, root)); }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void OwnedProfileCanBeReusedButDifferentOwnershipCannot()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Path.GetTempPath(), "nian-display-owner-" + Guid.NewGuid().ToString("N"));
        var profile = Path.Combine(root, "test-" + DisplayLinkPathPolicy.PackageId);
        try
        {
            Assert.True(DisplayLinkPathPolicy.ClaimProfileUnderRoot(profile, root));
            Assert.True(DisplayLinkPathPolicy.ClaimProfileUnderRoot(profile, root));
            File.WriteAllText(Path.Combine(profile, ".discovery-owner"), "other");
            Assert.False(DisplayLinkPathPolicy.ClaimProfileUnderRoot(profile, root));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
