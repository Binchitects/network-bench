using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using static MemBench.Output;

namespace MemBench;

/// <summary>One metric with the values of every round; for an impact test, app off and app on side by side.</summary>
internal sealed class MetricResult(MetricDef def)
{
    /// <summary>Below this a real effect is called small, and an interval inside it means "no effect that matters".</summary>
    public const double Relevant = 0.05;
    public readonly MetricDef Def = def;
    public readonly List<double> Off = [], On = [];
    public Stat.Comparison? Change;    // of log(on / off), round by round
    public double Q = double.NaN; // p-value adjusted for the number of metrics

    public double MedianOff => Stat.Median(Off);
    public double MedianOn => Stat.Median(On);
    public double Pct => Change is { } c ? Math.Exp(c.Diff) - 1 : double.NaN;
    public double LowPct => Change is { } c ? Math.Exp(c.Low) - 1 : double.NaN;
    public double HighPct => Change is { } c ? Math.Exp(c.High) - 1 : double.NaN;
    public bool Worse => Def.HigherIsBetter ? Pct < 0 : Pct > 0;

    /// <summary>Speed with the app on, as a share of the speed with it off: 1 = unaffected, 0.5 = half as fast. For latencies the inverse ratio.</summary>
    public (double Mid, double Low, double High) Speed
    {
        get
        {
            if (Change is not { } c) return (double.NaN, double.NaN, double.NaN);
            return Def.HigherIsBetter ? (Math.Exp(c.Diff), Math.Exp(c.Low), Math.Exp(c.High)) : (Math.Exp(-c.Diff), Math.Exp(-c.High), Math.Exp(-c.Low));
        }
    }

    public string Status => Change == null || double.IsNaN(Q) ? "UNCLEAR"
        : Q < 0.05 ? (!Worse ? "BETTER" : 1 - Speed.Mid >= Relevant ? "EFFECT" : "SMALL")
        : Speed.Low >= 1 - Relevant && Speed.High <= 1 + Relevant ? "NONE" : "UNCLEAR";

    public string StatusText => Status switch
    {
        "EFFECT" => "slower", "SMALL" => "slightly slower", "BETTER" => "faster", "NONE" => "no effect", _ => "unclear",
    };

    public void Analyze()
    {
        int n = Math.Min(Off.Count, On.Count);
        var d = Enumerable.Range(0, n).Where(i => Off[i] > 0 && On[i] > 0).Select(i => Math.Log(On[i] / Off[i])).ToArray();
        Change = Stat.Paired(d);
    }
}

/// <summary>
/// `membench system`: how fast this machine is. `membench impact APP`: how much an app slows it down.
/// Impact runs the same probes with the app off and on in every round and compares them within the round, so load, heat
/// and frequency changes that last longer than a round cancel out. The number of rounds is fixed beforehand: stopping
/// as soon as a difference looks real would find differences that are not there.
/// </summary>
internal sealed class SystemBench
{
    private static readonly double ProbeSeconds = Suite.EnvInt("MEMBENCH_SECONDS", 1, 1, 60);
    private static readonly double Settle = Suite.EnvInt("MEMBENCH_SETTLE", 3, 0, 600);
    private const double QuietSeconds = 3;
    private const int MaxSystemRounds = 10;

    private readonly string[]? _target;
    private App? _app;
    private volatile bool _cancel;
    private readonly List<string> _notes = [];
    private readonly List<MetricResult> _metrics = [];
    private readonly List<MetricResult> _machine = SysMon.Defs.Select(d => new MetricResult(d)).ToList();
    private readonly List<Usage> _quietUse = [], _loadUse = [];   // per round: CPU and I/O as rates per second

    private bool Impact => _target != null;

    /// <param name="target">null: measure the machine; otherwise the app to switch off and on.</param>
    public SystemBench(string[]? target) => _target = target;

