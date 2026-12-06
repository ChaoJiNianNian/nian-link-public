using System;
namespace NianLink.MultiDevice;

// A combined display candidate may only enter through the existing isolated
// beta launcher or the validated discovery launcher.
internal static class DisplayPortableLaunchPolicy
{
    internal static bool TryResolve(string[] args, out string[] resolved)
    {
        if (BetaPathPolicy.TryResolveLaunch(args, out resolved)) return true;
        if (CandidatePathPolicy.IsDiscoveryLaunch(args)) { resolved = args; return true; }
        resolved = Array.Empty<string>();
        return false;
    }

    internal static bool TryResolveUnderRoot(string[] args, string profileRoot, string appDirectory, out string[] resolved) =>
        BetaPathPolicy.TryResolveUnderRoot(args, profileRoot, appDirectory, out resolved);
}
