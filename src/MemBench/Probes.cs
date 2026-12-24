using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace MemBench;

/// <summary>One number a probe produces.</summary>
internal sealed record MetricDef(string Id, string Group, string Name, string Unit, bool HigherIsBetter, string What);

/// <summary>One short measurement of one part of the machine. Run returns one value per metric.</summary>
internal abstract class Probe
{
    public abstract MetricDef[] Metrics { get; }
    public abstract double[] Run(double seconds);

    /// <summary>Runs <paramref name="body"/> on n threads that start together; it gets a "keep going" check. Returns total units per second.</summary>
    protected static double Threads(int n, double seconds, Func<int, Func<bool>, double> body)
    {
        var units = new double[n];
        var times = new double[n];
        Exception? failed = null;
        using var gate = new Barrier(n);
        long limit = (long)(seconds * Stopwatch.Frequency);
        var threads = Enumerable.Range(0, n).Select(i =>
        {
            var t = new Thread(() =>
            {
                if (n == 1) Platform.PreferFastCores();
                gate.SignalAndWait();
                long start = Stopwatch.GetTimestamp();
                try { units[i] = body(i, () => Stopwatch.GetTimestamp() - start < limit); }
                catch (Exception e) { failed = e; }
                times[i] = Stopwatch.GetElapsedTime(start).TotalSeconds;
            }) { IsBackground = true, Name = $"probe-{i}" };
            t.Start();
            return t;
        }).ToArray();
        foreach (var t in threads) t.Join();
        if (failed != null) throw new IOException(failed.Message, failed);
        // each thread's own rate: one that the scheduler kept waiting at the end must not stretch the others' time
        return units.Zip(times, (u, t) => u / Math.Max(t, 1e-9)).Sum();
    }
}

/// <summary>All probes and the memory and test file they share.</summary>
internal sealed unsafe class ProbeSet : IDisposable
{
    public readonly List<Probe> Probes = [];
    public readonly List<string> Notes = [];
    private readonly long _bytes;
    private readonly byte* _mem;
    private readonly DiskFile? _disk;

    public string Buffer => MemServe.Util.Sizes.Human(_bytes);
    public string? DiskPath => _disk?.Path;

    public ProbeSet(string dir)
    {
        // well beyond the CPU caches, but never more than a small part of the RAM that is free
        long available = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        _bytes = Math.Clamp(available / 16, 32L << 20, 256L << 20) & ~((1L << 21) - 1);
        _mem = (byte*)NativeMemory.AlignedAlloc((nuint)_bytes, 1 << 21);
        new Random(1).NextBytes(new Span<byte>(_mem, (int)_bytes));

        int cpus = Environment.ProcessorCount;
        Probes.Add(new ComputeProbe(1));
        if (cpus > 1) Probes.Add(new ComputeProbe(cpus));
        if (AesGcm.IsSupported) Probes.Add(new AesProbe());
        Probes.Add(new DeflateProbe());
        Probes.Add(new MemoryReadProbe(_mem, _bytes));
        Probes.Add(new MemoryCopyProbe(_mem, _bytes, cpus));
        Probes.Add(new MemoryLatencyProbe(_bytes));
        Probes.Add(new WakeProbe());
        Probes.Add(new HandoffProbe());
        Probes.Add(new LoopbackStreamProbe());
        Probes.Add(new LoopbackPingProbe());
        try
        {
            _disk = DiskFile.Create(System.IO.Path.Combine(dir, "disk-test.tmp"), Notes);
            Probes.Add(new DiskWriteProbe(_disk));
            Probes.Add(new DiskReadProbe(_disk));
            Probes.Add(new DiskRandomProbe(_disk));
            Probes.Add(new DiskLatencyProbe(_disk));
            Probes.Add(new DiskCommitProbe(_disk));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Notes.Add($"disk tests skipped: {e.Message}"); }
    }

