using System;
using System.IO;

namespace NianLink.TestSupport;

/// <summary>Portable location for synthetic test data; never depends on a developer's absolute path.</summary>
internal static class TestWorkRoot
{
    internal static string Directory { get; } = Resolve();

    private static string Resolve()
    {
        for (var current = new DirectoryInfo(AppContext.BaseDirectory); current is not null; current = current.Parent)
        {
            var candidate = Path.Combine(current.FullName, "tests");
            if (Path.GetFileName(candidate) == "tests" && System.IO.Directory.Exists(candidate))
                return Path.Combine(candidate, ".work");
        }
        throw new InvalidOperationException("Cannot locate the repository tests/.work directory.");
    }
}
