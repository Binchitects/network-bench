using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace MemBench;

/// <summary>
/// The output of a test run, in membench-results/&lt;time&gt;-&lt;host&gt;/. While the run goes on: log.txt (the console)
/// and runs.jsonl (every run as it finishes), so an interrupted run keeps its data. At the end: report.html,
/// report.md, summary.csv (one row per case), runs.csv (one row per run), samples.csv (100 ms throughput samples)
/// and results.json (everything, with each run's raw measurement).
/// </summary>
internal sealed class Report : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly string _dir;
    private readonly ServerInfo _info;
    private readonly TextWriter _console;
    private readonly StreamWriter _log, _runs;

    private Report(string dir, ServerInfo info)
    {
        _dir = dir;
        _info = info;
        _console = Console.Out;
        _log = new StreamWriter(Path.Combine(dir, "log.txt")) { AutoFlush = true };
        _runs = new StreamWriter(Path.Combine(dir, "runs.jsonl")) { AutoFlush = true };
        Console.SetOut(new Tee(_console, _log));
    }

    public static Report Open(ServerInfo info, DateTime started)
    {
        string safeHost = string.Concat(info.Host.Select(ch => char.IsLetterOrDigit(ch) || ch is '.' or '-' ? ch : '_'));
        string dir = Path.Combine("membench-results", $"{started:yyyyMMdd-HHmmss}-{safeHost}");
        Directory.CreateDirectory(dir);
        return new Report(dir, info);
    }

    public void Dispose()
    {
        Console.SetOut(_console);
        _log.Dispose();
        _runs.Dispose();
    }

    /// <summary>Copies of the server's counters before and after the run (its own view of what happened).</summary>
    public void SaveServerStats(string name, string url)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            File.WriteAllText(Path.Combine(_dir, name), http.GetStringAsync(url).GetAwaiter().GetResult());
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException) { }
    }

    public void AppendRun(CaseResult c, RunResult r)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("scenario", c.Scenario);
            w.WriteString("case", c.Name);
            w.WriteNumber("round", r.Round);
            w.WriteString("at", r.At.ToString("yyyy-MM-ddTHH:mm:ss.fff", Inv));
            w.WriteString("command", Command(c));
            if (r.Error != null) w.WriteString("error", r.Error);
            if (r.Raw != null) { w.WritePropertyName("measurement"); w.WriteRawValue(r.Raw); }
            w.WriteEndObject();
        }
        _runs.WriteLine(Encoding.UTF8.GetString(ms.ToArray()));
    }

    private static string Command(CaseResult c) =>
        "membench " + string.Join(' ', c.Args) + $" -t {c.Seconds.ToString(Inv)} -w {Suite.CaseWarmup}";

    public string Finish(List<Scenario> plan, string target, DateTime started, TimeSpan took, string smb, int seed,
                         List<(int Round, double Rel, int Runs)> rounds, List<string> roundNotes, bool stoppedEarly)
    {
        var env = Environment(plan, _info, target, started, took, smb, seed, stoppedEarly);
        File.WriteAllText(Path.Combine(_dir, "results.json"), Json(plan, env, rounds, roundNotes));
        File.WriteAllText(Path.Combine(_dir, "summary.csv"), SummaryCsv(plan));
        File.WriteAllText(Path.Combine(_dir, "runs.csv"), RunsCsv(plan));
        File.WriteAllText(Path.Combine(_dir, "samples.csv"), SamplesCsv(plan));
        File.WriteAllText(Path.Combine(_dir, "report.md"), Markdown(plan, env, rounds, roundNotes));
        File.WriteAllText(Path.Combine(_dir, "report.html"), Html(plan, env, rounds, roundNotes));
        return _dir;
    }

    private static List<(string Key, string Value)> Environment(List<Scenario> plan, ServerInfo i, string target, DateTime started, TimeSpan took,
                                                                string smb, int seed, bool stoppedEarly)
    {
        var lc = plan.SelectMany(s => s.Cases).FirstOrDefault(c => c.Link != null);
        string? link = lc == null ? null : lc.Link == "lo" ? "same host (loopback): client and server share this machine's CPUs"
                                                          : $"{lc.Link}{(lc.LinkGbps is { } g ? $", {g:0.###} Gb/s" : "")}";
        var cases = plan.SelectMany(s => s.Cases).Where(c => c.Runs.Count > 0).ToList();
        int runs = cases.Sum(c => c.Runs.Count);
        string perCase = cases.Count == 0 ? "-" : $"{cases.Min(c => c.Runs.Count)}-{cases.Max(c => c.Runs.Count)} per case";
        return
        [
            ("Server", $"{target} - memserve {i.Version}, {i.Cpus} cpus, up {TimeSpan.FromSeconds(i.UptimeS):d\\.hh\\:mm\\:ss} at the start"),
            ("Protocols", string.Join(", ", new[]
            {
                i.Http is { } h ? $"HTTP :{h}" : null,
                i.Https is { } s ? $"HTTPS :{s}" : null,
                i.Ftp is { } f ? $"FTP :{f}{(i.FtpTls ? " (+FTPS)" : "")}" : null,
            }.Where(x => x != null))),
            ("Server TLS", i.Https == null ? "off" : i.Ktls ? "kernel TLS (kTLS)" : $"user space ({i.TlsEngine})"),
            ("SMB", smb),
            ("Client", $"{RuntimeInformation.OSDescription.Trim()}, {System.Environment.ProcessorCount} cpus, {RuntimeInformation.ProcessArchitecture}, membench {typeof(Report).Assembly.GetName().Version?.ToString(3)}"),
            ("Network", link ?? "unknown"),
            ("Started", started.ToString("yyyy-MM-dd HH:mm:ss", Inv)),
            ("Duration", took.ToString(@"h\:mm\:ss", Inv) + (stoppedEarly ? " (stopped early)" : "")),
            ("Runs", $"{runs} runs of {cases.Count} cases, {perCase}; random order per round, seed {seed}"),
            ("Each run", $"its own membench process: {Suite.CaseWarmup} s warmup, then {Suite.CaseSeconds} s measured (sustained cases {Suite.SustainedSeconds} s), sampled every 100 ms; TLS certificates not verified"),
        ];
    }

    private static string Counts(List<Scenario> plan)
    {
        int C(string s) => plan.Sum(x => x.Cases.Count(c => c.Status == s));
        return $"{C("PASS")} passed, {C("WARN")} warnings, {C("FAIL")} failed, {C("SKIP")} skipped";
    }

    private static string F(double v, string fmt = "0.00") => double.IsNaN(v) || double.IsInfinity(v) ? "" : v.ToString(fmt, Inv);
    private static double PerCore(CaseResult c) => c.ServerCores > 0.05 ? c.Gbps / c.ServerCores : double.NaN;

    /// <summary>"+12.3% [+8.1, +16.5]" or, on a connections axis, the speedup "x3.20 [2.91, 3.49]".</summary>
    private static string VsText(Scenario s, VsBaseline v, bool withCi = true)
    {
        string ci = s.Axis == "connections"
            ? $" [{F(1 + v.LowPct)}, {F(1 + v.HighPct)}]"
            : $" [{(v.LowPct * 100).ToString("+0.0;-0.0", Inv)}, {(v.HighPct * 100).ToString("+0.0;-0.0", Inv)}]";
        string main = s.Axis == "connections" ? $"x{F(1 + v.Pct)}" : $"{(v.Pct * 100).ToString("+0.0;-0.0", Inv)}%";
        return main + (withCi ? ci : "");
    }

    private static string PText(double p) => p < 0.001 ? "p<0.001" : $"p={p.ToString("0.000", Inv)}";

    // ------------------------------------------------------------ JSON

    private static string Json(List<Scenario> plan, List<(string Key, string Value)> env, List<(int Round, double Rel, int Runs)> rounds, List<string> roundNotes)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            void Num(string k, double v) { if (double.IsFinite(v)) w.WriteNumber(k, Math.Round(v, 4)); else w.WriteNull(k); }
            w.WriteStartObject();
            w.WriteStartObject("environment");
            foreach (var (k, v) in env) w.WriteString(k.ToLowerInvariant().Replace(' ', '_'), v);
            w.WriteEndObject();
            w.WriteStartObject("method");
            w.WriteString("centre", "median of the runs");
            w.WriteString("ci95", "Student-t 95% confidence interval of the mean of the runs");
            w.WriteString("comparison", "Welch's t-test on log throughput against the scenario's baseline (ratio of geometric means); significant when p < 0.05");
            w.WriteString("outliers", "modified z-score above 3.5 (median absolute deviation)");
            w.WriteString("within_run", "100 ms samples of all runs pooled: p5/p50/p95; in_run_cv is the median CV of the runs");
            w.WriteEndObject();
            w.WriteString("summary", Counts(plan));
            w.WriteStartArray("round_effects");
            foreach (var (r, rel, n) in rounds) { w.WriteStartObject(); w.WriteNumber("round", r); Num("relative_speed", rel); w.WriteNumber("runs", n); w.WriteEndObject(); }
            w.WriteEndArray();
            w.WriteStartArray("notes");
            foreach (var n in roundNotes) w.WriteStringValue(n);
            w.WriteEndArray();
            w.WriteStartArray("scenarios");
            foreach (var s in plan)
            {
                w.WriteStartObject();
                w.WriteString("name", s.Name);
                w.WriteString("description", s.Description);
                if (s.SkipReason != null) w.WriteString("skipped", s.SkipReason);
                if (s.Baseline != null) w.WriteString("baseline", s.Baseline.Name);
                w.WriteStartArray("cases");
                foreach (var c in s.Cases)
                {
                    w.WriteStartObject();
                    w.WriteString("name", c.Name);
                    w.WriteString("protocol", c.Protocol);
                    w.WriteString("direction", c.Direction);
                    w.WriteNumber("connections", c.Connections);
                    w.WriteString("status", c.Status);
                    w.WriteString("command", Command(c));
                    w.WriteNumber("n", c.N);
                    w.WriteNumber("failed_runs", c.Runs.Count(r => !r.Ok));
                    if (c.N > 0)
                    {
                        Num("median_gbps", c.Gbps); Num("mean_gbps", c.Mean); Num("sd_gbps", c.Sd); Num("cv", c.Cv); Num("ci95_gbps", c.Ci);
                        Num("min_gbps", c.Min); Num("max_gbps", c.Max); Num("q1_gbps", c.Q1); Num("q3_gbps", c.Q3);
                        Num("p5_100ms_gbps", c.P5); Num("p50_100ms_gbps", c.P50); Num("p95_100ms_gbps", c.P95); Num("in_run_cv", c.InRunCv);
                        Num("client_cores", c.ClientCores); Num("server_cores", c.ServerCores); Num("gbps_per_server_core", PerCore(c));
                        Num("requests_per_s", c.ReqPerSec); Num("fairness", c.Jain); Num("rtt_ms", c.RttMs); w.WriteNumber("retransmits", c.Retrans);
                        w.WriteString("verdict", c.Verdict);
                        w.WriteString("reason", c.Reason);
                        w.WriteString("server_tls", c.ServerTls);
                    }
                    if (c.Vs is { } v)
                    {
                        w.WriteStartObject("vs_baseline");
                        w.WriteString("baseline", v.Baseline);
                        Num("diff_pct", v.Pct * 100); Num("ci95_low_pct", v.LowPct * 100); Num("ci95_high_pct", v.HighPct * 100); Num("p", v.P);
                        w.WriteBoolean("significant", v.Significant);
                        w.WriteEndObject();
                    }
                    w.WriteStartArray("findings");
                    foreach (var f in c.Findings) w.WriteStringValue(f);
                    w.WriteEndArray();
                    w.WriteStartArray("notes");
                    foreach (var f in c.Notes) w.WriteStringValue(f);
                    w.WriteEndArray();
                    w.WriteStartArray("runs");
                    foreach (var r in c.Runs)
                    {
                        w.WriteStartObject();
                        w.WriteNumber("round", r.Round);
                        w.WriteString("at", r.At.ToString("yyyy-MM-ddTHH:mm:ss", Inv));
                        if (r.Error != null) w.WriteString("error", r.Error);
                        if (r.Raw != null) { w.WritePropertyName("measurement"); w.WriteRawValue(r.Raw); }
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    // ------------------------------------------------------------ CSV

    private static string Q(string? v) => v == null ? "" : v.Contains(',') || v.Contains('"') || v.Contains('\n') ? $"\"{v.Replace("\"", "\"\"")}\"" : v;

    private static string SummaryCsv(List<Scenario> plan)
    {
        var sb = new StringBuilder("scenario,case,protocol,direction,connections,status,n,failed_runs,median_gbps,mean_gbps,sd_gbps,cv,ci95_gbps,min_gbps,max_gbps,q1_gbps,q3_gbps," +
                                   "p5_100ms_gbps,p50_100ms_gbps,p95_100ms_gbps,in_run_cv,vs_baseline,vs_diff_pct,vs_ci95_low_pct,vs_ci95_high_pct,vs_p,vs_significant," +
                                   "client_cores,server_cores,gbps_per_server_core,requests_per_s,fairness,rtt_ms,retransmits,verdict,server_tls,findings,notes\n");
        foreach (var s in plan)
            foreach (var c in s.Cases)
            {
                bool has = c.N > 0;
                string N(double v, string fmt = "0.000") => has ? F(v, fmt) : "";
                var v = c.Vs;
                sb.AppendJoin(',', Q(s.Name), Q(c.Name), c.Protocol, c.Direction, c.Connections.ToString(Inv), c.Status, c.N.ToString(Inv), c.Runs.Count(r => !r.Ok).ToString(Inv),
                    N(c.Gbps), N(c.Mean), N(c.Sd), N(c.Cv, "0.0000"), N(c.Ci), N(c.Min), N(c.Max), N(c.Q1), N(c.Q3), N(c.P5), N(c.P50), N(c.P95), N(c.InRunCv, "0.0000"),
                    Q(v?.Baseline), v is { } a ? F(a.Pct * 100, "0.00") : "", v is { } b ? F(b.LowPct * 100, "0.00") : "", v is { } d ? F(d.HighPct * 100, "0.00") : "",
                    v is { } e ? F(e.P, "0.0000") : "", v is { } g ? (g.Significant ? "yes" : "no") : "",
                    N(c.ClientCores), N(c.ServerCores), N(PerCore(c)), N(c.ReqPerSec, "0.0"), N(c.Jain, "0.000"), N(c.RttMs), has ? c.Retrans.ToString(Inv) : "",
                    Q(c.Verdict), Q(c.ServerTls), Q(string.Join("; ", c.Findings)), Q(string.Join("; ", c.Notes))).Append('\n');
            }
        return sb.ToString();
    }

    private static string RunsCsv(List<Scenario> plan)
    {
        var sb = new StringBuilder("scenario,case,round,started,ok,error,gbps,client_cores,server_cores,client_top_thread,server_top_thread,server_gbps,rtt_ms,retransmits," +
                                   "requests_per_s,fairness,starved_connections,in_run_cv,verdict,server_tls\n");
        foreach (var s in plan)
            foreach (var c in s.Cases)
                foreach (var r in c.Runs)
                    sb.AppendJoin(',', Q(s.Name), Q(c.Name), r.Round.ToString(Inv), r.At.ToString("yyyy-MM-ddTHH:mm:ss", Inv), r.Ok ? "yes" : "no", Q(r.Error),
                        F(r.Gbps, "0.000"), F(r.ClientCores, "0.000"), F(r.ServerCores, "0.000"), F(r.ClientTop, "0.000"), F(r.ServerTop, "0.000"),
                        r.ServerGbps is { } sg ? F(sg, "0.000") : "", F(r.RttMs, "0.000"), r.Retrans.ToString(Inv), F(r.ReqPerSec, "0.0"), F(r.Jain, "0.000"),
                        r.Starved.ToString(Inv), r.Samples.Length >= 5 ? F(Stat.Cv(r.Samples), "0.0000") : "", Q(r.Verdict), Q(r.ServerTls)).Append('\n');
        return sb.ToString();
    }

    private static string SamplesCsv(List<Scenario> plan)
    {
        var sb = new StringBuilder("scenario,case,round,t_s,gbps\n");
        foreach (var s in plan)
            foreach (var c in s.Cases)
                foreach (var r in c.Runs.Where(r => r.Ok))
                    for (int i = 0; i < r.Samples.Length; i++)
                        sb.AppendJoin(',', Q(s.Name), Q(c.Name), r.Round.ToString(Inv), ((i + 1) * 0.1).ToString("0.0", Inv), F(r.Samples[i], "0.000")).Append('\n');
        return sb.ToString();
    }

    // ------------------------------------------------------------ Markdown

    private static string Markdown(List<Scenario> plan, List<(string Key, string Value)> env, List<(int Round, double Rel, int Runs)> rounds, List<string> roundNotes)
    {
        var sb = new StringBuilder();
        sb.Append("# membench statistical report\n\n**").Append(Counts(plan)).Append("**\n\n");
        foreach (var (k, v) in env) sb.Append("- **").Append(k).Append(":** ").Append(v).Append('\n');
        sb.Append("\nMedian of the runs; ±95% CI of the mean (Student t); CV = run-to-run variation; p5-p95 = spread of 100 ms samples inside the runs; " +
                  "vs baseline: ratio of geometric means, Welch's t-test on log throughput, *significant* when p < 0.05.\n");
        if (rounds.Count > 1)
        {
            sb.Append("\n## Round consistency\n\n| Round | Runs | Speed vs the case medians |\n|---|---|---|\n");
            foreach (var (r, rel, n) in rounds) sb.Append($"| {r} | {n} | {(rel * 100).ToString("0.0", Inv)}% |\n");
            foreach (var n in roundNotes) sb.Append("\n- ").Append(n);
            sb.Append('\n');
        }
        foreach (var s in plan)
        {
            sb.Append("\n## ").Append(s.Name).Append("\n\n").Append(s.Description).Append(".\n\n");
            if (s.SkipReason != null) { sb.Append("Skipped: ").Append(s.SkipReason).Append('\n'); continue; }
            bool req = s.Axis == "object size";
            sb.Append("| Case | n | Median Gb/s | Mean ±95% CI | CV | Min-max | 100 ms p5-p95 | vs baseline | Server cores | Gb/s per server core |")
              .Append(req ? " Requests/s |" : "").Append(" Status |\n|---|---|---|---|---|---|---|---|---|---|").Append(req ? "---|" : "").Append("---|\n");
            foreach (var c in s.Cases)
            {
                if (c.N == 0) { sb.Append($"| {c.Name} | 0 | - | - | - | - | - | - | - | - |{(req ? " - |" : "")} {c.Status} |\n"); continue; }
                string vs = c == s.Baseline ? "baseline" : c.Vs is { } v ? $"{VsText(s, v)} {(v.Significant ? "**significant**" : "not significant")}, {PText(v.P)}" : "-";
                sb.Append($"| {c.Name} | {c.N} | {F(c.Gbps)} | {F(c.Mean)} ±{F(c.Ci)} | {F(c.Cv * 100, "0.0")}% | {F(c.Min)}-{F(c.Max)} | {F(c.P5)}-{F(c.P95)} | {vs} | " +
                          $"{F(c.ServerCores, "0.0")} | {F(PerCore(c), "0.0")} |{(req ? $" {F(c.ReqPerSec, "0")} |" : "")} {c.Status} |\n");
            }
            var notes = s.Cases.Where(c => c.Findings.Count + c.Notes.Count > 0).ToList();
            if (notes.Count > 0)
            {
                sb.Append('\n');
                foreach (var c in notes)
                    sb.Append("- **").Append(c.Name).Append(" (").Append(c.Status).Append("):** ").Append(string.Join("; ", c.Findings.Concat(c.Notes))).Append('\n');
            }
        }
        return sb.ToString();
    }

    // ------------------------------------------------------------ HTML

    private static string H(string? s) => WebUtility.HtmlEncode(s ?? "");
    private static string P(double v) => v.ToString("0.#", Inv);

    /// <summary>Nice upper bound for an axis: 1, 1.2, 1.5, 2, 2.5, 3, 4, 5, 6 or 8 times a power of ten.</summary>
    private static double NiceMax(double v)
    {
        if (v <= 0) return 1;
        double e = Math.Pow(10, Math.Floor(Math.Log10(v)));
        foreach (double m in new[] { 1, 1.2, 1.5, 2, 2.5, 3, 4, 5, 6, 8, 10 }) if (m * e >= v) return m * e;
        return 10 * e;
    }

    /// <summary>One case's runs on a shared scale: min-max line, quartile box, median tick, one dot per run.</summary>
    private static string DotPlot(CaseResult c, double max)
    {
        const int W = 180, Hh = 22;
        double X(double v) => 4 + v / max * (W - 8);
        var sb = new StringBuilder($"<svg class=\"dots\" width=\"{W}\" height=\"{Hh}\" viewBox=\"0 0 {W} {Hh}\" role=\"img\" aria-label=\"{H(c.Name)} runs\">");
        sb.Append($"<line x1=\"{P(X(0))}\" x2=\"{P(X(max))}\" y1=\"{Hh - 2}\" y2=\"{Hh - 2}\" class=\"axis\"/>");
        sb.Append($"<line x1=\"{P(X(c.Min))}\" x2=\"{P(X(c.Max))}\" y1=\"11\" y2=\"11\" class=\"range\"/>");
        if (c.N >= 4) sb.Append($"<rect x=\"{P(X(c.Q1))}\" y=\"6\" width=\"{P(Math.Max(1, X(c.Q3) - X(c.Q1)))}\" height=\"10\" rx=\"2\" class=\"iqr\"/>");
        sb.Append($"<line x1=\"{P(X(c.Gbps))}\" x2=\"{P(X(c.Gbps))}\" y1=\"3\" y2=\"19\" class=\"med\"/>");
        var ok = c.Runs.Where(r => r.Ok).ToList();
        for (int i = 0; i < ok.Count; i++)
            sb.Append($"<circle cx=\"{P(X(ok[i].Gbps))}\" cy=\"11\" r=\"3.5\" class=\"run{(c.Outliers.Contains(i) ? " out" : "")}\">" +
                      $"<title>round {ok[i].Round}: {F(ok[i].Gbps)} Gb/s</title></circle>");
        sb.Append($"<title>median {F(c.Gbps)} Gb/s; runs {F(c.Min)} to {F(c.Max)}; n={c.N}</title></svg>");
        return sb.ToString();
    }

    /// <summary>The 100 ms throughput of one run as a small line (or a full chart for sustained runs).</summary>
    private static string Series(RunResult r, int w, int h, bool axes)
    {
        var s = r.Samples;
        if (s.Length < 3) return "";
        double max = NiceMax(s.Max());
        int left = axes ? 44 : 2, bottom = axes ? 18 : 2, top = axes ? 8 : 2;
        double pw = w - left - 4, ph = h - top - bottom;
        double X(int i) => left + i * pw / (s.Length - 1);
        double Y(double v) => top + ph - v / max * ph;
        var sb = new StringBuilder($"<svg class=\"series\" width=\"{w}\" height=\"{h}\" viewBox=\"0 0 {w} {h}\" role=\"img\" aria-label=\"throughput over time\">");
        if (axes)
        {
            for (int k = 0; k <= 4; k++)
            {
                double v = max * k / 4, y = Y(v);
                sb.Append($"<line x1=\"{left}\" x2=\"{w - 4}\" y1=\"{P(y)}\" y2=\"{P(y)}\" class=\"grid\"/><text x=\"{left - 6}\" y=\"{P(y + 4)}\" class=\"tick\" text-anchor=\"end\">{F(v, "0.#")}</text>");
            }
            double secs = s.Length * 0.1;
            for (int t = 0; t <= (int)secs; t += Math.Max(1, (int)secs / 5))
                sb.Append($"<text x=\"{P(left + t / secs * pw)}\" y=\"{h - 4}\" class=\"tick\" text-anchor=\"middle\">{t}s</text>");
        }
        var pts = string.Join(' ', s.Select((v, i) => $"{P(X(i))},{P(Y(v))}"));
        sb.Append($"<polyline points=\"{pts}\" class=\"line{(axes ? "" : " thin")}\"/>");
        if (axes)
            for (int i = 0; i < s.Length; i++)
                sb.Append($"<rect x=\"{P(X(i) - pw / s.Length / 2)}\" y=\"{top}\" width=\"{P(pw / s.Length)}\" height=\"{P(ph)}\" class=\"hit\"><title>{F((i + 1) * 0.1, "0.0")} s: {F(s[i])} Gb/s</title></rect>");
        else
            sb.Append($"<title>100 ms samples of the round {r.Round} run: {F(s.Min())} to {F(s.Max())} Gb/s</title>");
        sb.Append("</svg>");
        return sb.ToString();
    }

    /// <summary>Median per case along the scenario axis, with each run as a dot and the 95% CI as a whisker.</summary>
    private static string AxisChart(Scenario sc)
    {
        var pts = sc.Cases.Where(c => c.N > 0 && !double.IsNaN(c.X)).OrderBy(c => c.X).ToList();
        if (pts.Count < 2) return "";
        const int W = 640, Hh = 250, L = 56, R = 16, T = 14, B = 40;
        double max = NiceMax(pts.Max(c => Math.Max(c.Max, c.Mean + (double.IsNaN(c.Ci) ? 0 : c.Ci))));
        double pw = W - L - R, ph = Hh - T - B;
        double X(int i) => L + (pts.Count == 1 ? pw / 2 : i * pw / (pts.Count - 1));   // one step per case (counts and sizes double)
        double Y(double v) => T + ph - v / max * ph;
        var sb = new StringBuilder($"<div class=\"chart\"><svg viewBox=\"0 0 {W} {Hh}\" role=\"img\" aria-label=\"{H(sc.Name)}: throughput by {sc.Axis}\">");
        for (int k = 0; k <= 5; k++)
        {
            double v = max * k / 5, y = Y(v);
            sb.Append($"<line x1=\"{L}\" x2=\"{W - R}\" y1=\"{P(y)}\" y2=\"{P(y)}\" class=\"grid{(k == 0 ? " base" : "")}\"/>" +
                      $"<text x=\"{L - 8}\" y=\"{P(y + 4)}\" class=\"tick\" text-anchor=\"end\">{F(v, "0.##")}</text>");
        }
        sb.Append($"<text transform=\"translate(14 {P(T + ph / 2)}) rotate(-90)\" class=\"axislabel\" text-anchor=\"middle\">Gb/s</text>");
        sb.Append($"<text x=\"{P(L + pw / 2)}\" y=\"{Hh - 4}\" class=\"axislabel\" text-anchor=\"middle\">{H(sc.Axis)}</text>");
        for (int i = 0; i < pts.Count; i++)
            sb.Append($"<text x=\"{P(X(i))}\" y=\"{T + ph + 16}\" class=\"tick\" text-anchor=\"middle\">{H(pts[i].XLabel)}</text>");
        // whiskers and run dots under the line
        for (int i = 0; i < pts.Count; i++)
        {
            var c = pts[i];
            if (c.N >= 2 && !double.IsNaN(c.Ci))
            {
                double lo = Math.Max(0, c.Mean - c.Ci), hi = c.Mean + c.Ci;
                sb.Append($"<line x1=\"{P(X(i))}\" x2=\"{P(X(i))}\" y1=\"{P(Y(lo))}\" y2=\"{P(Y(hi))}\" class=\"ci\"/>" +
                          $"<line x1=\"{P(X(i) - 5)}\" x2=\"{P(X(i) + 5)}\" y1=\"{P(Y(lo))}\" y2=\"{P(Y(lo))}\" class=\"ci\"/>" +
                          $"<line x1=\"{P(X(i) - 5)}\" x2=\"{P(X(i) + 5)}\" y1=\"{P(Y(hi))}\" y2=\"{P(Y(hi))}\" class=\"ci\"/>");
            }
            foreach (var r in c.Runs.Where(r => r.Ok))
                sb.Append($"<circle cx=\"{P(X(i) + 9)}\" cy=\"{P(Y(r.Gbps))}\" r=\"2.5\" class=\"run small\"><title>round {r.Round}: {F(r.Gbps)} Gb/s</title></circle>");
        }
        sb.Append($"<polyline points=\"{string.Join(' ', pts.Select((c, i) => $"{P(X(i))},{P(Y(c.Gbps))}"))}\" class=\"line\"/>");
        for (int i = 0; i < pts.Count; i++)
        {
            var c = pts[i];
            sb.Append($"<circle cx=\"{P(X(i))}\" cy=\"{P(Y(c.Gbps))}\" r=\"5\" class=\"pt\"/>");
            sb.Append($"<rect x=\"{P(X(i) - pw / pts.Count / 2)}\" y=\"{T}\" width=\"{P(pw / pts.Count)}\" height=\"{P(ph)}\" class=\"hit\">" +
                      $"<title>{H(c.Name)}: median {F(c.Gbps)} Gb/s, mean {F(c.Mean)} ±{F(c.Ci)} (95% CI), n={c.N}{(c.ReqPerSec > 0 && sc.Axis == "object size" ? $", {F(c.ReqPerSec, "0")} requests/s" : "")}</title></rect>");
        }
        var best = pts.MaxBy(c => c.Gbps)!;
        int bi = pts.IndexOf(best);
        sb.Append($"<text x=\"{P(Math.Min(X(bi), W - R - 40))}\" y=\"{P(Y(best.Gbps) - 10)}\" class=\"label\" text-anchor=\"middle\">{F(best.Gbps, "0.#")}</text>");
        sb.Append("</svg><div class=\"legend\"><span><i class=\"k line\"></i>median</span><span><i class=\"k ci\"></i>95% CI of the mean</span><span><i class=\"k dot\"></i>one run</span></div></div>");
        return sb.ToString();
    }

    private static string Html(List<Scenario> plan, List<(string Key, string Value)> env, List<(int Round, double Rel, int Runs)> rounds, List<string> roundNotes)
    {
        int C(string st) => plan.Sum(x => x.Cases.Count(c => c.Status == st));
        var sb = new StringBuilder();
        sb.Append("""
<!doctype html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<title>membench report</title>
<style>
:root{color-scheme:light;--bg:#f7f7f5;--card:#fff;--text:#191919;--muted:#666;--line:#e4e4df;--grid:#ecece8;--series:#257de0;--series-soft:rgba(37,125,224,.18);--pass:#1f8a4c;--warn:#a86a00;--fail:#c53030;--skip:#7a7a75}
@media (prefers-color-scheme:dark){:root:where(:not([data-theme="light"])){color-scheme:dark;--bg:#141413;--card:#1e1e1c;--text:#efefef;--muted:#9c9c9c;--line:#33332f;--grid:#2a2a27;--series:#338ced;--series-soft:rgba(51,140,237,.25);--pass:#4cc38a;--warn:#e0a84a;--fail:#f07070;--skip:#7d7d78}}
:root[data-theme="dark"]{color-scheme:dark;--bg:#141413;--card:#1e1e1c;--text:#efefef;--muted:#9c9c9c;--line:#33332f;--grid:#2a2a27;--series:#338ced;--series-soft:rgba(51,140,237,.25);--pass:#4cc38a;--warn:#e0a84a;--fail:#f07070;--skip:#7d7d78}
*{box-sizing:border-box}body{margin:0;background:var(--bg);color:var(--text);font:14px/1.45 system-ui,-apple-system,"Segoe UI",sans-serif}
main{max-width:1240px;margin:0 auto;padding:24px 16px 48px}h1{font-size:22px;margin:0 0 4px}h2{font-size:17px;margin:0}h3{font-size:14px;margin:14px 0 6px}
.sub{color:var(--muted);margin:0 0 16px}.chips{display:flex;gap:8px;flex-wrap:wrap;margin:12px 0 20px}
.chip{padding:6px 12px;border-radius:999px;background:var(--card);border:1px solid var(--line);font-weight:600}
.chip b{font-size:16px;margin-right:4px}.card{background:var(--card);border:1px solid var(--line);border-radius:10px;padding:16px;margin:0 0 16px;overflow-x:auto}
.grid2{display:grid;grid-template-columns:repeat(auto-fit,minmax(320px,1fr));gap:16px}
dl{display:grid;grid-template-columns:max-content 1fr;gap:4px 16px;margin:0}dt{color:var(--muted)}dd{margin:0}
table{width:100%;border-collapse:collapse;margin-top:10px}table.cases{min-width:1180px}table.cases td:first-child{min-width:240px;max-width:360px}td.vs{min-width:150px}th,td{text-align:left;padding:6px 8px;border-top:1px solid var(--line);vertical-align:middle}
th{color:var(--muted);font-weight:500;font-size:12px;border-top:0;white-space:nowrap}td.n{text-align:right;font-variant-numeric:tabular-nums;white-space:nowrap}
.big{font-weight:650}.badge{display:inline-block;padding:1px 8px;border-radius:999px;font-size:12px;font-weight:700;color:#fff}
.PASS{background:var(--pass)}.WARN{background:var(--warn)}.FAIL{background:var(--fail)}.SKIP{background:var(--skip)}
.find{color:var(--muted);font-size:12px;margin-top:2px}.find.WARN{color:var(--warn);background:none}.find.FAIL{color:var(--fail);background:none}
.desc{color:var(--muted);margin:2px 0 0}.sig{font-weight:650}.ns{color:var(--muted)}code{font-size:12px}
svg text{fill:var(--muted);font:11px system-ui,sans-serif}svg .label{fill:var(--text);font-weight:650}svg .axislabel{font-size:11px}
svg .grid{stroke:var(--grid);stroke-width:1}svg .grid.base,svg .axis{stroke:var(--line);stroke-width:1}
svg .line{fill:none;stroke:var(--series);stroke-width:2;stroke-linejoin:round}svg .line.thin{stroke-width:1.5}
svg .pt{fill:var(--series);stroke:var(--card);stroke-width:2}svg .ci{stroke:var(--text);stroke-width:1.5;opacity:.55}
svg .run{fill:var(--card);stroke:var(--series);stroke-width:1.5}svg .run.small{stroke-width:1.2;opacity:.8}svg .run.out{stroke:var(--fail)}
svg .range{stroke:var(--muted);stroke-width:1.5;opacity:.6}svg .iqr{fill:var(--series-soft)}svg .med{stroke:var(--text);stroke-width:2}
svg .hit{fill:transparent}svg .hit:hover{fill:var(--series-soft);opacity:.4}
.chart{max-width:680px;margin:10px 0 4px}.chart svg{width:100%;height:auto}
.legend{display:flex;gap:16px;flex-wrap:wrap;color:var(--muted);font-size:12px;margin:2px 0 0 56px}
.legend .k{display:inline-block;width:14px;height:0;vertical-align:middle;margin-right:6px}.k.line{border-top:2px solid var(--series)}.k.ci{border-top:2px solid var(--muted)}
.k.dot{width:8px!important;height:8px!important;border-radius:50%;border:1.5px solid var(--series)}
.explain{color:var(--muted);font-size:13px}.explain b{color:var(--text);font-weight:600}
@media (max-width:700px){.legend{margin-left:0}}
</style></head><body><main>
<h1>membench statistical report</h1>
""");
        sb.Append($"<p class=\"sub\">{H(env.First(e => e.Key == "Server").Value)} &middot; {H(env.First(e => e.Key == "Started").Value)}</p>");
        sb.Append("<div class=\"chips\">");
        foreach (var (st, label) in new[] { ("PASS", "passed"), ("WARN", "warnings"), ("FAIL", "failed"), ("SKIP", "skipped") })
            sb.Append($"<span class=\"chip\"><b>{C(st)}</b><span class=\"badge {st}\">{label}</span></span>");
        sb.Append("</div>");

        // key results: the best case of every scenario
        sb.Append("<section class=\"card\"><h2>Key results</h2><table><tr><th>Scenario</th><th>Best case</th><th class=\"n\">Median</th><th class=\"n\">95% CI of the mean</th><th class=\"n\">CV</th><th class=\"n\">Runs</th></tr>");
        foreach (var s in plan.Where(s => s.Cases.Any(c => c.N > 0)))
        {
            var b = s.Cases.Where(c => c.N > 0).MaxBy(c => c.Gbps)!;
            sb.Append($"<tr><td>{H(s.Name)}</td><td>{H(b.Name)}</td><td class=\"n big\">{F(b.Gbps)} Gb/s</td><td class=\"n\">{(b.N > 1 ? $"{F(b.Mean)} ±{F(b.Ci)}" : "-")}</td>" +
                      $"<td class=\"n\">{F(b.Cv * 100, "0.0")}%</td><td class=\"n\">{b.N}</td></tr>");
        }
        sb.Append("</table></section>");

        sb.Append("<div class=\"grid2\"><section class=\"card\"><h2>Environment</h2><dl style=\"margin-top:10px\">");
        foreach (var (k, v) in env) sb.Append($"<dt>{H(k)}</dt><dd>{H(v)}</dd>");
        sb.Append("</dl></section><section class=\"card explain\"><h2 style=\"color:var(--text)\">How to read it</h2>");
        sb.Append("<p><b>Median</b>: the middle run; the headline number, robust against a single bad run. ");
        sb.Append("<b>Mean ±95% CI</b>: an interval built this way contains the true mean in 95% of repeated experiments (Student t over the runs, which are assumed independent). ");
        sb.Append("<b>CV</b>: run-to-run variation (sd / mean); above 10% the case is flagged unstable. ");
        sb.Append("<b>100 ms p5-p95</b>: how much throughput swings inside a run. ");
        sb.Append("<b>vs baseline</b>: ratio to the scenario's reference case (geometric means, Welch's t-test on log throughput) with its 95% CI; <b>significant</b> when p &lt; 0.05, otherwise the difference is within the noise. ");
        sb.Append("On connection sweeps it is the speedup over 1 connection (x2.0 = twice as fast).</p>");
        sb.Append("<p>Every round runs all cases once in a new random order, so slow periods on the host spread over all cases instead of biasing one. Cases whose CI stays wider than ±5% get extra rounds.</p>");
        if (rounds.Count > 1)
        {
            sb.Append("<h3 style=\"color:var(--text)\">Round consistency</h3><table><tr><th>Round</th><th class=\"n\">Runs</th><th class=\"n\">Speed vs case medians</th></tr>");
            foreach (var (r, rel, n) in rounds) sb.Append($"<tr><td>{r}</td><td class=\"n\">{n}</td><td class=\"n\">{F(rel * 100, "0.0")}%</td></tr>");
            sb.Append("</table>");
            foreach (var n in roundNotes) sb.Append($"<p class=\"find WARN\">{H(n)}</p>");
        }
        sb.Append("</section></div>");

        foreach (var s in plan)
        {
            sb.Append($"<section class=\"card\"><h2>{H(s.Name)}</h2><p class=\"desc\">{H(s.Description)}{(s.Baseline != null ? $". Baseline: {H(s.Baseline.Name)}" : "")}</p>");
            if (s.SkipReason != null) { sb.Append($"<p class=\"find\">Skipped: {H(s.SkipReason)}</p></section>"); continue; }
            if (s.Axis != null) sb.Append(AxisChart(s));
            double max = NiceMax(s.Cases.Where(c => c.N > 0).Select(c => c.Max).DefaultIfEmpty(1).Max());
            bool req = s.Axis == "object size";
            sb.Append($"<table class=\"cases\"><tr><th>Case</th><th class=\"n\">n</th><th class=\"n\">Median</th><th class=\"n\">Mean ±95% CI</th><th class=\"n\">CV</th>" +
                      $"<th>Runs (0 to {F(max, "0.##")} Gb/s)</th><th>Inside a run</th><th class=\"n\">100 ms p5-p95</th><th>vs baseline</th>" +
                      $"<th class=\"n\">Server cores</th><th class=\"n\">Gb/s per server core</th>{(req ? "<th class=\"n\">Requests/s</th>" : "")}<th>Status</th></tr>");
            foreach (var c in s.Cases)
            {
                sb.Append($"<tr><td>{H(c.Name)}");
                foreach (var f in c.Findings) sb.Append($"<div class=\"find{(c.Status is "WARN" or "FAIL" ? " " + c.Status : "")}\">{H(f)}</div>");
                foreach (var f in c.Notes) sb.Append($"<div class=\"find\">{H(f)}</div>");
                if (c.N > 0)
                {
                    var bits = new List<string>();
                    if (c.Verdict != null) bits.Add(c.Verdict);
                    if (c.Connections > 1) bits.Add($"fairness {F(c.Jain, "0.00")}");
                    if (c.RttMs > 0) bits.Add($"rtt {F(c.RttMs, "0.###")} ms");
                    if (c.Retrans > 0) bits.Add($"{c.Retrans} retransmits");
                    bits.Add($"client {F(c.ClientCores, "0.0")} cores");
                    sb.Append($"<div class=\"find\" title=\"{H(c.Reason)}\">{H(string.Join(" · ", bits))}</div>");
                }
                if (c.N == 0)
                {
                    sb.Append($"</td><td class=\"n\">0</td><td colspan=\"{(req ? 10 : 9)}\"></td><td><span class=\"badge {c.Status}\">{c.Status}</span></td></tr>");
                    continue;
                }
                string vs = c == s.Baseline ? "<span class=\"ns\">baseline</span>"
                    : c.Vs is { } v ? $"<span class=\"{(v.Significant ? "sig" : "ns")}\">{H(VsText(s, v, false))}</span><div class=\"find\">{H(VsText(s, v).Split(' ', 2)[1])} &middot; {(v.Significant ? "significant" : "not significant")}, {PText(v.P)}</div>"
                    : "-";
                sb.Append($"</td><td class=\"n\">{c.N}{(c.Runs.Count > c.N ? $" <span class=\"find FAIL\">+{c.Runs.Count - c.N} failed</span>" : "")}</td>" +
                          $"<td class=\"n big\">{F(c.Gbps)} Gb/s</td><td class=\"n\">{(c.N > 1 ? $"{F(c.Mean)} ±{F(c.Ci)}" : F(c.Mean))}</td><td class=\"n\">{F(c.Cv * 100, "0.0")}%</td>" +
                          $"<td>{DotPlot(c, max)}</td><td>{(c.Typical is { } t && !s.Sustained ? Series(t, 120, 24, false) : "")}</td>" +
                          $"<td class=\"n\">{F(c.P5)}-{F(c.P95)}</td><td class=\"vs\">{vs}</td>" +
                          $"<td class=\"n\">{F(c.ServerCores, "0.0")}</td><td class=\"n\">{F(PerCore(c), "0.0")}</td>" +
                          $"{(req ? $"<td class=\"n\">{F(c.ReqPerSec, "#,0")}</td>" : "")}<td><span class=\"badge {c.Status}\">{c.Status}</span></td></tr>");
            }
            sb.Append("</table>");
            if (s.Sustained)
                foreach (var c in s.Cases.Where(c => c.Typical != null))
                    sb.Append($"<h3>{H(c.Name)}: every 100 ms of the median run (round {c.Typical!.Round}), Gb/s</h3><div class=\"chart\">{Series(c.Typical, 680, 200, true)}</div>");
            sb.Append("</section>");
        }
        sb.Append("<p class=\"find\">Every run is in runs.csv, every 100 ms sample in samples.csv, raw measurements in results.json and runs.jsonl; the console output is in log.txt. " +
                  "Re-run one case with its command from results.json (without --json) to watch it live.</p>");
        sb.Append("</main></body></html>\n");
        return sb.ToString();
    }

    /// <summary>Writes to the console and the log file at once.</summary>
    private sealed class Tee(TextWriter a, TextWriter b) : TextWriter
    {
        public override Encoding Encoding => a.Encoding;
        public override void Write(char value) { a.Write(value); b.Write(value); }
        public override void Write(string? value) { a.Write(value); b.Write(value); }
        public override void WriteLine(string? value) { a.WriteLine(value); b.WriteLine(value); }
        public override void WriteLine() { a.WriteLine(); b.WriteLine(); }
        public override void Flush() { a.Flush(); b.Flush(); }
    }
}