    public void Dispose()
    {
        _disk?.Dispose();
        foreach (var p in Probes.OfType<IDisposable>()) p.Dispose();
        NativeMemory.AlignedFree(_mem);
    }
}

// ---------------------------------------------------------------- CPU

internal sealed class ComputeProbe(int threads) : Probe
{
    private static double s_sink;
    public override MetricDef[] Metrics { get; } =
    [
        threads == 1 ? new("cpu_1", "CPU", "Compute, 1 thread", "Mops/s", true, "integer and floating-point maths that stays inside one core")
                     : new("cpu_all", "CPU", "Compute, all threads", "Mops/s", true, $"the same maths on all {threads} logical CPUs at once"),
    ];

    public override double[] Run(double seconds) => [Threads(threads, seconds, (i, go) =>
    {
        double ops = 0;
        ulong x = 88172645463325252UL + (ulong)i;
        double acc = 0;
        while (go()) { acc += Kernel(ref x, 20_000); ops += 20_000; }
        Volatile.Write(ref s_sink, acc);
        return ops;
    }) / 1e6];

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static double Kernel(ref ulong state, int n)
    {
        ulong x = state;
        double f = 1.0;
        for (int i = 0; i < n; i++)
        {
            x ^= x << 13; x ^= x >> 7; x ^= x << 17;      // integer
            f = f * 0.999999 + (x & 0xffff) * 1e-5;       // floating point
            if ((x & 63) == 0) f = Math.Sqrt(f + 1);      // a branch that is hard to predict
        }
        state = x;
        return f;
    }
}

internal sealed class AesProbe : Probe
{
    public override MetricDef[] Metrics { get; } = [new("aes", "CPU", "AES-256-GCM, 1 thread", "GB/s", true, "encrypting 16 KB blocks, as TLS and disk encryption do")];

    public override double[] Run(double seconds) => [Threads(1, seconds, (_, go) =>
    {
        using var aes = new AesGcm(new byte[32], 16);
        byte[] plain = new byte[16384], cipher = new byte[16384], nonce = new byte[12], tag = new byte[16];
        double bytes = 0;
        while (go())
            for (int k = 0; k < 16; k++) { aes.Encrypt(nonce, plain, cipher, tag); bytes += plain.Length; }
        return bytes;
    }) / 1e9];
}

internal sealed class DeflateProbe : Probe
{
    private readonly byte[] _text = Text();
    public override MetricDef[] Metrics { get; } = [new("deflate", "CPU", "Deflate compression, 1 thread", "MB/s", true, "compressing text-like data: branches and table lookups in the CPU caches")];

    private static byte[] Text()
    {
        string[] words = ["server", "client", "request", "error", "GET", "200", "connection", "timeout", "/api/v1/items", "user", "ok", "latency"];
        var r = new Random(7);
        var sb = new System.Text.StringBuilder();
        while (sb.Length < 256 << 10) sb.Append(words[r.Next(words.Length)]).Append(r.Next(10) == 0 ? r.Next(100000).ToString() : "").Append(' ');
        return System.Text.Encoding.ASCII.GetBytes(sb.ToString());
    }

    public override double[] Run(double seconds) => [Threads(1, seconds, (_, go) =>
    {
        double bytes = 0;
        using var sink = new MemoryStream(_text.Length);
        while (go())
        {
            sink.SetLength(0);
            using (var z = new DeflateStream(sink, CompressionLevel.Fastest, leaveOpen: true)) z.Write(_text);
            bytes += _text.Length;
        }
        return bytes;
    }) / 1e6];
}

// ---------------------------------------------------------------- memory

internal sealed unsafe class MemoryReadProbe(byte* mem, long size) : Probe
{
    private static ulong s_sink;
    public override MetricDef[] Metrics { get; } = [new("mem_read", "Memory", "Memory read, 1 thread", "GB/s", true, "reading a block much larger than the CPU caches")];

