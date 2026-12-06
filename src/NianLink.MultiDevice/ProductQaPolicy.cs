#if PRODUCT_QA
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;

namespace NianLink.MultiDevice;

// This code does not exist in normal product builds. It never opens a window,
// invokes the keyboard core or touches the network.
internal static class ProductQaPolicy
{
    internal static (string Root, string Id) Read(Assembly assembly)
    {
        var metadata = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToArray();
        string? Single(string name) { var found = metadata.Where(x => x.Key == name).ToArray(); return found.Length == 1 ? found[0].Value : null; }
        var root = Single("NianProductQaRoot");
        var id = Single("NianProductQaId");
        if (root is null || !Path.IsPathFullyQualified(root) || id is null || id.Length != 32 ||
            id.Any(c => !(c is >= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new InvalidDataException("隔离测试配置无效。");
        return (Path.GetFullPath(root), id);
    }

    internal static bool WaitForRelease(string root, AutomaticPackageRole role)
    {
        var ready = Path.Combine(root, "ready-" + role);
        var release = Path.Combine(root, "release-" + role);
        using (var stream = new FileStream(ready, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        using (var writer = new StreamWriter(stream)) writer.Write("ready");
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(30))
        {
            if (File.Exists(release)) return true;
            Thread.Sleep(100);
        }
        return false;
    }
}
#endif
