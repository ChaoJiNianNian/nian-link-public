namespace NianLink.MultiDevice;

public sealed class DisplayPortableLaunchPolicyTests
{
    [Fact]
    public void CombinedDisplayBetaRequiresItsOwnMarkerAndCore()
    {
        var root = Path.Combine(Path.GetTempPath(), "nian-combined-policy-" + Guid.NewGuid().ToString("N"));
        var app = Path.Combine(root, "App");
        var keyboard = Path.Combine(root, "Keyboard");
        var profiles = Path.Combine(root, "NianLinkMultiDeviceBeta", "Profiles");
        var marker = Path.Combine(app, "discovery-portable-id.txt");
        var engine = Path.Combine(keyboard, "deskflow-core.exe");
        Directory.CreateDirectory(app);
        Directory.CreateDirectory(keyboard);
        try
        {
            File.WriteAllText(engine, "core");
            Assert.False(DisplayPortableLaunchPolicy.TryResolveUnderRoot(["--beta-portable"], profiles, app, out _));
            File.WriteAllText(marker, "bad-marker");
            Assert.False(DisplayPortableLaunchPolicy.TryResolveUnderRoot(["--beta-portable"], profiles, app, out _));
            File.WriteAllText(marker, new string('a', 32));
            Assert.True(DisplayPortableLaunchPolicy.TryResolveUnderRoot(["--beta-portable"], profiles, app, out var resolved));
            Assert.Equal(Path.Combine(profiles, "test-" + new string('a', 32)), resolved[0]);
            Assert.True(CandidatePathPolicy.IsIsolated(resolved[0], Path.Combine(root, "DesktopToolbox")));
            Assert.False(DisplayPortableLaunchPolicy.TryResolveUnderRoot([Path.Combine(root, "DesktopToolbox"), engine, "--beta-portable"], profiles, app, out _));
            File.Delete(engine);
            Assert.False(DisplayPortableLaunchPolicy.TryResolveUnderRoot(["--beta-portable"], profiles, app, out _));
        }
        finally
        {
            if (File.Exists(marker)) File.Delete(marker);
            if (File.Exists(engine)) File.Delete(engine);
            Directory.Delete(app);
            Directory.Delete(keyboard);
            Directory.Delete(root);
        }
    }
}