    public override double[] Run(double seconds) => [Threads(1, seconds, (_, go) =>
    {
        const int chunk = 1 << 20;
        double bytes = 0;
        ulong acc = 0;
        for (long off = 0; go(); off = off + 2 * chunk <= size ? off + chunk : 0) { acc ^= Sum(mem + off, chunk); bytes += chunk; }
        Volatile.Write(ref s_sink, acc);
        return bytes;
    }) / 1e9];

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static ulong Sum(byte* p, int n)
    {
        Vector<ulong> a = default, b = default, c = default, d = default;
        int w = Vector<byte>.Count;
        for (int i = 0; i + 4 * w <= n; i += 4 * w)
        {
            a ^= Unsafe.ReadUnaligned<Vector<ulong>>(p + i);
            b ^= Unsafe.ReadUnaligned<Vector<ulong>>(p + i + w);
            c ^= Unsafe.ReadUnaligned<Vector<ulong>>(p + i + 2 * w);
            d ^= Unsafe.ReadUnaligned<Vector<ulong>>(p + i + 3 * w);
        }
        return Vector.Sum(a ^ b ^ c ^ d);
    }
}

internal sealed unsafe class MemoryCopyProbe(byte* mem, long size, int threads) : Probe
{
    public override MetricDef[] Metrics { get; } = [new("mem_copy", "Memory", "Memory copy, all threads", "GB/s", true, "all CPUs copying at once: the memory bandwidth of the whole machine (bytes copied)")];

    public override double[] Run(double seconds)
    {
        long part = size / threads & ~4095L, half = part / 2;
        return [Threads(threads, seconds, (i, go) =>
        {
            byte* from = mem + i * part, to = from + half;
            double bytes = 0;
            while (go())
                for (long off = 0; off + (256 << 10) <= half; off += 256 << 10) { System.Buffer.MemoryCopy(from + off, to + off, 256 << 10, 256 << 10); bytes += 256 << 10; }
            return bytes;
        }) / 1e9];
    }
}

internal sealed unsafe class MemoryLatencyProbe : Probe, IDisposable
{
    private readonly int* _next;
    private readonly int _slots;
    private int _at;
    public override MetricDef[] Metrics { get; } = [new("mem_latency", "Memory", "Memory latency", "ns", false, "following pointers to random places in RAM, one after another")];

    /// <summary>One cycle through every cache line in random order, so the CPU cannot predict or prefetch the next one.</summary>
    public MemoryLatencyProbe(long size)
    {
        _slots = (int)(size / 64);
        _next = (int*)NativeMemory.AlignedAlloc((nuint)size, 1 << 21);
        var order = new int[_slots];
        for (int i = 0; i < _slots; i++) order[i] = i;
        new Random(3).Shuffle(order);
        for (int i = 0; i < _slots; i++) _next[(long)order[i] * 16] = order[(i + 1) % _slots];
    }

    public override double[] Run(double seconds) => [1e9 / Threads(1, seconds, (_, go) =>
    {
        double steps = 0;
        while (go()) { _at = Chase(_next, _at, 4096); steps += 4096; }
        return steps;
    })];

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static int Chase(int* next, int at, int n)
    {
        for (int i = 0; i < n; i++) at = next[(long)at * 16];
        return at;
    }

    public void Dispose() => NativeMemory.AlignedFree(_next);
}

// ---------------------------------------------------------------- responsiveness

/// <summary>Latency samples to percentiles in microseconds.</summary>
internal static class Lat
{
    public static double[] Us(List<long> ticks, params double[] q)
    {
        var s = ticks.Select(t => t * 1e6 / Stopwatch.Frequency).Order().ToArray();
        return q.Select(x => Stat.Quantile(s, x)).ToArray();
    }
}

internal sealed class WakeProbe : Probe
{
    public override MetricDef[] Metrics { get; } =
    [
        new("wake_p50", "Responsiveness", "Wake-up delay, median", "µs", false, "how late a thread wakes from a 1 ms sleep: what interactive and real-time work feels"),
        new("wake_p99", "Responsiveness", "Wake-up delay, 99th percentile", "µs", false, "the slowest 1% of those wake-ups"),
    ];

