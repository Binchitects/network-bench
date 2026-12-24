using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MemBench;

/// <summary>
/// A Windows job object: holds a process and everything it starts, also after the process itself has ended. Ends them
/// all at once, and also when membench dies. Its totals include processes that have already ended.
/// </summary>
internal sealed unsafe partial class WindowsJob : IDisposable
{
    private IntPtr _job;

    private WindowsJob(IntPtr job) => _job = job;

    public static WindowsJob? Create()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var job = CreateJobObjectW(IntPtr.Zero, IntPtr.Zero);
        if (job == IntPtr.Zero) return null;
        byte* limits = stackalloc byte[144];            // JOBOBJECT_EXTENDED_LIMIT_INFORMATION (64-bit)
        new Span<byte>(limits, 144).Clear();
        *(uint*)(limits + 16) = 0x2000;                 // LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        if (!SetInformationJobObject(job, 9, limits, 144)) { CloseHandle(job); return null; }
        return new WindowsJob(job);
    }

    /// <summary>Call right after starting the process: what it starts from then on belongs to the job too.</summary>
    public bool Add(Process p)
    {
        try { return AssignProcessToJobObject(_job, p.Handle); }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception) { return false; }   // already ended
    }

    /// <summary>CPU seconds and bytes read and written by all processes of the job so far, and how many run now.</summary>
    public (double Cpu, double Read, double Write, int Running)? Totals()
    {
        long* t = stackalloc long[12];                  // JOBOBJECT_BASIC_AND_IO_ACCOUNTING_INFORMATION
        if (!QueryInformationJobObject(_job, 8, t, 96, IntPtr.Zero)) return null;
        return ((t[0] + t[1]) / 1e7, t[9], t[10], ((int*)t)[10]);
    }

    public List<int> Pids()
    {
        const int Max = 4096;
        var buf = new nuint[Max + 1];                   // JOBOBJECT_BASIC_PROCESS_ID_LIST: two uints, then the ids
        fixed (nuint* p = buf)
        {
            if (!QueryInformationJobObject(_job, 3, p, (uint)(buf.Length * sizeof(nuint)), IntPtr.Zero)) return [];
            return buf.Skip(1).Take(Math.Min(Max, ((int*)p)[1])).Select(x => (int)x).ToList();
        }
    }

    /// <summary>Ends every process of the job and waits until they are gone.</summary>
    public void Dispose()
    {
        if (_job == IntPtr.Zero) return;
        TerminateJobObject(_job, 1);
        for (var sw = Stopwatch.StartNew(); sw.Elapsed.TotalSeconds < 5 && Totals() is { Running: > 0 };) Thread.Sleep(20);
        CloseHandle(_job);
        _job = IntPtr.Zero;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr CreateJobObjectW(IntPtr security, IntPtr name);
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(IntPtr job, int cls, void* info, uint length);
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryInformationJobObject(IntPtr job, int cls, void* info, uint length, IntPtr returned);
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateJobObject(IntPtr job, uint exitCode);
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr handle);
}
