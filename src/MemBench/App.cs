using System.ComponentModel;
using System.Diagnostics;

namespace MemBench;

/// <summary>The application whose effect on the machine is measured: it can be switched on and off again and again.</summary>
internal abstract class App : IDisposable
{
    public abstract string Describe { get; }
    /// <summary>What "off" means, for the report.</summary>
    public abstract string OffState { get; }
    public readonly List<string> Notes = [];

    /// <summary>Switches the app on. Also called when it is on already: there must still be only one copy of it.</summary>
    public abstract void On();
    public abstract void Off();
    /// <summary>Throws when the app is no longer doing its work.</summary>
    public virtual void Check() { }
    public abstract Usage? Measure();
    public virtual void Dispose() { }

    /// <summary>"pid:123", "container:name", or a command with its arguments.</summary>
    public static App Create(string[] target, string logDir)
    {
        if (target.Length == 1 && target[0].StartsWith("pid:", StringComparison.OrdinalIgnoreCase))
            return int.TryParse(target[0].AsSpan(4), out int pid) && pid > 0 ? new RunningApp(pid) : throw new ArgumentException($"'{target[0]}' is not a process id: use pid:1234");
        if (target.Length == 1 && target[0].StartsWith("container:", StringComparison.OrdinalIgnoreCase))
            return new ContainerApp(target[0][10..]);
        return new CommandApp(target, Path.Combine(logDir, "app.log"));
    }
}

/// <summary>A command that membench starts for every "on" phase and ends afterwards. Short commands are repeated.</summary>
internal sealed class CommandApp : App
{
    private const int QuickExits = 3;
    private readonly string[] _command;
    private readonly StreamWriter _log;
    private readonly string _marker = "MEMBENCH_APP=" + Guid.NewGuid().ToString("N");
    private readonly object _gate = new();
    private Process? _p;
    private WindowsJob? _job;   // of this "on" phase
    private bool _on, _disposed;
    private int _failures, _restarts;
    private string? _error;
    private Stopwatch _ran = new();

    public CommandApp(string[] command, string logFile)
    {
        _command = command;
        _log = new StreamWriter(logFile) { AutoFlush = true };
    }

    public override string Describe => string.Join(' ', _command.Select(a => a.Contains(' ') && _command.Length > 1 ? $"\"{a}\"" : a));
    public override string OffState => "not running";

    public override void On()
    {
        // rounds alternate (off-on, on-off), so "on" can follow "on": start afresh, never a second copy next to the first
        Off();
        lock (_gate) { if (_disposed) return; _on = true; _failures = 0; _error = null; _job = WindowsJob.Create(); Start(); }
    }

