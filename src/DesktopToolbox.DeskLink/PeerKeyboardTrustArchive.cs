namespace DesktopToolbox.DeskLink;

/// <summary>Exclusively retire a peer profile's keyboard trust without deleting its contents.</summary>
public static class PeerKeyboardTrustArchive
{
    /// <summary>The caller must stop the owned keyboard session first and retain the lease until unpair completes.</summary>
    public static IDisposable AcquireAndArchive(string profileDirectory)
    {
        if (!Path.IsPathFullyQualified(profileDirectory)) throw new ArgumentException("An absolute profile directory is required.", nameof(profileDirectory));
        var root = Path.GetFullPath(profileDirectory);
        RejectLinks(root);
        PrivateFiles.EnsureDirectory(root);
        RejectLinks(root);
        var lockPath = Path.Combine(root, ".session.lock");
        RejectLinks(lockPath);
        var lease = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            var tls = Path.Combine(root, "tls");
            var active = Path.Combine(tls, "trusted-servers");
            RejectLinks(root); RejectLinks(tls); RejectLinks(active);
            if (ExistsAsFile(active))
            {
                var archived = Path.Combine(tls, "trusted-servers.unpaired-" + Guid.NewGuid().ToString("N"));
                RejectLinks(archived);
                File.Move(active, archived, false);
            }
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    private static bool ExistsAsFile(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.Directory) != 0) throw new IOException("Keyboard trust path is not a file.");
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static void RejectLinks(string path)
    {
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            try { if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new IOException("Keyboard trust path cannot contain links."); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
}
