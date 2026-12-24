using System.Globalization;
using System.Runtime.InteropServices;

namespace MemBench;

/// <summary>Whole-machine activity between two moments, from the operating system's own counters.</summary>
internal static partial class SysMon
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static readonly MetricDef[] Defs =
    [
        new("sys_cpu", "Machine", "CPU in use", "cores", false, "all programs together"),
        new("sys_mem", "Machine", "Memory in use", "MiB", false, "RAM that is not available to other programs"),
        new("sys_disk_read", "Machine", "Disk reads", "MB/s", false, "all disks"),
        new("sys_disk_write", "Machine", "Disk writes", "MB/s", false, "all disks"),
        new("sys_net", "Machine", "Network traffic", "MB/s", false, "all network cards, in and out, without loopback"),
        new("sys_ctx", "Machine", "Context switches", "per second", false, "how often the CPUs change between threads"),
        new("sys_psi_cpu", "Machine", "Waiting for CPU", "% of time", false, "share of time in which some task waited for a CPU (Linux pressure)"),
        new("sys_psi_mem", "Machine", "Waiting for memory", "% of time", false, "share of time in which some task waited for memory (Linux pressure)"),
        new("sys_psi_io", "Machine", "Waiting for disk", "% of time", false, "share of time in which some task waited for I/O (Linux pressure)"),
        new("sys_temp", "Machine", "CPU temperature", "°C", false, "CPU package sensor"),
    ];

    /// <summary>Counters at one moment; NaN where this system does not offer them.</summary>
    public sealed class Reading
    {
        public long At = System.Diagnostics.Stopwatch.GetTimestamp();
        public double CpuSeconds = double.NaN, MemUsed = double.NaN, DiskRead = double.NaN, DiskWrite = double.NaN, Net = double.NaN,
                      Ctx = double.NaN, PsiCpu = double.NaN, PsiMem = double.NaN, PsiIo = double.NaN, Temp = double.NaN;
    }

    public static Reading Read()
    {
        var r = new Reading();
        try
        {
            if (OperatingSystem.IsLinux()) Linux(r);
            else if (OperatingSystem.IsWindows()) Windows(r);
            else if (OperatingSystem.IsMacOS()) Mac(r);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or EntryPointNotFoundException or DllNotFoundException) { }
        return r;
    }

    /// <summary>Rates between two readings, in the order of <see cref="Defs"/>.</summary>
    public static double[] Between(Reading a, Reading b)
    {
        double dt = System.Diagnostics.Stopwatch.GetElapsedTime(a.At, b.At).TotalSeconds;
        double R(double x, double y, double scale = 1) => (y - x) / dt * scale;
        return
        [
            R(a.CpuSeconds, b.CpuSeconds), b.MemUsed / (1 << 20), R(a.DiskRead, b.DiskRead, 1e-6), R(a.DiskWrite, b.DiskWrite, 1e-6), R(a.Net, b.Net, 1e-6), R(a.Ctx, b.Ctx),
            R(a.PsiCpu, b.PsiCpu, 1e-4), R(a.PsiMem, b.PsiMem, 1e-4), R(a.PsiIo, b.PsiIo, 1e-4), b.Temp,   // pressure counters are microseconds: 1e-6 s * 100%
        ];
    }

    private static void Linux(Reading r)
    {
        foreach (var line in File.ReadLines("/proc/stat"))
        {
            if (line.StartsWith("cpu "))
            {
                var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(x => double.Parse(x, Inv)).ToArray();
                r.CpuSeconds = (f[0] + f[1] + f[2] + f[5] + f[6] + (f.Length > 7 ? f[7] : 0)) / 100;   // user, nice, system, irq, softirq, steal
            }
            else if (line.StartsWith("ctxt ")) { r.Ctx = double.Parse(line[5..], Inv); break; }
        }
        double total = 0, avail = 0;
        foreach (var line in File.ReadLines("/proc/meminfo"))
        {
            if (line.StartsWith("MemTotal:")) total = Kb(line);
            else if (line.StartsWith("MemAvailable:")) { avail = Kb(line); break; }
        }
        r.MemUsed = total - avail;
        static double Kb(string l) => double.Parse(l.Split(':')[1].Replace("kB", "").Trim(), Inv) * 1024;

        double rd = 0, wr = 0;
        foreach (var line in File.ReadLines("/proc/diskstats"))
        {
            var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            // whole physical disks only: partitions and device-mapper/loop layers would count the same bytes again
            if (f.Length < 10 || f[2].StartsWith("loop") || f[2].StartsWith("ram") || f[2].StartsWith("zram") || f[2].StartsWith("dm-") || f[2].StartsWith("md") || !Directory.Exists($"/sys/block/{f[2]}")) continue;
            rd += double.Parse(f[5], Inv) * 512; wr += double.Parse(f[9], Inv) * 512;
        }
        r.DiskRead = rd; r.DiskWrite = wr;

        double net = 0;
        foreach (var line in File.ReadLines("/proc/net/dev").Skip(2))
        {
            int c = line.IndexOf(':');
            string name = line[..c].Trim();
            if (!Directory.Exists($"/sys/class/net/{name}/device")) continue;   // real cards: bridges and veth pairs repeat their traffic
            var f = line[(c + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            net += double.Parse(f[0], Inv) + double.Parse(f[8], Inv);
        }
        r.Net = net;
        r.PsiCpu = Psi("cpu"); r.PsiMem = Psi("memory"); r.PsiIo = Psi("io");
        r.Temp = Temperature();
    }

    private static double Psi(string what)
    {
        try
        {
            string s = File.ReadLines($"/proc/pressure/{what}").First();
            return double.Parse(s[(s.LastIndexOf('=') + 1)..], Inv);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { return double.NaN; }   // kernel without PSI
    }

    private static readonly Lazy<string?> s_sensor = new(() =>
    {
        try
        {
            foreach (var d in Directory.EnumerateDirectories("/sys/class/hwmon"))
                if (File.Exists($"{d}/name") && File.ReadAllText($"{d}/name").Trim() is "coretemp" or "k10temp" or "zenpower" or "cpu_thermal" && File.Exists($"{d}/temp1_input"))
                    return $"{d}/temp1_input";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return null;
    });

    private static double Temperature()
    {
        try { return s_sensor.Value is { } f ? double.Parse(File.ReadAllText(f), Inv) / 1000 : double.NaN; }
        catch (IOException) { return double.NaN; }
    }

    // ------------------------------------------------------------ Windows

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemTimes(out long idle, out long kernel, out long user);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemStatus { public uint Length, Load; public ulong Total, Avail, TotalPage, AvailPage, TotalVirtual, AvailVirtual, AvailExtended; }
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MemStatus m);

    private static void Windows(Reading r)
    {
        if (GetSystemTimes(out long idle, out long kernel, out long user)) r.CpuSeconds = (kernel + user - idle) / 1e7;   // kernel time includes idle time
        var m = new MemStatus { Length = (uint)Marshal.SizeOf<MemStatus>() };
        if (GlobalMemoryStatusEx(ref m)) r.MemUsed = m.Total - m.Avail;
    }

    // ------------------------------------------------------------ macOS

    [LibraryImport("libSystem.dylib")] private static partial uint mach_host_self();
    [LibraryImport("libSystem.dylib")] private static partial int host_statistics(uint host, int flavor, [Out] uint[] info, ref uint count);

    private static void Mac(Reading r)
    {
        var ticks = new uint[4];   // user, system, idle, nice in 1/100 s
        uint n = 4;
        if (host_statistics(mach_host_self(), 3, ticks, ref n) == 0) r.CpuSeconds = ((double)ticks[0] + ticks[1] + ticks[3]) / 100;
    }
}
