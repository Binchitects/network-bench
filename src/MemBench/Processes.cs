using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace MemBench;

/// <summary>What a group of processes has used: CPU and I/O are totals since they started, memory and counts are now.</summary>
internal readonly record struct Usage(double CpuSeconds, double MemoryBytes, double ReadBytes, double WriteBytes, int Processes, int Threads);

/// <summary>Finds a process and everything it started, and adds up what they use.</summary>
internal static partial class Processes
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <param name="Started">Start time where a parent id can be out of date (Windows), else 0.</param>
    private readonly record struct Row(int Pid, int Parent, double Cpu, double Rss, int Threads, long Started = 0);

    /// <summary>The process ids of <paramref name="root"/> and all its descendants (parents first).</summary>
    public static List<int> Tree(int root) => Tree(Snapshot(), root).Select(r => r.Pid).ToList();

    private static List<Row> Tree(Dictionary<int, Row> all, int root)
    {
        var found = new List<Row>();
        if (all.TryGetValue(root, out var r)) found.Add(r);
        var children = all.Values.ToLookup(x => x.Parent);
        for (int i = 0; i < found.Count; i++)
            // Windows keeps the parent id of a process whose parent has ended, and gives that id to new processes:
            // something older than its "parent" is not its child
            found.AddRange(children[found[i].Pid].Where(c => c.Pid != found[i].Pid && c.Started >= found[i].Started && found.All(f => f.Pid != c.Pid)));
        return found;
    }

    /// <summary>This process and its parents up to the top: freezing one of them would freeze membench itself.</summary>
    public static HashSet<int> Ancestors()
    {
        var all = Snapshot();
        var set = new HashSet<int>();
        for (int pid = Environment.ProcessId; pid > 0 && set.Add(pid) && all.TryGetValue(pid, out var r); pid = r.Parent) { }
        return set;
    }

    public static Usage Measure(IEnumerable<int> roots)
    {
        var all = Snapshot();
        var rows = roots.SelectMany(r => Tree(all, r)).DistinctBy(r => r.Pid).ToList();
        double read = 0, write = 0, mem = 0;
        foreach (var r in rows)
        {
            var (rd, wr) = Io(r.Pid);
            read += rd; write += wr;
            mem += Pss(r.Pid) ?? r.Rss;
        }
        return new Usage(rows.Sum(r => r.Cpu), mem, read, write, rows.Count, rows.Sum(r => r.Threads));
    }

    /// <summary>CPU time of membench's own children that have ended (Linux): an app that restarts keeps its total.</summary>
    public static double EndedChildrenCpu()
    {
        if (!OperatingSystem.IsLinux()) return 0;
        var f = StatFields("/proc/self/stat");
        return f == null ? 0 : (long.Parse(f[13], Inv) + long.Parse(f[14], Inv)) / 100.0;
    }

    /// <summary>Processes started with a marker variable in their environment, even if they left the tree (Linux daemons).</summary>
    public static List<int> WithMarker(string marker)
    {
        var found = new List<int>();
        if (!OperatingSystem.IsLinux()) return found;
        byte[] want = System.Text.Encoding.ASCII.GetBytes(marker);
        foreach (int pid in LinuxPids())
        {
            if (pid == Environment.ProcessId) continue;
            try { if (File.ReadAllBytes($"/proc/{pid}/environ").AsSpan().IndexOf(want) >= 0) found.Add(pid); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return found;
    }

    // ------------------------------------------------------------ per platform

    private static Dictionary<int, Row> Snapshot() =>
        OperatingSystem.IsLinux() ? Linux() : OperatingSystem.IsWindows() ? Windows() : Ps();

    private static IEnumerable<int> LinuxPids() =>
        Directory.EnumerateDirectories("/proc").Select(d => int.TryParse(Path.GetFileName(d), out int p) ? p : 0).Where(p => p > 0);

    /// <summary>The fields of a /proc stat file after the command name: [0] is the state, [1] the parent pid.</summary>
    private static string[]? StatFields(string path)
    {
        try
        {
            string s = File.ReadAllText(path);
            var f = s[(s.LastIndexOf(')') + 2)..].Split(' ');
            return f.Length > 21 ? f : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static Dictionary<int, Row> Linux()
    {
        var all = new Dictionary<int, Row>();
        foreach (int pid in LinuxPids())
            if (StatFields($"/proc/{pid}/stat") is { } f && f[0] != "Z")
                // own time plus that of children it has already waited for: short-lived helpers count too
                all[pid] = new Row(pid, int.Parse(f[1], Inv), (long.Parse(f[11], Inv) + long.Parse(f[12], Inv) + long.Parse(f[13], Inv) + long.Parse(f[14], Inv)) / 100.0,
                                   long.Parse(f[21], Inv) * (double)Environment.SystemPageSize, int.Parse(f[17], Inv));
        return all;
    }

    /// <summary>Memory with shared pages split between the processes that share them, when readable.</summary>
    private static double? Pss(int pid)
    {
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            foreach (var line in File.ReadLines($"/proc/{pid}/smaps_rollup"))
                if (line.StartsWith("Pss:")) return double.Parse(line[4..].Replace("kB", "").Trim(), Inv) * 1024;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return null;
    }

    private static (double Read, double Write) Io(int pid)
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                double r = 0, w = 0;
                foreach (var line in File.ReadLines($"/proc/{pid}/io"))
                    if (line.StartsWith("read_bytes:")) r = double.Parse(line[11..], Inv);
                    else if (line.StartsWith("write_bytes:")) w = double.Parse(line[12..], Inv);
                return (r, w);
            }
            if (OperatingSystem.IsWindows())
            {
                using var p = Process.GetProcessById(pid);
                if (GetProcessIoCounters(p.Handle, out var c)) return (c.ReadBytes, c.WriteBytes);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or Win32Exception) { }
        return (0, 0);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters { public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes; }
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessIoCounters(IntPtr process, out IoCounters counters);

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo { public nint ExitStatus, Peb, Affinity, Priority, Pid, Parent; }
    [LibraryImport("ntdll.dll")]
    private static partial int NtQueryInformationProcess(IntPtr process, int cls, out BasicInfo info, int size, out int returned);

    private static Dictionary<int, Row> Windows()
    {
        var all = new Dictionary<int, Row>();
        foreach (var p in Process.GetProcesses())
            using (p)
            {
                try
                {
                    int parent = NtQueryInformationProcess(p.Handle, 0, out var bi, Marshal.SizeOf<BasicInfo>(), out _) >= 0 ? (int)bi.Parent : 0;
                    all[p.Id] = new Row(p.Id, parent, p.TotalProcessorTime.TotalSeconds, p.WorkingSet64, p.Threads.Count, p.StartTime.ToFileTimeUtc());
                }
                catch (Exception e) when (e is Win32Exception or InvalidOperationException or NotSupportedException) { }   // protected system process, or just ended
            }
        return all;
    }

    /// <summary>macOS (and other Unix systems): ps lists everything in one call.</summary>
    private static Dictionary<int, Row> Ps()
    {
        var all = new Dictionary<int, Row>();
        foreach (var line in Capture("ps", "-axo", "pid=,ppid=,rss=,time=").Out.Split('\n'))
        {
            var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 4 || !int.TryParse(f[0], out int pid) || !int.TryParse(f[1], out int parent)) continue;
            all[pid] = new Row(pid, parent, PsTime(f[3]), double.Parse(f[2], Inv) * 1024, 0);
        }
        return all;
    }

    /// <summary>"[days-][hours:]minutes:seconds.hundredths" to seconds.</summary>
    internal static double PsTime(string s)
    {
        double days = 0;
        if (s.IndexOf('-') is var d and > 0) { days = double.Parse(s[..d], Inv); s = s[(d + 1)..]; }
        return days * 86400 + s.Split(':').Aggregate(0.0, (acc, part) => acc * 60 + double.Parse(part, Inv));
    }

    /// <summary>Runs a helper program to its end. Code is -1 when it cannot be started.</summary>
    public static (int Code, string Out, string Err) Capture(string exe, params string[] args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
            var err = p.StandardError.ReadToEndAsync();
            string o = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return (p.ExitCode, o, err.Result);
        }
        catch (Win32Exception e) { return (-1, "", e.Message); }
    }
}