    private void Start()
    {
        ProcessStartInfo psi;
        // one argument with spaces is a command line for the shell; separate arguments are run directly
        if (_command.Length == 1 && _command[0].Contains(' '))
        {
            psi = new ProcessStartInfo(OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh");
            if (OperatingSystem.IsWindows()) psi.Arguments = $"/s /c \"{_command[0]}\"";
            else { psi.ArgumentList.Add("-c"); psi.ArgumentList.Add(_command[0]); }
        }
        else
        {
            psi = new ProcessStartInfo(_command[0]);
            foreach (var a in _command.Skip(1)) psi.ArgumentList.Add(a);
        }
        psi.UseShellExecute = false;
        psi.RedirectStandardOutput = psi.RedirectStandardError = psi.RedirectStandardInput = true;
        psi.Environment["MEMBENCH_APP"] = _marker[13..];
        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        p.OutputDataReceived += (_, e) => Log(e.Data);
        p.ErrorDataReceived += (_, e) => Log(e.Data);
        p.Exited += (_, _) => Exited(p);
        try { p.Start(); }
        catch (Win32Exception e) { throw new IOException($"cannot start '{_command[0]}': {e.Message}"); }
        _job?.Add(p);
        _ran = Stopwatch.StartNew();
        _p = p;
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
    }

    private void Log(string? line)
    {
        if (line == null) return;
        lock (_log) { try { _log.WriteLine(line); } catch (ObjectDisposedException) { } }
    }

    private void Exited(Process p)
    {
        lock (_gate)
        {
            if (!_on || p != _p) return;
            int code = p.ExitCode;
            if (code != 0 && ++_failures >= QuickExits) { _error = $"the app failed {QuickExits} times (exit code {code}); its output is in app.log"; return; }
            if (code == 0) _failures = 0;
            _restarts++;
            if (_ran.ElapsedMilliseconds < 50) Thread.Sleep(50);   // do not turn a trivial command into a fork storm
            p.Dispose();
            try { Start(); } catch (IOException e) { _error = e.Message; }
        }
    }

    public override void Check()
    {
        lock (_gate) if (_error != null) throw new IOException(_error);
    }

    public override Usage? Measure()
    {
        int pid;
        lock (_gate)
        {
            if (_p == null) return null;
            pid = _p.Id;
            if (_job?.Totals() is { } t)
                return Processes.Measure(_job.Pids()) with { CpuSeconds = t.Cpu, ReadBytes = t.Read, WriteBytes = t.Write };
        }
        var u = Processes.Measure(new[] { pid }.Concat(Processes.WithMarker(_marker)));
        return u with { CpuSeconds = u.CpuSeconds + Processes.EndedChildrenCpu() };
    }

    public override void Off()
    {
        Process? p;
        WindowsJob? job;
        lock (_gate) { _on = false; p = _p; _p = null; job = _job; _job = null; }
        job?.Dispose();
        if (p == null) return;
        var pids = new HashSet<int>(Processes.WithMarker(_marker));
        try { if (!p.HasExited) pids.UnionWith(Processes.Tree(p.Id)); } catch (InvalidOperationException) { }
        // ask first, so the app can clean up; then make sure
        foreach (int pid in pids) Platform.Terminate(pid);
        if (!OperatingSystem.IsWindows())
            for (var sw = Stopwatch.StartNew(); sw.Elapsed.TotalSeconds < 5 && (!p.HasExited || Processes.WithMarker(_marker).Count > 0 || (OperatingSystem.IsMacOS() && pids.Any(Platform.Exists)));) Thread.Sleep(50);
        try { p.Kill(entireProcessTree: true); } catch (Exception e) when (e is InvalidOperationException or Win32Exception or AggregateException) { }
        foreach (int pid in Processes.WithMarker(_marker).Concat(OperatingSystem.IsMacOS() ? pids.Where(Platform.Exists) : []).Distinct().ToList())   // macOS has no marker
            try { using var q = Process.GetProcessById(pid); q.Kill(); } catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception) { }
        p.WaitForExit(5000);
        p.Dispose();
    }

    public override void Dispose()
    {
        lock (_gate) { if (_disposed) return; _disposed = true; }
        Off();
        if (_restarts > 0) Notes.Add($"the command ended by itself and was started again {_restarts} time{(_restarts == 1 ? "" : "s")} to keep the load up");
        lock (_log) _log.Dispose();
    }
}

/// <summary>An app that is already running: frozen for the "off" phases and continued for the "on" phases.</summary>
internal sealed class RunningApp : App
{
    private readonly int _pid;
    private readonly string _name;
    private readonly DateTime _started;
    private readonly List<int> _frozen = [];
    private readonly object _gate = new();
    private bool _disposed;

    public RunningApp(int pid)
    {
        _pid = pid;
        try { using var p = Process.GetProcessById(pid); _name = p.ProcessName; _started = p.StartTime; }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { throw new ArgumentException($"there is no process {pid}"); }
        catch (Win32Exception) { throw new ArgumentException($"no permission to control process {pid}; run membench as its owner or as administrator"); }
        if (pid == 1 || Processes.Ancestors().Contains(pid)) throw new ArgumentException($"process {pid} ({_name}) runs membench itself, so it cannot be paused");
        if (!Platform.Freeze(pid, freeze: false)) throw new ArgumentException($"no permission to pause process {pid} ({_name}); run membench as its owner or as administrator");
    }

    public override string Describe => $"{_name} (process {_pid})";
    public override string OffState => "paused (it keeps its memory)";

    public override void Off()
    {
        lock (_gate)
        {
            if (_disposed) return;
            // parents first, and again until nothing new turned up: a process may start others while we go through the list
            for (int pass = 0; pass < 5; pass++)
            {
                var more = Processes.Tree(_pid).Except(_frozen).ToList();
                if (more.Count == 0) break;
                foreach (int pid in more) if (Platform.Freeze(pid, true)) _frozen.Add(pid);
            }
            if (_frozen.Count == 0) throw new IOException($"process {_pid} ({_name}) could not be paused or has ended");
        }
    }

    public override void On()
    {
        lock (_gate)
        {
            foreach (int pid in Enumerable.Reverse(_frozen)) Platform.Freeze(pid, false);   // children first
            _frozen.Clear();
        }
    }

