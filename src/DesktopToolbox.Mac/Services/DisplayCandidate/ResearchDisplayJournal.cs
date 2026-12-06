#if DISPLAY_LINK_CANDIDATE
using System.Text;

namespace DesktopToolbox.Mac.Services;

// Isolated test model only. The caller supplies an already-created synthetic
// directory; this does not identify a physical screen or protect against rollback.
internal sealed class ResearchDisplayJournal
{
    private static readonly byte[] Clean = Encoding.ASCII.GetBytes("research-v1:clean\n");
    private static readonly byte[] Pending = Encoding.ASCII.GetBytes("research-v1:pending\n");
    private readonly string file;
    internal Action? ResearchBeforePendingWrite { get; set; }
    internal Action? ResearchBeforeRequireCleanRead { get; set; }

    internal ResearchDisplayJournal(string directory) => file = Path.Combine(directory, "display-state.txt");

    internal static ResearchDisplayJournal InitializeForResearch(string directory)
    {
        var journal = new ResearchDisplayJournal(directory);
        using var stream = new FileStream(journal.file, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.WriteThrough);
        Write(stream, Clean);
        return journal;
    }

    internal void RequireClean()
    {
        using var stream = Open();
        ResearchBeforeRequireCleanRead?.Invoke();
        if (!IsClean(stream)) throw new InvalidOperationException("显示操作结果未确认。");
    }

    internal PollLease BeginPoll()
    {
        var stream = Open();
        try
        {
            if (!IsClean(stream)) throw new InvalidOperationException("显示操作结果未确认。");
            ResearchBeforePendingWrite?.Invoke();
            Write(stream, Pending);
            return new PollLease(stream);
        }
        catch { stream.Dispose(); throw; }
    }

    private FileStream Open() => new(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.WriteThrough);
    private static bool IsClean(FileStream stream)
    {
        if (stream.Length != Clean.Length) return false;
        var data = new byte[Clean.Length]; stream.Position = 0;
        return stream.Read(data, 0, data.Length) == data.Length && data.AsSpan().SequenceEqual(Clean);
    }
    private static void Write(FileStream stream, byte[] state)
    {
        stream.Position = 0; stream.Write(state); stream.SetLength(state.Length); stream.Flush(flushToDisk: true);
    }

    internal sealed class PollLease(FileStream stream) : IDisposable
    {
        internal void MarkNoRequest() => Write(stream, Clean);
        public void Dispose() => stream.Dispose();
    }
}

#endif
