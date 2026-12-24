using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace MemBench;

/// <summary>What the server offers, read from memserve's /stats.</summary>
internal sealed record ServerInfo(string Host, int? Http, int? Https, int? Ftp, bool FtpTls, bool Ktls, string TlsEngine, string Version,
                                  string? SmbShare, int SmbPort, string StatsUrl, int Cpus, double UptimeS);

/// <summary>One run of one test case: the measurement of one child membench process.</summary>
internal sealed class RunResult
{
    public int Round;
    public DateTime At;
    public string? Error;                 // set when the run failed
    public double Gbps, ClientCores, ServerCores, ClientTop, ServerTop, Seconds, RttMs, ReqPerSec, Jain = 1;
    public double? ServerGbps, LinkGbps;
    public long Retrans;
    public int Starved;
    public string? Verdict, Reason, Hint, ServerTls, Link, Raw;
    public double[] Samples = [], PerConn = [];
    public string[] Notes = [];
    public bool Ok => Error == null;
}

/// <summary>A difference against the scenario's baseline case, as a percentage of the baseline mean.</summary>
internal readonly record struct VsBaseline(string Baseline, double Pct, double LowPct, double HighPct, double P)
{
    public bool Significant => P < 0.05;
}

/// <summary>One test case: its definition, all its runs and their statistics.</summary>
internal sealed class CaseResult(string scenario, string name, string protocol, string direction, int connections, string[] args)
{
    public readonly string Scenario = scenario, Name = name, Protocol = protocol, Direction = direction;
    public readonly int Connections = connections;
    public readonly string[] Args = args;
    public double Seconds = Suite.CaseSeconds;   // measured time per run
    public bool Fixed;                           // no extra runs (long cases)
    public double X;                             // position on the scenario's chart axis
    public string XLabel = "";
    public string Status = "PASS";               // PASS | WARN | FAIL | SKIP
    public readonly List<string> Findings = [];  // what made it WARN or FAIL
    public readonly List<string> Notes = [];     // informational
    public readonly List<RunResult> Runs = [];
    public VsBaseline? Vs;

    // statistics over the successful runs (filled by Analyze)
    public double[] G = [];                      // Gb/s of each successful run, in run order
    public double Gbps, Mean, Sd, Cv, Ci, Min, Max, Q1, Q3, P5, P50, P95, InRunCv;
    public double ClientCores, ServerCores, RttMs, ReqPerSec, Jain;
    public long Retrans;
    public int[] Outliers = [];
    public string? Verdict, Reason, Hint, ServerTls, Link;
    public double? LinkGbps;
    public RunResult? Typical;                   // the run closest to the median (its 100 ms samples are drawn)

    public int N => G.Length;
    public double RelCi => Gbps > 0 && !double.IsNaN(Ci) ? Ci / Mean : double.NaN;
    public void Warn(string why) { if (Status == "PASS") Status = "WARN"; Findings.Add(why); }
    public void Fail(string why) { Status = "FAIL"; Findings.Add(why); }

    public void Analyze()
    {
        var ok = Runs.Where(r => r.Ok).ToList();
        G = ok.Select(r => r.Gbps).ToArray();
        if (ok.Count == 0) return;
        var s = G.Order().ToArray();
        Gbps = Stat.Quantile(s, 0.5); Mean = Stat.Mean(G); Sd = Stat.Sd(G); Cv = Stat.Cv(G); Ci = Stat.Ci95(G);
        Min = s[0]; Max = s[^1]; Q1 = Stat.Quantile(s, 0.25); Q3 = Stat.Quantile(s, 0.75);
        Outliers = Stat.Outliers(G);
        var samples = ok.SelectMany(r => r.Samples).Order().ToArray();
        if (samples.Length > 0) { P5 = Stat.Quantile(samples, 0.05); P50 = Stat.Quantile(samples, 0.5); P95 = Stat.Quantile(samples, 0.95); }
        InRunCv = Stat.Median(ok.Where(r => r.Samples.Length >= 5).Select(r => Stat.Cv(r.Samples)).DefaultIfEmpty(0));
        ClientCores = Stat.Median(ok.Select(r => r.ClientCores));
        ServerCores = Stat.Median(ok.Select(r => r.ServerCores));
        RttMs = Stat.Median(ok.Select(r => r.RttMs));
        ReqPerSec = Stat.Median(ok.Select(r => r.ReqPerSec));
        Jain = Stat.Median(ok.Select(r => r.Jain));
        Retrans = ok.Sum(r => r.Retrans);
        Typical = ok.MinBy(r => Math.Abs(r.Gbps - Gbps));
        Verdict = ok.GroupBy(r => r.Verdict).OrderByDescending(g => g.Count()).First().Key;
        var why = ok.Where(r => r.Verdict == Verdict).MinBy(r => Math.Abs(r.Gbps - Gbps))!;
        Reason = why.Reason; Hint = why.Hint; ServerTls = why.ServerTls; Link = why.Link; LinkGbps = why.LinkGbps;
    }
}