    public int Run()
    {
        var started = DateTime.Now;
        var clock = Stopwatch.StartNew();
        int rounds = Suite.EnvInt("MEMBENCH_ROUNDS", Impact ? 8 : 5, 2, 50);
        string label = Impact ? "impact-" + string.Join('-', _target!.Select(a => a.Contains(' ') ? a : Path.GetFileName(a))) : "system";
        using var output = new Output(label, started);
        string? failure = null;

        // whatever ends this process, the app must be running again (or gone, if membench started it)
        using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; _cancel = true; });
        using var hup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, c => { c.Cancel = true; _cancel = true; });
        AppDomain.CurrentDomain.ProcessExit += (_, _) => _app?.Dispose();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            if (_cancel) { _app?.Dispose(); return; }   // second Ctrl+C: quit at once, but never leave the app paused
            e.Cancel = true; _cancel = true;
            Console.WriteLine("\n  stopping after this step; the report will cover the finished rounds (Ctrl+C again to quit now)");
        };
        Console.CancelKeyPress += onCancel;
        try
        {
            Console.WriteLine(Impact ? "membench impact: what an app costs this machine" : "membench system: how fast this machine is");
            try { if (Impact) _app = App.Create(_target!, output.Dir); }
            catch (ArgumentException e) { Console.WriteLine($"  {e.Message}"); return 2; }
            var env = Output.Machine();
            foreach (var (k, v) in env.Where(e => e.Key is "System" or "CPU" or "Memory")) Console.WriteLine($"  {k.ToLowerInvariant(),-7}: {v}");
            if (_app != null) Console.WriteLine($"  app    : {_app.Describe}; when off: {_app.OffState}");
            if (MemServe.Util.CpuInfo.FastCores() is { Count: > 0 } fast) _notes.Add($"this CPU has fast and slow cores: single-thread tests run on the {fast.Count} fast ones");
            Console.WriteLine("  preparing the test memory and disk file ...");

            using var set = new ProbeSet(output.Dir);
            _notes.AddRange(set.Notes);
            foreach (var d in set.Probes.SelectMany(p => p.Metrics)) _metrics.Add(new MetricResult(d));
            env.Add(("Test data", $"{set.Buffer} of memory{(set.DiskPath != null ? $", 512 MiB file in {Path.GetFullPath(output.Dir)}" : "")}"));

            double pass = set.Probes.Count * (ProbeSeconds + 0.1);
            double estimate = Impact ? rounds * 2 * (pass + Settle + QuietSeconds) : rounds * pass;
            Console.WriteLine($"  plan   : {set.Probes.Count} tests, {rounds} rounds{(Impact ? " with the app off and on" : $", up to {MaxSystemRounds} for results that vary")}; about {TimeSpan.FromSeconds(estimate):m\\:ss} min");
            _app?.Off();
            foreach (var p in set.Probes) p.Run(0.15);   // JIT compilation and page faults stay out of the results

            int seed = (int)(started.Ticks & 0x7fffffff), done = 0;
            var rnd = new Random(seed);
            try
            {
                if (Impact) done = ImpactRounds(set, rounds, rnd);
                else done = SystemRounds(set, rounds, rnd);
            }
            catch (IOException e) { failure = e.Message; }
            if (_app is { } used) { used.Dispose(); _notes.AddRange(used.Notes); _app = null; }
            done = _metrics.Min(m => Impact ? Math.Min(m.Off.Count, m.On.Count) : m.Off.Count);
            if (failure != null) Console.WriteLine($"  FAILED: {failure}");
            if (done < 2)
            {
                Console.WriteLine($"  only {done} finished round{(done == 1 ? "" : "s")}: no statistics possible");
                return 1;
            }

            Analyze();
            env.Add(("Started", started.ToString("yyyy-MM-dd HH:mm:ss", Inv)));
            env.Add(("Duration", clock.Elapsed.ToString(@"h\:mm\:ss", Inv) + (_cancel ? " (stopped early)" : "")));
            env.Add(("Rounds", $"{done}{(Impact ? ", each with the app off and on in alternating order" : "")}; tests in random order, seed {seed}; {ProbeSeconds:0} s per test"));
            string? app = Impact ? $"{Describe}; when off: {_offState}" : null;
            if (failure != null) _notes.Insert(0, $"stopped after round {done}: {failure}");
            Print();
            var r = new SystemReport(_metrics, _machine, _quietUse, _loadUse, env, _notes, app);
            output.Write("results.json", r.Json());
            output.Write("summary.csv", r.SummaryCsv());
            output.Write("runs.csv", r.RunsCsv());
            output.Write("report.md", r.Markdown());
            output.Write("report.html", r.Html());
            Console.WriteLine();
            Console.WriteLine($"Report: {Path.Combine(output.Dir, "report.html")}");
            Console.WriteLine($"        also report.md, summary.csv, runs.csv, results.json, log.txt{(Impact && File.Exists(Path.Combine(output.Dir, "app.log")) ? ", app.log" : "")}");
            return failure != null ? 1 : 0;
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
            _app?.Dispose();
            _app = null;
        }
    }

    private string Describe = "", _offState = "";

    private int SystemRounds(ProbeSet set, int rounds, Random rnd)
    {
        int round = 0;
        while (!_cancel)
        {
            var todo = set.Probes.ToArray();
            if (++round > rounds)
            {
                // extra rounds only for tests whose mean is still uncertain; the plan does not look at any comparison
                todo = todo.Where(p => p.Metrics.Any(d => Find(d) is var m && m.Off.Count < MaxSystemRounds && Stat.Ci95(m.Off) > MetricResult.Relevant * Stat.Mean(m.Off))).ToArray();
                if (todo.Length == 0) break;
            }
            Console.WriteLine($"  round {round}: {todo.Length} tests");
            rnd.Shuffle(todo);
            foreach (var p in todo)
            {
                if (_cancel) return round - 1;
                var v = p.Run(ProbeSeconds);
                for (int i = 0; i < v.Length; i++) Find(p.Metrics[i]).Off.Add(v[i]);
            }
        }
        return round;
    }

    private int ImpactRounds(ProbeSet set, int rounds, Random rnd)
    {
        Describe = _app!.Describe; _offState = _app.OffState;
        int first = rnd.Next(2);
        for (int round = 1; round <= rounds && !_cancel; round++)
        {
            // off-on, then on-off, ...: neither side always profits from running first
            bool onFirst = (round + first) % 2 == 0;
            var order = set.Probes.ToArray();
            rnd.Shuffle(order);
            Console.WriteLine($"  round {round} of {rounds}: app {(onFirst ? "on, then off" : "off, then on")}");
            var values = new Dictionary<(MetricDef, bool), double>();
            var quiet = new Dictionary<bool, double[]>();
            Usage? quietUse = null, loadUse = null;
            foreach (bool on in new[] { onFirst, !onFirst })
            {
                if (on) _app.On(); else _app.Off();
                Wait(on ? Settle : Math.Min(Settle, 2));
                if (on) _app.Check();
                // first nobody but the app works: what it uses by itself, and what it does to the machine
                var (m0, u0, t0) = (SysMon.Read(), on ? _app.Measure() : null, Stopwatch.GetTimestamp());
                Wait(QuietSeconds);
                var (m1, u1, t1) = (SysMon.Read(), on ? _app.Measure() : null, Stopwatch.GetTimestamp());
                quiet[on] = SysMon.Between(m0, m1);
                quietUse ??= Rate(u0, u1, t0, t1);
                // then the tests, in the same order for both halves of the round
                foreach (var p in order)
                {
                    if (_cancel) return round - 1;
                    var v = p.Run(ProbeSeconds);
                    for (int i = 0; i < v.Length; i++) values[(p.Metrics[i], on)] = v[i];
                }
                if (on)
                {
                    _app.Check();
                    loadUse = Rate(u1, _app.Measure(), t1, Stopwatch.GetTimestamp());
                }
            }
            // only complete rounds count: every comparison needs both halves
            foreach (var m in _metrics) { m.Off.Add(values[(m.Def, false)]); m.On.Add(values[(m.Def, true)]); }
            for (int i = 0; i < _machine.Count; i++) { _machine[i].Off.Add(quiet[false][i]); _machine[i].On.Add(quiet[true][i]); }
            if (quietUse is { } q) _quietUse.Add(q);
            if (loadUse is { } l) _loadUse.Add(l);
        }
        return rounds;
    }

    private static Usage? Rate(Usage? a, Usage? b, long ta, long tb)
    {
        if (a is not { } x || b is not { } y) return null;
        double dt = Stopwatch.GetElapsedTime(ta, tb).TotalSeconds;
        return y with { CpuSeconds = Math.Max(0, y.CpuSeconds - x.CpuSeconds) / dt, ReadBytes = Math.Max(0, y.ReadBytes - x.ReadBytes) / dt, WriteBytes = Math.Max(0, y.WriteBytes - x.WriteBytes) / dt };
    }

    private void Wait(double seconds)
    {
        for (var sw = Stopwatch.StartNew(); !_cancel && sw.Elapsed.TotalSeconds < seconds;) Thread.Sleep(20);
    }

    private MetricResult Find(MetricDef d) => _metrics.First(m => m.Def == d);

    private void Analyze()
    {
        if (!Impact) { _machine.Clear(); return; }
        _machine.RemoveAll(m => m.Off.Concat(m.On).Any(v => !double.IsFinite(v)));
        foreach (var m in _metrics) m.Analyze();
        var tested = _metrics.Where(m => m.Change != null).ToList();
        var q = Stat.AdjustP(tested.Select(m => m.Change!.Value.P).ToArray());
        for (int i = 0; i < q.Length; i++) tested[i].Q = q[i];
        if (_machine.FirstOrDefault(m => m.Def.Id == "sys_cpu") is { } cpu && cpu.MedianOff > 0.25 * Environment.ProcessorCount)
            _notes.Add($"other programs already used {Num(cpu.MedianOff)} of {Environment.ProcessorCount} CPUs with the app off: the app's effect on an idle machine can differ");
        if (_metrics[0].Off.Count < 5) _notes.Add($"only {_metrics[0].Off.Count} rounds: small effects cannot be told from noise");
    }

    private void Print()
    {
        Console.WriteLine();
        if (!Impact)
        {
            foreach (var g in _metrics.GroupBy(m => m.Def.Group))
            {
                Console.WriteLine(g.Key);
                foreach (var m in g)
                    Console.WriteLine($"  {m.Def.Name,-42} {Num(m.MedianOff),10} {m.Def.Unit,-7} +-{Stat.Ci95(m.Off) / Stat.Mean(m.Off) * 100,5:0.0}%  n={m.Off.Count}");
            }
        }
        else
        {
            Console.WriteLine($"{"Test",-42} {"app off",10} {"app on",10} {"",-7} {"change",8}  95% CI");
            foreach (var g in _metrics.GroupBy(m => m.Def.Group))
            {
                Console.WriteLine(g.Key);
                foreach (var m in g)
                    Console.WriteLine($"  {m.Def.Name,-40} {Num(m.MedianOff),10} {Num(m.MedianOn),10} {m.Def.Unit,-7} {Signed(m.Pct * 100),8}  [{Signed(m.LowPct * 100)}, {Signed(m.HighPct * 100)}]  {m.StatusText}");
            }
            if (_quietUse.Count > 0)
                Console.WriteLine($"\nThe app itself: {Num(Stat.Median(_quietUse.Select(u => u.CpuSeconds)))} CPU cores, {MemServe.Util.Sizes.Human(Stat.Median(_quietUse.Select(u => u.MemoryBytes)))} memory, " +
                                  $"{Num(Stat.Median(_quietUse.Select(u => u.ReadBytes)) / 1e6)} MB/s read, {Num(Stat.Median(_quietUse.Select(u => u.WriteBytes)) / 1e6)} MB/s written");
            Console.WriteLine($"\nSummary: {SystemReport.Headline(_metrics)}");
        }
        foreach (var n in _notes) Console.WriteLine($"  note: {n}");
    }
}
