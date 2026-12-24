using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using MemServe.Native;

namespace MemBench;

/// <summary>
/// OS differences in one place. Linux gets the zero-copy and /proc fast paths; Windows (and macOS) use portable .NET
/// APIs. MEMBENCH_PORTABLE=1 forces the portable paths on Linux, to test them without a Windows machine.
/// </summary>
internal static partial class Platform
{
    public static readonly bool Linux = OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("MEMBENCH_PORTABLE") != "1";

    public static string Name => Linux ? "linux" : OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux (portable mode)" : "portable";

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();

    /// <summary>OS thread id of the calling thread (what /proc or Process.Threads reports).</summary>
    public static int CurrentThreadId()
    {
        try
        {
            if (OperatingSystem.IsWindows()) return (int)GetCurrentThreadId();
            if (OperatingSystem.IsLinux())
                return int.Parse(Path.GetFileName(new FileInfo("/proc/thread-self").LinkTarget ?? "0"), CultureInfo.InvariantCulture);
        }
        catch (Exception e) when (e is IOException or FormatException or EntryPointNotFoundException or DllNotFoundException) { }
        return 0;
    }

    // fcntl is variadic: on Apple arm64 variadic arguments go on the stack, so six unused register arguments push the
    // real one there. On x64 it is the third register argument.
    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static partial int FcntlArm64(int fd, int cmd, nint r2, nint r3, nint r4, nint r5, nint r6, nint r7, nint arg);
    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static partial int FcntlX64(int fd, int cmd, nint arg);

    /// <summary>macOS F_NOCACHE: read and write this file without the page cache. Returns 0 on success.</summary>
    public static int MacNoCache(int fd)
    {
        const int F_NOCACHE = 48;
        return RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? FcntlArm64(fd, F_NOCACHE, 0, 0, 0, 0, 0, 0, 1) : FcntlX64(fd, F_NOCACHE, 1);
    }

    [LibraryImport("libc", SetLastError = true)]
    private static unsafe partial int sched_setaffinity(int pid, nuint size, ulong* mask);

    private static readonly int[] s_fast = MemServe.Util.CpuInfo.FastCores().Where(c => c < 1024).ToArray();

    /// <summary>
    /// Hybrid CPUs (Linux): keeps the calling thread on the fast cores. Otherwise a single-thread result depends mostly
    /// on which kind of core the scheduler happened to pick. It still competes with every other program there.
    /// </summary>
    public static unsafe void PreferFastCores()
    {
        if (s_fast.Length == 0) return;
        ulong* mask = stackalloc ulong[16];
        new Span<ulong>(mask, 16).Clear();
        foreach (int c in s_fast) mask[c / 64] |= 1UL << (c % 64);
        sched_setaffinity(0, 128, mask);   // 0 = this thread only
    }

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int KillNative(int pid, int sig);

    [LibraryImport("ntdll.dll")]
    private static partial int NtSuspendProcess(IntPtr process);
    [LibraryImport("ntdll.dll")]
    private static partial int NtResumeProcess(IntPtr process);

    /// <summary>Freezes or continues one process. Returns false when that is not allowed or the process is gone.</summary>
    public static bool Freeze(int pid, bool freeze)
    {
        if (!OperatingSystem.IsWindows())
        {
            var (stop, cont) = OperatingSystem.IsMacOS() ? (17, 19) : (19, 18);   // SIGSTOP, SIGCONT
            return KillNative(pid, freeze ? stop : cont) == 0;
        }
        try
        {
            using var p = Process.GetProcessById(pid);
            return (freeze ? NtSuspendProcess(p.Handle) : NtResumeProcess(p.Handle)) >= 0;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception) { return false; }
    }

    /// <summary>Asks a process to end (SIGTERM). Windows has no equivalent for console programs.</summary>
    public static void Terminate(int pid) { if (!OperatingSystem.IsWindows()) KillNative(pid, 15); }

    /// <summary>Bulk-data threads yield to the sampling thread when the client saturates the CPU.</summary>
    public static void LowerThreadPriority()
    {
        if (Linux) { Libc.setpriority(Libc.PRIO_PROCESS, 0, Libc.BulkNice); return; }
        try { Thread.CurrentThread.Priority = ThreadPriority.BelowNormal; } catch (Exception e) when (e is PlatformNotSupportedException or ThreadStateException) { }
    }
}

/// <summary>CPU seconds used so far by given OS threads of this process.</summary>
internal sealed class ThreadCpu
{
    private readonly Process _proc = Process.GetCurrentProcess();

    public double[] Read(IReadOnlyList<int> tids)
    {
        var result = new double[tids.Count];
        if (Platform.Linux)
        {
            for (int i = 0; i < tids.Count; i++) result[i] = ReadProc(tids[i]);
            return result;
        }
        // Windows / portable: one pass over the process's threads
        var byId = new Dictionary<int, double>();
        try
        {
            _proc.Refresh();
            foreach (ProcessThread t in _proc.Threads)
            {
                try { byId[t.Id] = t.TotalProcessorTime.TotalSeconds; }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException) { } // thread just exited
            }
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException) { }
        for (int i = 0; i < tids.Count; i++) result[i] = byId.GetValueOrDefault(tids[i]);
        return result;
    }

    private static double ReadProc(int tid)
    {
        if (tid <= 0) return 0;
        try
        {
            var stat = File.ReadAllText($"/proc/self/task/{tid}/stat");
            var f = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
            return (long.Parse(f[11], CultureInfo.InvariantCulture) + long.Parse(f[12], CultureInfo.InvariantCulture)) / 100.0;
        }
        catch { return 0; }
    }
}