internal sealed class Scenario(string name, string description)
{
    public readonly string Name = name, Description = description;
    public readonly List<CaseResult> Cases = [];
    public string? SkipReason;
    public string? Axis;            // line chart over CaseResult.X: "connections" or "object size"
    public bool LogAxis;
    public CaseResult? Baseline;    // every other case is tested against this one
    public bool Sustained;          // long runs: draw the whole time series
}

/// <summary>
/// `membench SERVER`: finds memserve (and the Samba share next to it) and runs the built-in test plan several times.
/// Every round runs each case once, in a new random order, so drift and placement effects spread evenly; cases whose
/// runs still disagree get extra rounds. Each run is its own membench process. Then it checks every case, tests
/// differences against each scenario's baseline and writes the statistical report.
/// </summary>
internal sealed class Suite(string server)
{
    public const int CaseWarmup = 1;
    // tuning without options: MEMBENCH_SECONDS (measured seconds per run) and MEMBENCH_ROUNDS (rounds every case gets)
    public static readonly int CaseSeconds = EnvInt("MEMBENCH_SECONDS", 3, 1, 600), SustainedSeconds = Math.Max(15, 5 * CaseSeconds);
    private static readonly int BaseRounds = EnvInt("MEMBENCH_ROUNDS", 3, 1, 50), MaxRuns = Math.Max(BaseRounds, 7);
    private const double TargetRelCi = 0.05;          // stop adding runs once the 95% CI is within +-5% of the mean
    private const double UnstableCv = 0.10;           // runs that differ more than this are flagged
    private static readonly TimeSpan Budget = TimeSpan.FromMinutes(35);  // no extra rounds after this
    private static readonly TimeSpan FreshServer = TimeSpan.FromMinutes(10);

    private readonly List<Scenario> _plan = [];
    private ServerInfo _info = null!;
    private string? _smbPath, _smbSkip, _smbFile;
    private volatile bool _cancel;
    private readonly List<(int Round, string Note)> _roundNotes = [];
    private List<(int Round, double Rel, int Runs)> _roundMedians = [];