    public override double[] Run(double seconds)
    {
        var late = new List<long>(1024);
        Threads(1, seconds, (_, go) =>
        {
            long want = Stopwatch.Frequency / 1000;
            while (go()) { long t = Stopwatch.GetTimestamp(); Thread.Sleep(1); late.Add(Math.Max(0, Stopwatch.GetTimestamp() - t - want)); }
            return 1;
        });
        return Lat.Us(late, 0.5, 0.99);
    }
}

internal sealed class HandoffProbe : Probe
{
    public override MetricDef[] Metrics { get; } = [new("handoff", "Responsiveness", "Thread hand-off", "µs", false, "waking another thread and waiting for its answer (two context switches)")];

    public override double[] Run(double seconds)
    {
        using var ping = new AutoResetEvent(false);
        using var pong = new AutoResetEvent(false);
        bool stop = false;
        var other = new Thread(() => { Platform.PreferFastCores(); while (true) { ping.WaitOne(); if (Volatile.Read(ref stop)) return; pong.Set(); } }) { IsBackground = true };
        other.Start();
        var trips = new List<long>(1 << 16);
        Threads(1, seconds, (_, go) =>
        {
            while (go()) { long t = Stopwatch.GetTimestamp(); ping.Set(); pong.WaitOne(); trips.Add(Stopwatch.GetTimestamp() - t); }
            return 1;
        });
        Volatile.Write(ref stop, true);
        ping.Set();
        other.Join();
        return Lat.Us(trips, 0.5);
    }
}

// ---------------------------------------------------------------- loopback network

internal abstract class LoopbackProbe : Probe
{
    protected static (Socket Client, Socket Server) Pair()
    {
        using var l = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        l.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        l.Listen(1);
        var c = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        c.Connect(l.LocalEndPoint!);
        var s = l.Accept();
        s.NoDelay = true;
        return (c, s);
    }
}

internal sealed class LoopbackStreamProbe : LoopbackProbe
{
    public override MetricDef[] Metrics { get; } = [new("net_stream", "Network stack", "Loopback TCP, 1 stream", "Gb/s", true, "one TCP connection inside this machine, copying like an ordinary program (no network card involved)")];

    public override double[] Run(double seconds)
    {
        var (c, s) = Pair();
        using (c) using (s)
        {
            var sender = new Thread(() =>
            {
                Platform.PreferFastCores();
                var buf = new byte[256 << 10];
                try { while (true) s.Send(buf); } catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
            }) { IsBackground = true };
            sender.Start();
            double rate = Threads(1, seconds, (_, go) =>
            {
                var buf = new byte[256 << 10];
                double bytes = 0;
                while (go()) { int n = c.Receive(buf); if (n <= 0) break; bytes += n; }
                return bytes;
            });
            c.LingerState = new LingerOption(true, 0);
            c.Close();
            sender.Join(2000);
            return [rate * 8 / 1e9];
        }
    }
}

internal sealed class LoopbackPingProbe : LoopbackProbe
{
    public override MetricDef[] Metrics { get; } =
    [
        new("net_rtt_p50", "Network stack", "Loopback TCP round trip, median", "µs", false, "a 64-byte request and its answer over loopback TCP"),
        new("net_rtt_p99", "Network stack", "Loopback TCP round trip, 99th percentile", "µs", false, "the slowest 1% of those round trips"),
    ];

