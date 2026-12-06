using System;
using System.IO;

namespace NianLink.MultiDevice;

// One reusable, isolated test profile; never accepts the regular candidate or
// an engine supplied outside this test package.
internal static class DisplayLinkPathPolicy
{
    internal const string PackageId = "646973706c61796c696e6b2d74657374";
    private const string Flag = "--display-link-test";
    internal static string ProfileRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NianLinkDisplayLinkCandidate", "Profiles");

    internal static bool TryResolveLaunch(string[] args, out string[] resolved) =>
        TryResolveUnderRoot(args, ProfileRoot, AppContext.BaseDirectory, out resolved);

    internal static bool TryResolveUnderRoot(string[] args, string profileRoot, string appDirectory, out string[] resolved)
    {
        resolved = Array.Empty<string>();
        try
        {
            if (args.Length != 1 || args[0] != Flag || !Path.IsPathFullyQualified(profileRoot) || !Path.IsPathFullyQualified(appDirectory)) return false;
            var profile = Path.Combine(profileRoot, "test-" + PackageId);
            var engine = Path.GetFullPath(Path.Combine(appDirectory, "..", "Keyboard", "deskflow-core.exe"));
            var launch = new[] { profile, engine, Flag };
            if (!IsLaunchUnderRoot(launch, profileRoot, appDirectory)) return false;
            resolved = launch;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    internal static bool IsLaunchUnderRoot(string[] args, string profileRoot, string appDirectory)
    {
        try
        {
            if (args.Length != 3 || args[2] != Flag || !Path.IsPathFullyQualified(appDirectory) ||
                !Path.IsPathFullyQualified(args[1]) || !CandidatePathPolicy.IsDiscoveryProfileUnderRoot(args[0], profileRoot) ||
                !CandidatePathPolicy.MatchesPackageId(args[0], PackageId)) return false;
            var marker = Path.Combine(Path.GetFullPath(appDirectory), "display-link-test-id.txt");
            var engine = Path.GetFullPath(Path.Combine(appDirectory, "..", "Keyboard", "deskflow-core.exe"));
            return string.Equals(Path.GetFullPath(args[1]), engine, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(marker) && File.Exists(engine) && NoLinks(marker) && NoLinks(engine) &&
                string.Equals(File.ReadAllText(marker), PackageId, StringComparison.Ordinal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    internal static bool ClaimProfileUnderRoot(string profile, string profileRoot) =>
        CandidatePathPolicy.IsDiscoveryProfileUnderRoot(profile, profileRoot) &&
        CandidatePathPolicy.MatchesPackageId(profile, PackageId) &&
        CandidatePathPolicy.ClaimDiscoveryProfileUnderRoot(profile, profileRoot, PackageId);

    private static bool NoLinks(string path)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
        return true;
    }
}