    public int Run()
    {
        var started = DateTime.Now;
        var total = Stopwatch.StartNew();
        Console.WriteLine($"membench test run -> {server}");
        var info = Discover();
        if (info == null)
        {
            Console.WriteLine($"  no memserve found at {server} (tried HTTP 80, 8080, 8088 and HTTPS 443, 8443; give host:port if it uses another port)");
            return 2;
        }
        _info = info;
        var log = Report.Open(info, started);   // from here on the console is also written to log.txt
        Console.CancelKeyPress += (_, e) =>
        {
            if (_cancel) return;                 // second Ctrl+C: quit at once
            e.Cancel = true; _cancel = true;
            Console.WriteLine();
            Console.WriteLine("  stopping after this case; the report will cover what ran so far (Ctrl+C again to quit now)");
        };
        Console.WriteLine($"  server : memserve {info.Version}, {info.Cpus} cpus; " + string.Join(", ", new[]
        {
            info.Http is { } h ? $"HTTP {h}" : null,
            info.Https is { } s ? $"HTTPS {s} ({(info.Ktls ? "kernel TLS" : info.TlsEngine == "none" ? "no TLS" : "user-space TLS")})" : null,
            info.Ftp is { } f ? $"FTP {f}{(info.FtpTls ? " + FTPS" : "")}" : null,
        }.Where(x => x != null)));
        FindSmb();
        string smb = _smbPath != null ? $"{_smbFile} on {_smbPath}" : "skipped - " + _smbSkip;
        Console.WriteLine($"  smb    : {smb}");
        Console.WriteLine($"  client : {RuntimeInformation.OSDescription.Trim()}, {Environment.ProcessorCount} cpus, membench {typeof(Suite).Assembly.GetName().Version?.ToString(3)}");
        if (MemServe.Util.CpuInfo.HybridNote() is { } hy) Console.WriteLine($"  note   : {hy}");
        log.SaveServerStats("server-stats-start.json", info.StatsUrl);
        if (info.UptimeS < FreshServer.TotalSeconds)
        {
            // seen on the test host: a freshly started memserve ran 10-20% slower for its first 3-8 minutes
            _roundNotes.Add((0, $"memserve had been running for only {TimeSpan.FromSeconds(info.UptimeS):m\\:ss} min when this run started; a freshly started " +
                                "memserve has been seen to run 10-20% slower for its first few minutes, so the first rounds may read low"));
            Console.WriteLine($"  note   : {_roundNotes[^1].Note}");
        }

        BuildPlan();
        var runnable = _plan.Where(s => s.SkipReason == null).SelectMany(s => s.Cases).Where(c => c.Status != "SKIP").ToList();
        foreach (var c in _plan.SelectMany(s => s.Cases).Where(c => !runnable.Contains(c) && c.Status != "SKIP"))
        {
            c.Status = "SKIP";
            c.Findings.Add(_plan.First(s => s.Cases.Contains(c)).SkipReason ?? "skipped");
        }
        double perRound = runnable.Sum(Cost);
        int seed = (int)(started.Ticks & 0x7fffffff);
        Console.WriteLine($"  plan   : {_plan.Count} scenarios, {_plan.Sum(s => s.Cases.Count)} test cases ({runnable.Count} runnable)");
        Console.WriteLine($"  method : {BaseRounds} rounds in random order (seed {seed}), then up to {MaxRuns} runs for cases whose 95% CI is wider than " +
                          $"+-{TargetRelCi * 100:0}%; {TimeSpan.FromSeconds(perRound * BaseRounds):m\\:ss} min for the {BaseRounds} rounds, at most {Budget.TotalMinutes:0} min with the extra runs");

        // ---- rounds
        int round = 0;
        while (!_cancel)
        {
            round++;
            List<CaseResult> todo;
            if (round <= BaseRounds) todo = runnable;
            else
            {
                foreach (var c in runnable) c.Analyze();
                todo = runnable.Where(c => !c.Fixed && c.Runs.Count < MaxRuns && c.N >= 2 && !(c.RelCi <= TargetRelCi)).ToList();
                if (todo.Count == 0) break;
                if (total.Elapsed + TimeSpan.FromSeconds(todo.Sum(Cost)) > Budget)
                {
                    Console.WriteLine();
                    Console.WriteLine($"  time budget reached: {todo.Count} cases keep a 95% CI wider than +-{TargetRelCi * 100:0}%");
                    break;
                }
            }
            var order = todo.ToArray();
            new Random(seed + round).Shuffle(order);
            Console.WriteLine();
            Console.WriteLine(round <= BaseRounds
                ? $"Round {round} of {BaseRounds}: {order.Length} cases in random order"
                : $"Extra round {round}: {order.Length} cases whose runs still disagree (95% CI wider than +-{TargetRelCi * 100:0}%)");
            var roundTime = Stopwatch.StartNew();
            for (int i = 0; i < order.Length && !_cancel; i++)
            {
                var c = order[i];
                string label = $"  [{i + 1,2}/{order.Length}] {c.Scenario} / {c.Name} ";
                Console.Write(label.PadRight(78, '.') + " ");
                var r = RunOnce(c, round);
                c.Runs.Add(r);
                log.AppendRun(c, r);
                Console.WriteLine(r.Ok ? $"{r.Gbps,9:0.00} Gb/s" : $"   failed: {r.Error}");
            }
            Console.WriteLine($"  round {round} took {roundTime.Elapsed:m\\:ss}");
        }

        // ---- statistics and checks
        foreach (var sc in _plan)
            foreach (var c in sc.Cases.Where(c => c.Status != "SKIP"))
            {
                c.Analyze();
                Check(c);
            }
        foreach (var sc in _plan) { Compare(sc); CheckScaling(sc); }
        RoundEffects(runnable);
        log.SaveServerStats("server-stats-end.json", info.StatsUrl);

        // ---- summary
        Console.WriteLine();
        Console.WriteLine("Results (median of the runs, 95% confidence interval of the mean, CV = run-to-run variation)");
        foreach (var sc in _plan)
        {
            Console.WriteLine();
            Console.WriteLine($"{sc.Name} - {sc.Description}");
            if (sc.SkipReason != null) { Console.WriteLine($"  skipped: {sc.SkipReason}"); continue; }
            foreach (var c in sc.Cases)
            {
                if (c.Status == "SKIP") { Console.WriteLine($"  {c.Name,-44} SKIP  {c.Findings.FirstOrDefault()}"); continue; }
                string stats = c.N == 0 ? "no successful run".PadRight(50)
                    : $"{c.Gbps,9:0.00} Gb/s  {(c.N > 1 ? $"+-{c.Ci,7:0.00}" : "         ")}  cv {c.Cv * 100,4:0.0}%  n={c.N}";
                string vs = c.Vs is not { } v ? "" : (sc.Axis == "connections" ? $"  x{1 + v.Pct:0.00} vs 1 connection" : $"  {v.Pct * 100:+0.0;-0.0}% vs baseline")
                                              + (v.Significant ? "" : " (not significant)");
                Console.WriteLine($"  {c.Name,-44} {stats}  {c.Status,-4}{vs}");
                foreach (var finding in c.Findings.Where(_ => c.Status is "WARN" or "FAIL")) Console.WriteLine($"      {c.Status.ToLowerInvariant()}: {finding}");
            }
        }
        foreach (var (_, note) in _roundNotes) Console.WriteLine($"  note: {note}");

        var dir = log.Finish(_plan, server, started, total.Elapsed, smb, seed, _roundMedians, _roundNotes.Select(x => x.Note).ToList(), _cancel);
        int pass = Count("PASS"), warn = Count("WARN"), fail = Count("FAIL"), skip = Count("SKIP");
        Console.WriteLine();
        Console.WriteLine($"Summary: {pass} passed, {warn} warnings, {fail} failed, {skip} skipped; {runnable.Sum(c => c.Runs.Count)} runs in {total.Elapsed:m\\:ss}{(_cancel ? " (stopped early)" : "")}");
        foreach (var sc in _plan.Where(s => s.Cases.Any(c => c.N > 0)))
        {
            var best = sc.Cases.Where(c => c.N > 0).MaxBy(c => c.Gbps)!;
            Console.WriteLine($"  {sc.Name,-34} best {best.Gbps,8:0.00} Gb/s {(best.N > 1 ? $"+-{best.Ci:0.00}" : ""),-9} ({best.Name})");
        }
        Console.WriteLine($"Report: {Path.Combine(dir, "report.html")}");
        Console.WriteLine($"        also report.md, summary.csv, runs.csv, samples.csv, results.json, runs.jsonl, log.txt");
        log.Dispose();
        return fail > 0 ? 1 : 0;
    }