    public override double[] Run(double seconds)
    {
        var (c, s) = Pair();
        using (c) using (s)
        {
            var echo = new Thread(() =>
            {
                Platform.PreferFastCores();
                var buf = new byte[64];
                try { while (true) { int n = s.Receive(buf); if (n <= 0) return; s.Send(buf, 0, n, SocketFlags.None); } }
                catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
            }) { IsBackground = true };
            echo.Start();
            var trips = new List<long>(1 << 16);
            Threads(1, seconds, (_, go) =>
            {
                var buf = new byte[64];
                while (go())
                {
                    long t = Stopwatch.GetTimestamp();
                    c.Send(buf);
                    for (int got = 0; got < buf.Length;) { int n = c.Receive(buf, got, buf.Length - got, SocketFlags.None); if (n <= 0) return 1; got += n; }
                    trips.Add(Stopwatch.GetTimestamp() - t);
                }
                return 1;
            });
            c.Close();
            echo.Join(2000);
            return Lat.Us(trips, 0.5, 0.99);
        }
    }
}

// ---------------------------------------------------------------- disk

/// <summary>A 512 MB file of random bytes in the results folder, opened past the OS cache where the platform allows it.</summary>
internal sealed unsafe class DiskFile : IDisposable
{
    public const long Size = 512L << 20;
    public const int Block = 1 << 20;
    public readonly string Path;
    public readonly SafeFileHandle Handle;
    public readonly byte* Pattern;   // one aligned block of random bytes to write

    private DiskFile(string path, SafeFileHandle h, byte* pattern) { Path = path; Handle = h; Pattern = pattern; }

    public static DiskFile Create(string path, List<string> notes)
    {
        string dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!;
        long free = new DriveInfo(OperatingSystem.IsWindows() ? System.IO.Path.GetPathRoot(dir)! : dir).AvailableFreeSpace;
        if (free < 4 * Size) throw new IOException($"only {MemServe.Util.Sizes.Human(free)} free in {dir} (needs {MemServe.Util.Sizes.Human(4 * Size)})");
        byte* pattern = (byte*)NativeMemory.AlignedAlloc(Block, 4096);
        RandomNumberGenerator.Fill(new Span<byte>(pattern, Block));
        SafeFileHandle? h = null;
        try
        {
            h = Open(path, notes);
            for (long off = 0; off < Size; off += Block) RandomAccess.Write(h, new ReadOnlySpan<byte>(pattern, Block), off);
            RandomAccess.FlushToDisk(h);
            return new DiskFile(path, h, pattern);
        }
        catch
        {
            h?.Dispose();
            NativeMemory.AlignedFree(pattern);
            try { File.Delete(path); } catch (IOException) { }
            throw;
        }
    }

