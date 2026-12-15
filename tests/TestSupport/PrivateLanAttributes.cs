using DesktopToolbox.DeskLink;
using Xunit;

namespace NianLink.TestSupport;

// xUnit v2 needs the skip reason during discovery. Keep using the product's
// interface selection rules, including on CI. A disappearing adapter after
// discovery is a test failure, as are all protocol or assertion errors.
internal static class PrivateLanRequirement
{
    internal static string? SkipReason() => VerifiedLanBinding.GetEligibleAddresses().Count == 0
        ? "需要可核验的私网物理网卡。" : null;
}

public sealed class PrivateLanFactAttribute : FactAttribute
{
    public PrivateLanFactAttribute() => Skip = PrivateLanRequirement.SkipReason();
}

public sealed class PrivateLanTheoryAttribute : TheoryAttribute
{
    public PrivateLanTheoryAttribute() => Skip = PrivateLanRequirement.SkipReason();
}