    internal static int EnvInt(string name, int def, int min, int max) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? Math.Clamp(v, min, max) : def;

    private static double Cost(CaseResult c) => c.Seconds + CaseWarmup + 1.3;   // + process start, connect and drain

    private int Count(string status) => _plan.Sum(s => s.Cases.Count(c => c.Status == status));

    // ---------------------------------------------------------------- discovery

    private ServerInfo? Discover()
    {
        // "host", "host:port", "[v6]:port"
        string host = server;
        int? port = null;
        if (Uri.TryCreate("tcp://" + server, UriKind.Absolute, out var parsed))
        {
            host = parsed.Host.Trim('[', ']');
            if (parsed.Port > 0) port = parsed.Port;
        }
        string hp = host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;
        var candidates = port is { } only
            ? new[] { $"http://{hp}:{only}/stats", $"https://{hp}:{only}/stats" }
            : new[] { $"http://{hp}:80/stats", $"http://{hp}:8088/stats", $"http://{hp}:8080/stats", $"https://{hp}:443/stats", $"https://{hp}:8443/stats" };
        using var http = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator })
            { Timeout = TimeSpan.FromSeconds(3) };
        var probes = candidates.Select(u => (Url: u, Task: http.GetStringAsync(u))).ToArray();
        foreach (var (url, task) in probes)
        {
            try
            {
                using var doc = JsonDocument.Parse(task.GetAwaiter().GetResult());
                var r = doc.RootElement;
                if (!r.TryGetProperty("uptime_s", out _)) continue;
                int cpus = r.TryGetProperty("cpus", out var c) ? c.GetInt32() : 0;
                double uptime = r.GetProperty("uptime_s").GetDouble();
                var u = new Uri(url);
                host = host.Trim('[', ']');
                if (!r.TryGetProperty("server", out var s))
                    // older memserve: only the port that answered is known
                    return new ServerInfo(host, u.Scheme == "http" ? u.Port : null, u.Scheme == "https" ? u.Port : null, null, false, false, "unknown", "?", null, 445, url, cpus, uptime);
                int? Port(string k) => s.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;
                bool Flag(string k) => s.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True;
                string? smb = s.TryGetProperty("smb", out var sm) && sm.ValueKind == JsonValueKind.Object ? sm.GetProperty("share").GetString() : null;
                int smbPort = smb != null ? sm.GetProperty("port").GetInt32() : 445;
                // prefer plain HTTP for /stats: it costs nothing and works with any client
                string stats = Port("http") is { } h ? $"http://{hp}:{h}/stats" : url;
                return new ServerInfo(host, Port("http"), Port("https"), Port("ftp"), Flag("ftp_tls"), Flag("ktls"),
                    s.GetProperty("tls_engine").GetString() ?? "?", s.GetProperty("version").GetString() ?? "?", smb, smbPort, stats, cpus, uptime);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or KeyNotFoundException) { }
        }
        return null;
    }

    /// <summary>SMB needs the OS client: a UNC path on Windows, an existing cifs mount on Linux.</summary>
    private void FindSmb()
    {
        string share = _info.SmbShare ?? "bench";
        if (!PortOpen(_info.Host, _info.SmbPort))
        {
            _smbSkip = $"no SMB server on {_info.Host}:{_info.SmbPort}";
            return;
        }
        string? dir = null;
        if (OperatingSystem.IsWindows())
        {
            string unc = $@"\\{_info.Host}\{share}";
            dir = WithTimeout(() => Directory.Exists(unc), 8) ? unc : null;
            if (dir == null) { _smbSkip = $@"cannot open {unc}; connect it first: net use {unc} /user:bench bench"; return; }
        }
        else if (OperatingSystem.IsLinux())
        {
            try
            {
                foreach (var line in File.ReadLines("/proc/mounts"))
                {
                    var f = line.Split(' ');
                    if (f.Length < 3 || f[2] is not ("cifs" or "smb3")) continue;
                    var src = f[0].TrimStart('/').Split('/');
                    if (src.Length >= 2 && src[0].Equals(_info.Host, StringComparison.OrdinalIgnoreCase)) { dir = f[1].Replace("\\040", " "); break; }
                }
            }
            catch (IOException) { }
            if (dir == null)
            {
                _smbSkip = $"//{_info.Host}/{share} is not mounted; mount it first: sudo mount -t cifs //{_info.Host}/{share} /mnt/smb -o username=bench,password=bench,multichannel";
                return;
            }
        }
        else { _smbSkip = "SMB tests need Linux (cifs mount) or Windows"; return; }

        var file = WithTimeout(() => new DirectoryInfo(dir).GetFiles("*.bin").OrderByDescending(x => x.Length).FirstOrDefault(), 8);
        if (file == null) { _smbSkip = $"no .bin test files on {dir}"; return; }
        _smbPath = dir;
        _smbFile = file.Name;
    }

    private static bool PortOpen(string host, int port)
    {
        try
        {
            using var s = new TcpClient();
            return s.ConnectAsync(host, port).Wait(2000) && s.Connected;
        }
        catch (Exception e) when (e is SocketException or AggregateException) { return false; }
    }

    private static T? WithTimeout<T>(Func<T> f, int seconds)
    {
        var t = Task.Run(f);
        try { return t.Wait(TimeSpan.FromSeconds(seconds)) ? t.Result : default; }
        catch (AggregateException) { return default; }
    }

    // ---------------------------------------------------------------- the test plan

    private void BuildPlan()
    {
        var i = _info;
        string? http = i.Http is { } hp ? $"http://{Url(i.Host)}:{hp}/" : null;
        string? https = i.Https is { } sp ? $"https://{Url(i.Host)}:{sp}/" : null;
        string? ftp = i.Ftp is { } fp ? $"ftp://{Url(i.Host)}:{fp}/" : null;
        string? ftpes = i.Ftp is { } fp2 && i.FtpTls ? $"ftpes://{Url(i.Host)}:{fp2}/" : null;
        string[] stats = ["--stats", i.StatsUrl];

        Scenario S(string name, string desc) { var s = new Scenario(name, desc); _plan.Add(s); return s; }
        CaseResult Add(Scenario s, string? target, string name, string proto, string dir, int conns, params string[] extra)
        {
            var args = target == null ? [] : new[] { target, "-c", conns.ToString(CultureInfo.InvariantCulture) }.Concat(extra)
                .Concat(proto.StartsWith("FTP") || proto == "SMB" ? stats : []).ToArray();
            var c = new CaseResult(s.Name, name, proto, dir, conns, args) { X = conns, XLabel = conns.ToString(CultureInfo.InvariantCulture) };
            if (target == null) { c.Status = "SKIP"; c.Findings.Add($"{proto} is not enabled on the server"); }
            s.Cases.Add(c);
            return c;
        }
        string[] up = ["-u"], k = ["-k"];

        // connection sweeps; the 1-connection case is the baseline the others are compared with
        foreach (var (title, target, proto, extra, counts) in new[]
        {
            ("Scaling: HTTP download", http, "HTTP", Array.Empty<string>(), new[] { 1, 2, 4, 8, 16, 32, 64, 128 }),
            ("Scaling: HTTP upload", http, "HTTP", up, [1, 4, 16, 64]),
            ("Scaling: HTTPS download", https, "HTTPS", k, [1, 2, 4, 8, 16, 32, 64]),
            ("Scaling: HTTPS upload", https, "HTTPS", [.. k, .. up], [1, 4, 16, 64]),
        })
        {
            var s = S(title, "the same transfer over more parallel connections; each count is compared with 1 connection");
            s.Axis = "connections"; s.LogAxis = true;
            string dir = extra.Contains("-u") ? "upload" : "download";
            foreach (int c in counts) Add(s, target, $"{c} connection{(c > 1 ? "s" : "")}", proto, dir, c, extra);
            s.Baseline = s.Cases[0];
        }

        var ftps = S("FTP and FTPS", "file transfers over FTP data connections (passive mode), one and eight sessions");
        Add(ftps, ftp, "FTP download, 1 session", "FTP", "download", 1);
        Add(ftps, ftp, "FTP download, 8 sessions", "FTP", "download", 8);
        Add(ftps, ftp, "FTP upload, 1 session", "FTP", "upload", 1, up);
        Add(ftps, ftp, "FTP upload, 8 sessions", "FTP", "upload", 8, up);
        Add(ftps, ftpes, "FTPS download, 1 session", "FTPS", "download", 1, k);
        Add(ftps, ftpes, "FTPS download, 8 sessions", "FTPS", "download", 8, k);
        Add(ftps, ftpes, "FTPS upload, 1 session", "FTPS", "upload", 1, [.. k, .. up]);

        // small objects: per-request overhead instead of streaming; requests/s is reported too
        var objects = S("Object size", "HTTP keep-alive GETs of one object size, 16 connections; small objects measure per-request cost");
        objects.Axis = "object size"; objects.LogAxis = true;
        foreach (var (size, bytes) in new[] { ("64K", 64L << 10), ("1M", 1L << 20), ("16M", 16L << 20), ("256M", 256L << 20) })
        {
            var c = Add(objects, http == null ? null : http + size, $"HTTP {size} objects", "HTTP", "download", 16);
            c.X = bytes; c.XLabel = size;
        }
        var tlsObj = Add(objects, https == null ? null : https + "1M", "HTTPS 1M objects", "HTTPS", "download", 16, k);
        tlsObj.X = double.NaN; // not on the HTTP line

        // the client's own data path: what zero-copy saves (Linux only; elsewhere every path copies)
        var rx = S("Client receive path", "HTTP download, 8 connections: zero-copy receive against copying into buffers of different sizes");
        rx.Baseline = Add(rx, http, "zero-copy (MSG_TRUNC)", "HTTP", "download", 8, "--rx", "trunc");
        Add(rx, http, "copy, 64K buffer", "HTTP", "download", 8, "--rx", "copy", "--buffer", "64K");
        Add(rx, http, "copy, 256K buffer", "HTTP", "download", 8, "--rx", "copy", "--buffer", "256K");
        Add(rx, http, "copy, 1M buffer", "HTTP", "download", 8, "--rx", "copy", "--buffer", "1M");
        var tx = S("Client send path", "HTTP upload, 8 connections: sendfile from RAM against copying through user space");
        tx.Baseline = Add(tx, http, "zero-copy (sendfile)", "HTTP", "upload", 8, "-u", "--tx", "sendfile");
        Add(tx, http, "copy (send)", "HTTP", "upload", 8, "-u", "--tx", "copy");
        if (!Platform.Linux) rx.SkipReason = tx.SkipReason = "zero-copy client paths exist only on Linux";

        var tls = S("TLS cost", "HTTPS download, 8 connections: ciphers and engines compared with AES-128-GCM");
        CaseResult[] ciphers =
        [
            Add(tls, https, "AES-128-GCM, client decrypts", "HTTPS", "download", 8, [.. k, "--cipher", "aes128"]),
            Add(tls, https, "AES-256-GCM, client decrypts", "HTTPS", "download", 8, [.. k, "--cipher", "aes256"]),
            Add(tls, https, "ChaCha20-Poly1305, client decrypts", "HTTPS", "download", 8, [.. k, "--cipher", "chacha20"]),
        ];
        if (Platform.Linux) tls.Baseline = ciphers[0];
        else if (https != null)
            foreach (var c in ciphers) { c.Status = "SKIP"; c.Findings.Add("a program can choose the cipher only on Linux"); }
        Add(tls, https, "server only (ciphertext dropped unread)", "HTTPS", "download", 8, [.. k, "--tls-rx", "discard"]);
        if (Platform.Linux)
            Add(tls, https, "client user-space TLS (no kernel TLS)", "HTTPS", "download", 8, [.. k, "--ktls", "off"]);

        var many = S("Many connections", "fairness and stability with hundreds of connections");
        Add(many, http, "HTTP download, 256 connections", "HTTP", "download", 256);
        Add(many, http, "HTTP download, 512 connections", "HTTP", "download", 512);
        Add(many, https, "HTTPS download, 128 connections", "HTTPS", "download", 128, k);

        var sustained = S("Sustained load", $"{SustainedSeconds} s runs, 16 connections: does throughput hold steady over time");
        sustained.Sustained = true;
        foreach (var c in new[]
        {
            Add(sustained, http, $"HTTP download, {SustainedSeconds} s", "HTTP", "download", 16),
            Add(sustained, https, $"HTTPS download, {SustainedSeconds} s", "HTTPS", "download", 16, k),
        })
        { c.Seconds = SustainedSeconds; c.Fixed = true; }

        var smb = S("SMB share", "reading and writing a file on the Samba share through the OS client");
        string? read = _smbPath != null ? Path.Combine(_smbPath, _smbFile!) : null;
        string? write = _smbPath != null ? Path.Combine(_smbPath, $"membench-{Environment.MachineName}.tmp") : null;
        Add(smb, read, "SMB read, 1 thread", "SMB", "download", 1);
        Add(smb, read, "SMB read, 8 threads", "SMB", "download", 8);
        Add(smb, write, "SMB write, 4 threads", "SMB", "upload", 4, [.. up, "--file-size", "1G"]);
        if (_smbPath == null) smb.SkipReason = _smbSkip;
    }

    private static string Url(string host) => host.Contains(':') ? $"[{host}]" : host;

    // ---------------------------------------------------------------- running and checking

    private static RunResult RunOnce(CaseResult c, int round)
    {
        var r = new RunResult { Round = round, At = DateTime.Now };
        var (exe, prefix) = Self();
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in prefix.Concat(c.Args).Concat(["--json", "-q", "-t", c.Seconds.ToString(CultureInfo.InvariantCulture), "-w", $"{CaseWarmup}"]))
            psi.ArgumentList.Add(a);
        string output;
        try
        {
            using var p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            // macOS needs up to half a second for each TLS connection it opens
            int opening = 75 + (OperatingSystem.IsMacOS() && (c.Protocol is "HTTPS" or "FTPS") ? c.Connections : 0);
            if (!p.WaitForExit(TimeSpan.FromSeconds(c.Seconds + CaseWarmup + opening)))
            {
                try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                r.Error = "timed out";
                return r;
            }
            output = stdout.Result + stderr.Result;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { r.Error = $"cannot start membench: {e.Message}"; return r; }

        var line = output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith('{'));
        if (line == null) { r.Error = output.Trim().Split('\n').LastOrDefault()?.Trim() is { Length: > 0 } last ? last : "no result"; return r; }
        r.Raw = line;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var j = doc.RootElement;
            double D(string k) => j.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
            double? N(string k) => j.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
            string? S(string k) => j.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            double[] A(string k) => j.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().Select(e => e.GetDouble()).ToArray() : [];
            r.Gbps = D("gbps"); r.ClientCores = D("client_cores"); r.ServerCores = D("server_cores"); r.Seconds = D("seconds");
            r.ClientTop = D("client_top_thread"); r.ServerTop = D("server_top_thread"); r.ServerGbps = N("server_gbps");
            r.RttMs = D("rtt_ms"); r.Retrans = (long)D("retransmits"); r.ReqPerSec = D("requests_per_s");
            r.Verdict = S("verdict"); r.Reason = S("reason"); r.Hint = S("hint"); r.ServerTls = S("server_tls"); r.Link = S("link");
            r.LinkGbps = N("link_gbps");
            r.Samples = A("samples_gbps");
            r.PerConn = A("per_connection_gbps");
            r.Notes = j.TryGetProperty("notes", out var nt) ? nt.EnumerateArray().Select(e => e.GetString() ?? "").ToArray() : [];
            if (r.PerConn.Length > 1)
            {
                r.Jain = Stat.Jain(r.PerConn);
                double avg = r.PerConn.Average();
                r.Starved = r.PerConn.Count(x => x < 0.1 * avg);
            }
            var errors = j.GetProperty("errors").EnumerateArray().Select(e => e.GetString()).ToArray();
            if (errors.Length > 0) r.Error = "error: " + errors[0];
            else if (D("bytes") <= 0) r.Error = "no data was transferred";
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { r.Error = "unreadable result: " + e.Message; }
        return r;
    }

    private void Check(CaseResult c)
    {
        int n = c.Runs.Count;
        var failed = c.Runs.Where(r => !r.Ok).ToList();
        if (n == 0) { c.Status = "SKIP"; c.Findings.Add("not run (stopped early)"); return; }
        if (failed.Count == n) { c.Fail(failed[0].Error!); return; }
        if (failed.Count > 0) c.Fail($"failed in {failed.Count} of {n} runs: {failed[0].Error}");

        var starved = c.Runs.Where(r => r.Ok && r.Starved > 0).ToList();
        if (starved.Count > 0)
            c.Warn($"in {starved.Count} of {c.N} runs up to {starved.Max(r => r.Starved)} of {c.Connections} connections got under 10% of the average rate (unfair sharing)");
        if (c.Protocol is "HTTPS" or "FTPS" && _info.TlsEngine == "openssl" && c.ServerTls?.StartsWith("user space") == true) // openssl = a Linux server
            c.Warn("the server encrypts in user space; `sudo modprobe tls` on the server enables kernel TLS (+50% or more)");
        if (c.LinkGbps is { } link && c.Link != "lo" && c.Gbps < 0.5 && link >= 1)
            c.Warn($"only {c.Gbps:0.00} Gb/s on a {link:0.#} Gb/s link");
        if (c.Verdict == "LINK-BOUND" && c.LinkGbps is < 1)
            c.Warn($"the link negotiated only {c.LinkGbps * 1000:0} Mb/s: check the cable and switch port");
        if (c.N >= 3 && c.Cv > UnstableCv)
            c.Warn($"unstable: runs vary by {c.Cv * 100:0}% (CV), from {c.Min:0.00} to {c.Max:0.00} Gb/s; the median is less certain");
        var okRuns = c.Runs.Where(r => r.Ok).ToArray();
        foreach (int o in c.Outliers)
            c.Notes.Add($"the round {okRuns[o].Round} run ({c.G[o]:0.00} Gb/s) is an outlier against the other runs");
        if (!c.Fixed && c.N >= MaxRuns && c.RelCi > TargetRelCi)
            c.Notes.Add($"precision target not reached: the 95% CI is +-{c.RelCi * 100:0.0}% of the mean after {c.N} runs (target +-{TargetRelCi * 100:0}%)");
        if (c.InRunCv > 0.25)
            c.Notes.Add($"throughput swings within a run: 100 ms samples vary by {c.InRunCv * 100:0}% (median CV of the runs)");
        if (c.Jain < 0.9 && c.Connections > 1)
            c.Notes.Add($"fairness index {c.Jain:0.00} (1 = every connection gets the same rate)");
    }

    /// <summary>
    /// Each case against its scenario's baseline: Welch's t-test on log throughput, so the result is a ratio (of geometric
    /// means) with a confidence interval that accounts for the baseline's own uncertainty; reported as % or speedup.
    /// </summary>
    private static void Compare(Scenario sc)
    {
        if (sc.Baseline is not { N: >= 2 } b || b.G.Any(g => g <= 0)) return;
        var logB = b.G.Select(g => Math.Log(g)).ToArray();
        foreach (var c in sc.Cases.Where(c => c != b && c.N >= 2 && c.G.All(g => g > 0)))
        {
            if (Stat.Welch(logB, c.G.Select(g => Math.Log(g)).ToArray()) is not { } w) continue;
            c.Vs = new VsBaseline(b.Name, Math.Exp(w.Diff) - 1, Math.Exp(w.Low) - 1, Math.Exp(w.High) - 1, w.P);
        }
    }

    /// <summary>Adding connections should not lower the total: flag the largest count when it is clearly below the best.</summary>
    private static void CheckScaling(Scenario sc)
    {
        if (sc.Axis != "connections") return;
        var ran = sc.Cases.Where(c => c.N > 0).ToList();
        if (ran.Count < 2) return;
        var best = ran.MaxBy(c => c.Gbps)!;
        var last = ran.MaxBy(c => c.Connections)!;
        if (last == best || last.Gbps >= 0.8 * best.Gbps) return;
        bool sure = Stat.Welch(best.G, last.G) is not { } w || w.Significant;
        if (sure) last.Warn($"{last.Connections} connections give {(last.Gbps / best.Gbps) * 100:0}% of the best ({best.Gbps:0.0} Gb/s with {best.Connections})");
    }

    /// <summary>
    /// Did a whole round run faster or slower than the others (other load on the host, thermal throttling)?
    /// For each round: the median over cases of run / case median.
    /// </summary>
    private void RoundEffects(List<CaseResult> cases)
    {
        var byRound = cases.Where(c => c.N >= 2).SelectMany(c => c.Runs.Where(r => r.Ok).Select(r => (r.Round, Rel: r.Gbps / c.Gbps)))
                           .GroupBy(x => x.Round).OrderBy(g => g.Key).ToList();
        foreach (var g in byRound.Where(g => g.Count() >= 5))
        {
            double m = Stat.Median(g.Select(x => x.Rel));
            if (Math.Abs(m - 1) > 0.10)
                _roundNotes.Add((g.Key, $"round {g.Key} ran {Math.Abs(m - 1) * 100:0}% {(m < 1 ? "slower" : "faster")} than the median run of the same cases"));
        }
        _roundMedians = byRound.Select(g => (g.Key, Stat.Median(g.Select(x => x.Rel)), g.Count())).ToList();
    }

    /// <summary>How to start another membench: the same executable (or `dotnet membench.dll`).</summary>
    private static (string Exe, string[] Prefix) Self()
    {
        string exe = Environment.ProcessPath ?? "membench";
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            return (exe, [typeof(Suite).Assembly.Location]);
        return (exe, []);
    }
}
