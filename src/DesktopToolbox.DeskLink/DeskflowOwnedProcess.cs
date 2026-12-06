using System.Diagnostics;
using System.Runtime.InteropServices;
namespace DesktopToolbox.DeskLink;

public interface IDeskflowOwnedProcess : IAsyncDisposable
{
    int Id { get; }
    bool HasExited { get; }
    Task<int> Completion { get; }
    Task StopAsync(CancellationToken ct = default);
}

public sealed record DeskflowSessionDependencies
{
    public Func<int?, bool> HasConflictingCore { get; init; } = DefaultConflict;
    public Func<ProcessStartInfo, CancellationToken, Task<IDeskflowOwnedProcess>> StartProcessAsync { get; init; } = DeskflowOwnedProcess.StartAsync;
    public Func<int, CancellationToken, Task<Stream>> ConnectCoreIpcAsync { get; init; } = LocalControlTransport.ConnectOwnedCoreAsync;
    public Func<int, CancellationToken, Task<NativeControlClient>> ConnectNativeAsync { get; init; } = NativeControlClient.ConnectAsync;
    internal Func<string, string, CancellationToken, Task> WritePeerTrustAsync { get; init; } = PrivateFiles.WriteAsync;
    public TimeSpan ConnectionTimeout { get; init; } = TimeSpan.FromSeconds(6);
    private static bool DefaultConflict(int? ownedId)
    {
        foreach (var name in new[] { "deskflow-core", "nian-deskflow-core" })
            foreach (var process in Process.GetProcessesByName(name))
                using (process) if (process.Id != ownedId) return true;
        return false;
    }
}
internal sealed class DeskflowOwnedProcess : IDeskflowOwnedProcess
{
    private readonly Process process;
    public int Id => process.Id;
    public bool HasExited => process.HasExited;
    public Task<int> Completion { get; }
    private Process? guard;
    private IntPtr lifetimeJob;
    private DeskflowOwnedProcess(Process process, Process? guard, IntPtr lifetimeJob) { this.process = process; this.guard = guard; this.lifetimeJob = lifetimeJob; Completion = WaitAsync(); }
    public static Task<IDeskflowOwnedProcess> StartAsync(ProcessStartInfo start, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows() && !File.Exists(Path.Combine(Path.GetDirectoryName(start.FileName)!, "settings", "Deskflow.conf")))
            throw new InvalidOperationException("The private Windows engine is missing its portable settings/Deskflow.conf marker.");
        var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start()) throw new IOException("Deskflow core could not start.");
            // Drain both redirected streams to prevent the core blocking on a full output pipe.
            _ = DrainAsync(process.StandardOutput); _ = DrainAsync(process.StandardError);
            return Task.FromResult<IDeskflowOwnedProcess>(new DeskflowOwnedProcess(process, StartLifetimeGuard(process.Id), CreateLifetimeJob(process)));
        }
        catch { process.Dispose(); throw; }
    }
    /// <summary>
    /// Windows: a kill-on-close job object ties the engine to this app. If the app crashes or is
    /// force-terminated, the OS closes the job handle and the engine dies with it.
    /// </summary>
    private static IntPtr CreateLifetimeJob(Process process)
    {
        if (!OperatingSystem.IsWindows()) return IntPtr.Zero;
        var job = IntPtr.Zero;
        var info = IntPtr.Zero;
        try
        {
            job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero) return IntPtr.Zero;
            var length = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
            info = Marshal.AllocHGlobal(length);
            var extended = new JobObjectExtendedLimitInformation();
            extended.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;
            Marshal.StructureToPtr(extended, info, false);
            if (!SetInformationJobObject(job, JobObjectExtendedLimitInformationClass, info, (uint)length)) { CloseHandle(job); return IntPtr.Zero; }
            if (!AssignProcessToJobObject(job, process.Handle)) { CloseHandle(job); return IntPtr.Zero; }
            return job;
        }
        catch (Exception)
        {
            if (job != IntPtr.Zero) CloseHandle(job);
            return IntPtr.Zero;
        }
        finally { if (info != IntPtr.Zero) Marshal.FreeHGlobal(info); }
    }
    private const int JobObjectExtendedLimitInformationClass = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x2000;
    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr jobAttributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
    /// <summary>
    /// macOS has no PR_SET_PDEATHSIG, so a detached shell watches the app. If the app is killed
    /// (force quit, crash, hang) the engine is terminated within about a second instead of
    /// surviving as an orphan that blocks the next connection.
    /// </summary>
    private static Process? StartLifetimeGuard(int engineId)
    {
        if (!OperatingSystem.IsMacOS()) return null;
        const string script = """
            engine=$1
            app=$2
            while /bin/kill -0 "$engine" 2>/dev/null; do
              if ! /bin/kill -0 "$app" 2>/dev/null; then
                /bin/kill -TERM "$engine" 2>/dev/null
                sleep 0.4
                /bin/kill -KILL "$engine" 2>/dev/null
                exit 0
              fi
              sleep 1
            done
            """;
        try
        {
            var info = new ProcessStartInfo("/bin/sh") { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = false, RedirectStandardError = false };
            info.ArgumentList.Add("-c"); info.ArgumentList.Add(script);
            info.ArgumentList.Add("nian-link-guard"); info.ArgumentList.Add(engineId.ToString());
            info.ArgumentList.Add(Environment.ProcessId.ToString());
            var started = Process.Start(info);
            started?.StandardInput.Close();
            return started;
        }
        catch (Exception) { return null; }
    }
    /// <summary>Removes engine processes left behind by a previously killed app instance.</summary>
    internal static void KillOrphanCores()
    {
        if (!OperatingSystem.IsMacOS()) return;
        foreach (var name in new[] { "deskflow-core", "nian-deskflow-core" })
        {
            string output;
            try
            {
                var info = new ProcessStartInfo("/usr/bin/pgrep") { UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true };
                info.ArgumentList.Add("-x"); info.ArgumentList.Add(name);
                using var pgrep = Process.Start(info);
                if (pgrep is null) continue;
                output = pgrep.StandardOutput.ReadToEnd();
                pgrep.WaitForExit();
            }
            catch (Exception) { continue; }
            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!int.TryParse(line.Trim(), out var pid) || pid == Environment.ProcessId) continue;
                try
                {
                    using var candidate = Process.GetProcessById(pid);
                    if (candidate.HasExited || ParentId(pid) != 1) continue;
                    candidate.Kill();
                }
                catch (Exception) { /* Already gone or not ours. */ }
            }
        }
    }
    private static int ParentId(int pid)
    {
        try
        {
            var info = new ProcessStartInfo("/bin/ps") { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true };
            info.ArgumentList.Add("-o"); info.ArgumentList.Add("ppid="); info.ArgumentList.Add("-p"); info.ArgumentList.Add(pid.ToString());
            using var ps = Process.Start(info);
            if (ps is null) return -1;
            var text = ps.StandardOutput.ReadToEnd().Trim();
            ps.WaitForExit();
            return int.TryParse(text, out var parent) ? parent : -1;
        }
        catch (Exception) { return -1; }
    }
    private static async Task DrainAsync(TextReader input)
    {
        var buffer = new char[4096];
        try { while (await input.ReadAsync(buffer) != 0) { } }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { }
    }
    private async Task<int> WaitAsync() { await process.WaitForExitAsync(); return process.ExitCode; }
    public async Task StopAsync(CancellationToken ct = default)
    {
        if (!process.HasExited)
        {
            // This object is created only for a child we started; never finds or kills a process by name.
            if (process.CloseMainWindow())
            {
                try { await Completion.WaitAsync(TimeSpan.FromSeconds(2), ct); return; } catch (TimeoutException) { }
            }
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await Completion.WaitAsync(ct);
        }
        StopGuard();
    }
    private void StopGuard()
    {
        if (guard is not null)
        {
            try { if (!guard.HasExited) guard.Kill(); } catch (Exception) { }
            guard.Dispose(); guard = null;
        }
        if (lifetimeJob != IntPtr.Zero)
        {
            try { CloseHandle(lifetimeJob); } catch (Exception) { }
            lifetimeJob = IntPtr.Zero;
        }
    }
    public ValueTask DisposeAsync() { StopGuard(); process.Dispose(); return ValueTask.CompletedTask; }
}