    private static SafeFileHandle Open(string path, List<string> notes)
    {
        const FileOptions NoBuffering = (FileOptions)0x20000000;
        if (OperatingSystem.IsWindows())
            return File.OpenHandle(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, NoBuffering);
        if (OperatingSystem.IsLinux())
        {
            int fd = MemServe.Native.Libc.OpenMode(path, 2 | MemServe.Native.Libc.O_CREAT | MemServe.Native.Libc.O_DIRECT | MemServe.Native.Libc.O_CLOEXEC, 0x180);
            if (fd >= 0) return new SafeFileHandle(fd, ownsHandle: true);
            notes.Add("this file system has no direct I/O: the disk numbers include the page cache");
        }
        var h = File.OpenHandle(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
        // macOS: F_NOCACHE keeps this file out of the page cache
        if (OperatingSystem.IsMacOS() && Platform.MacNoCache((int)h.DangerousGetHandle()) != 0)
            notes.Add("F_NOCACHE failed: the disk numbers include the file cache");
        return h;
    }

    public void Dispose()
    {
        Handle.Dispose();
        NativeMemory.AlignedFree(Pattern);
        try { File.Delete(Path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

internal abstract unsafe class DiskProbe(DiskFile file) : Probe
{
    protected readonly DiskFile File = file;

    /// <summary>Random 4 KB reads by one thread with its own aligned buffer; latencies go to <paramref name="lat"/>.</summary>
    protected double RandomReads(int seed, Func<bool> go, List<long>? lat)
    {
        byte* buf = (byte*)NativeMemory.AlignedAlloc(4096, 4096);
        try
        {
            var rnd = new Random(unchecked(seed * 7919 + Environment.TickCount));
            double n = 0;
            while (go())
            {
                long off = rnd.NextInt64(DiskFile.Size / 4096) * 4096, t = Stopwatch.GetTimestamp();
                RandomAccess.Read(File.Handle, new Span<byte>(buf, 4096), off);
                lat?.Add(Stopwatch.GetTimestamp() - t);
                n++;
            }
            return n;
        }
        finally { NativeMemory.AlignedFree(buf); }
    }
}

internal sealed unsafe class DiskWriteProbe(DiskFile file) : DiskProbe(file)
{
    public override MetricDef[] Metrics { get; } = [new("disk_write", "Disk", "Disk write, sequential", "MB/s", true, "1 MB blocks past the file cache, at most 256 MB per measurement to spare the SSD")];

    public override double[] Run(double seconds) => [Threads(1, seconds, (_, go) =>
    {
        long off = 0;
        for (; off < 256L << 20 && go(); off += DiskFile.Block) RandomAccess.Write(File.Handle, new ReadOnlySpan<byte>(File.Pattern, DiskFile.Block), off);
        RandomAccess.FlushToDisk(File.Handle);
        return off;
    }) / 1e6];
}

internal sealed unsafe class DiskReadProbe(DiskFile file) : DiskProbe(file)
{
    public override MetricDef[] Metrics { get; } = [new("disk_read", "Disk", "Disk read, sequential", "MB/s", true, "4 threads reading 1 MB blocks past the file cache")];

    public override double[] Run(double seconds) => [Threads(4, seconds, (i, go) =>
    {
        byte* buf = (byte*)NativeMemory.AlignedAlloc(DiskFile.Block, 4096);
        try
        {
            double bytes = 0;
            for (long k = i; go(); k += 4) bytes += RandomAccess.Read(File.Handle, new Span<byte>(buf, DiskFile.Block), k * DiskFile.Block % DiskFile.Size);
            return bytes;
        }
        finally { NativeMemory.AlignedFree(buf); }
    }) / 1e6];
}

internal sealed class DiskRandomProbe(DiskFile file) : DiskProbe(file)
{
    public override MetricDef[] Metrics { get; } = [new("disk_iops", "Disk", "Disk random 4K reads, 16 threads", "IOPS", true, "small reads from random places: databases, starting programs")];
    public override double[] Run(double seconds) => [Threads(16, seconds, (i, go) => RandomReads(i, go, null))];
}

internal sealed class DiskLatencyProbe(DiskFile file) : DiskProbe(file)
{
    public override MetricDef[] Metrics { get; } =
    [
        new("disk_lat_p50", "Disk", "Disk 4K read latency, median", "µs", false, "one small read at a time"),
        new("disk_lat_p99", "Disk", "Disk 4K read latency, 99th percentile", "µs", false, "the slowest 1% of those reads"),
    ];

    public override double[] Run(double seconds)
    {
        var lat = new List<long>(1 << 14);
        Threads(1, seconds, (i, go) => RandomReads(i, go, lat));
        return Lat.Us(lat, 0.5, 0.99);
    }
}

internal sealed unsafe class DiskCommitProbe(DiskFile file) : DiskProbe(file)
{
    public override MetricDef[] Metrics { get; } = [new("disk_commit", "Disk", "Disk commit (4K write + flush)", "µs", false, "median time until a small write is really on the disk: what a database waits for on commit")];

    public override double[] Run(double seconds)
    {
        var lat = new List<long>(1 << 12);
        Threads(1, seconds, (_, go) =>
        {
            long off = 0;
            while (go())
            {
                long t = Stopwatch.GetTimestamp();
                RandomAccess.Write(File.Handle, new ReadOnlySpan<byte>(File.Pattern, 4096), off);
                RandomAccess.FlushToDisk(File.Handle);
                lat.Add(Stopwatch.GetTimestamp() - t);
                off = (off + 4096) % (64L << 20);
            }
            return 1;
        });
        return Lat.Us(lat, 0.5);
    }
}