    public override void Check()
    {
        try { using var p = Process.GetProcessById(_pid); if (p.StartTime == _started) return; }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { }
        throw new IOException($"process {_pid} ({_name}) has ended");
    }

    public override Usage? Measure() => Processes.Measure([_pid]);
    public override void Dispose() { lock (_gate) { _disposed = true; On(); } }   // always leave it running
}

/// <summary>A running Docker or Podman container: paused for the "off" phases.</summary>
internal sealed class ContainerApp : App
{
    private readonly string _name, _engine;
    private readonly string? _cgroup;
    private readonly object _gate = new();
    private bool _paused, _disposed;

    public ContainerApp(string name)
    {
        _name = name;
        if (name.Length == 0 || name.StartsWith('-')) throw new ArgumentException("use container:NAME with the name or id of a running container");
        string error = "";
        foreach (var engine in new[] { "docker", "podman" })
        {
            var (code, o, err) = Processes.Capture(engine, "inspect", "--type", "container", "--format", "{{.State.Running}} {{.State.Paused}} {{.State.Pid}}", name);
            if (code != 0) { if (code > 0) error = err.Trim(); continue; }
            var f = o.Trim().Split(' ');
            if (f[0] != "true") throw new ArgumentException($"container {name} is not running");
            if (f[1] == "true") throw new ArgumentException($"container {name} is already paused; unpause it first");
            _engine = engine;
            _cgroup = CgroupOf(f[2]);
            return;
        }
        throw new ArgumentException(error.Length > 0 ? error : "neither docker nor podman was found");
    }

    private static string? CgroupOf(string pid)
    {
        try
        {
            // cgroup v2: one line "0::/path"
            var line = File.ReadLines($"/proc/{pid}/cgroup").FirstOrDefault(l => l.StartsWith("0::"));
            return line != null && File.Exists($"/sys/fs/cgroup{line[3..]}/cpu.stat") ? $"/sys/fs/cgroup{line[3..]}" : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public override string Describe => $"{_engine} container {_name}";
    public override string OffState => "paused (it keeps its memory)";
    public override void Off() => Set(true);
    public override void On() => Set(false);

    private void Set(bool pause)
    {
        lock (_gate)
        {
            if (_paused == pause || (pause && _disposed)) return;
            var (code, _, err) = Processes.Capture(_engine, pause ? "pause" : "unpause", _name);
            if (code != 0) throw new IOException($"{_engine} {(pause ? "pause" : "unpause")} {_name}: {err.Trim()}");
            _paused = pause;
        }
    }

    public override void Check()
    {
        var (code, o, _) = Processes.Capture(_engine, "inspect", "--type", "container", "--format", "{{.State.Running}}", _name);
        if (code != 0 || o.Trim() != "true") throw new IOException($"container {_name} has stopped");
    }

    public override Usage? Measure()
    {
        if (_cgroup == null) return null;
        try
        {
            double cpu = 0, read = 0, write = 0, mem = 0, cache = 0;
            foreach (var l in File.ReadLines($"{_cgroup}/cpu.stat")) if (l.StartsWith("usage_usec ")) cpu = double.Parse(l[11..]) / 1e6;
            if (File.Exists($"{_cgroup}/memory.current")) mem = double.Parse(File.ReadAllText($"{_cgroup}/memory.current"));
            if (File.Exists($"{_cgroup}/memory.stat")) foreach (var l in File.ReadLines($"{_cgroup}/memory.stat")) if (l.StartsWith("inactive_file ")) cache = double.Parse(l[14..]);
            if (File.Exists($"{_cgroup}/io.stat"))
                foreach (var kv in File.ReadLines($"{_cgroup}/io.stat").SelectMany(l => l.Split(' ')))
                    if (kv.StartsWith("rbytes=")) read += double.Parse(kv[7..]); else if (kv.StartsWith("wbytes=")) write += double.Parse(kv[7..]);
            int procs = File.ReadLines($"{_cgroup}/cgroup.procs").Count(), threads = File.Exists($"{_cgroup}/pids.current") ? int.Parse(File.ReadAllText($"{_cgroup}/pids.current")) : 0;
            return new Usage(cpu, Math.Max(0, mem - cache), read, write, procs, threads);   // like `docker stats`: without reclaimable file cache
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException) { return null; }
    }

    public override void Dispose()
    {
        try { lock (_gate) { _disposed = true; On(); } }
        catch (IOException e) { Console.Error.WriteLine($"  WARNING: {e.Message}. Run it yourself: {_engine} unpause {_name}"); }
    }
}
