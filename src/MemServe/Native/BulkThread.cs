using System.Runtime.InteropServices;

namespace MemServe.Native;

/// <summary>Puts threads that move bulk data behind all others, so accepting connections and answering /stats stay fast.</summary>
public static partial class BulkThread
{
    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GetCurrentThread();
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetThreadPriorityBoost(IntPtr thread, [MarshalAs(UnmanagedType.Bool)] bool disable);

    /// <summary>Lowers the priority of the calling thread.</summary>
    public static void Enter()
    {
        if (OperatingSystem.IsLinux()) { Libc.setpriority(Libc.PRIO_PROCESS, 0, Libc.BulkNice); return; }
        try { Thread.CurrentThread.Priority = ThreadPriority.BelowNormal; } catch (Exception e) when (e is PlatformNotSupportedException or ThreadStateException) { }
        // Windows raises a thread for a moment whenever its I/O completes. With hundreds of connections the ones already
        // moving data then stay ahead of all others, which get nothing for seconds.
        if (OperatingSystem.IsWindows()) SetThreadPriorityBoost(GetCurrentThread(), true);
    }
}
