using System.Text;
using System.Text.Json;
using static MemBench.Output;

namespace MemBench;

/// <summary>Report files of `membench system` and `membench impact` (impact when app is set).</summary>
internal sealed class SystemReport(List<MetricResult> metrics, List<MetricResult> machine, List<Usage> quiet, List<Usage> load,
                                   List<(string Key, string Value)> env, List<string> notes, string? app)
{
    private readonly bool _impact = app != null;

    /// <summary>One sentence: the biggest slowdowns, or that there are none.</summary>
    public static string Headline(List<MetricResult> metrics)
    {
        var hit = metrics.Where(m => m.Status is "EFFECT").OrderBy(m => m.Speed.Mid).ToList();
        int small = metrics.Count(m => m.Status == "SMALL"), none = metrics.Count(m => m.Status == "NONE"), unclear = metrics.Count(m => m.Status == "UNCLEAR"), better = metrics.Count(m => m.Status == "BETTER");
        string rest = string.Join(", ", new[]
        {
            small > 0 ? $"{small} slightly slower (under 5%)" : null, better > 0 ? $"{better} faster" : null, none > 0 ? $"{none} without an effect" : null, unclear > 0 ? $"{unclear} unclear" : null,
        }.Where(x => x != null));
        if (hit.Count == 0 && unclear > metrics.Count / 2)
            return $"cannot tell: {unclear} of {metrics.Count} measurements vary too much. Use more rounds (MEMBENCH_ROUNDS) or a quieter machine" + (small + better + none > 0 ? $". Others: {rest.Replace($", {unclear} unclear", "")}" : "") + ".";
        string main = hit.Count == 0 ? "no clear slowdown of 5% or more"
            : $"the app slows down {hit.Count} of {metrics.Count} measurements; most: " + string.Join(", ", hit.Take(3).Select(m => $"{m.Def.Name} ({Signed(m.Pct * 100)})"));
        return main + (rest.Length > 0 ? $". Others: {rest}" : "") + ".";
    }

    private static Stat.Comparison? Diff(MetricResult m) => Stat.Paired(m.On.Zip(m.Off, (on, off) => on - off).ToArray());

    private IEnumerable<(string Name, Func<Usage, double> Get, string Unit)> UseRows()
    {
        yield return ("CPU", u => u.CpuSeconds, "cores");
        yield return ("Memory", u => u.MemoryBytes / (1 << 20), "MiB");
        yield return ("Disk reads", u => u.ReadBytes / 1e6, "MB/s");
        yield return ("Disk writes", u => u.WriteBytes / 1e6, "MB/s");
        yield return ("Processes", u => u.Processes, "");
        if (!OperatingSystem.IsMacOS()) yield return ("Threads", u => u.Threads, "");
    }

    /// <summary>Median over the rounds; counts of processes and threads (no unit) without decimals.</summary>
    private static string Use(List<Usage> rounds, Func<Usage, double> get, string unit) =>
        Stat.Median(rounds.Select(get)) is var v && unit.Length == 0 ? v.ToString("#,0", Inv) : Num(v);

    // ------------------------------------------------------------ data files

    public string Json()
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            void N(string k, double v) { if (double.IsFinite(v)) w.WriteNumber(k, Math.Round(v, 6)); else w.WriteNull(k); }
            void Arr(string k, IEnumerable<double> v) { w.WriteStartArray(k); foreach (var x in v) if (double.IsFinite(x)) w.WriteNumberValue(Math.Round(x, 6)); else w.WriteNullValue(); w.WriteEndArray(); }
            w.WriteStartObject();
            w.WriteString("kind", _impact ? "impact" : "system");
            if (app != null) { w.WriteString("app", app); w.WriteString("summary", Headline(metrics)); }
            w.WriteStartObject("environment");
            foreach (var (k, v) in env) w.WriteString(k.ToLowerInvariant().Replace(' ', '_'), v);
            w.WriteEndObject();
            w.WriteStartArray("notes"); foreach (var n in notes) w.WriteStringValue(n); w.WriteEndArray();
            w.WriteStartArray("metrics");
            foreach (var m in metrics)
            {
                w.WriteStartObject();
                w.WriteString("id", m.Def.Id); w.WriteString("group", m.Def.Group); w.WriteString("name", m.Def.Name); w.WriteString("unit", m.Def.Unit);
                w.WriteBoolean("higher_is_better", m.Def.HigherIsBetter);
                if (!_impact)
                {
                    N("median", m.MedianOff); N("mean", Stat.Mean(m.Off)); N("ci95", Stat.Ci95(m.Off)); N("cv", Stat.Cv(m.Off));
                    Arr("values", m.Off);
                }
                else
                {
                    N("median_off", m.MedianOff); N("median_on", m.MedianOn);
                    N("change_pct", m.Pct * 100); N("ci95_low_pct", m.LowPct * 100); N("ci95_high_pct", m.HighPct * 100);
                    N("p", m.Change?.P ?? double.NaN); N("p_adjusted", m.Q); w.WriteString("result", m.StatusText);
                    Arr("off", m.Off); Arr("on", m.On);
                }
                w.WriteEndObject();
            }
            w.WriteEndArray();
            if (_impact)
            {
                w.WriteStartArray("machine_when_quiet");
                foreach (var m in machine)
                {
                    w.WriteStartObject();
                    w.WriteString("name", m.Def.Name); w.WriteString("unit", m.Def.Unit); N("median_off", m.MedianOff); N("median_on", m.MedianOn);
                    var d = Diff(m); N("difference", d?.Diff ?? double.NaN); N("ci95_low", d?.Low ?? double.NaN); N("ci95_high", d?.High ?? double.NaN);
                    Arr("off", m.Off); Arr("on", m.On);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                foreach (var (key, list) in new[] { ("app_use_when_quiet", quiet), ("app_use_during_tests", load) })
                {
                    w.WriteStartArray(key);
                    foreach (var u in list)
                    {
                        w.WriteStartObject();
                        N("cpu_cores", u.CpuSeconds); N("memory_bytes", u.MemoryBytes); N("read_bytes_per_s", u.ReadBytes); N("write_bytes_per_s", u.WriteBytes);
                        w.WriteNumber("processes", u.Processes); w.WriteNumber("threads", u.Threads);
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                }
            }
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string R(double v) => double.IsFinite(v) ? v.ToString("0.######", Inv) : "";

    public string SummaryCsv()
    {
        var sb = new StringBuilder(_impact ? "group,test,unit,better,rounds,median_app_off,median_app_on,change_pct,ci95_low_pct,ci95_high_pct,p,p_adjusted,result\n"
                                           : "group,test,unit,better,rounds,median,mean,ci95,cv,min,max\n");
        foreach (var m in metrics)
        {
            sb.AppendJoin(',', Csv(m.Def.Group), Csv(m.Def.Name), Csv(m.Def.Unit), m.Def.HigherIsBetter ? "higher" : "lower", m.Off.Count.ToString(Inv)).Append(',');
            if (_impact) sb.AppendJoin(',', R(m.MedianOff), R(m.MedianOn), R(m.Pct * 100), R(m.LowPct * 100), R(m.HighPct * 100), R(m.Change?.P ?? double.NaN), R(m.Q), m.StatusText);
            else sb.AppendJoin(',', R(m.MedianOff), R(Stat.Mean(m.Off)), R(Stat.Ci95(m.Off)), R(Stat.Cv(m.Off)), R(m.Off.Min()), R(m.Off.Max()));
            sb.Append('\n');
        }
        return sb.ToString();
    }

    public string RunsCsv()
    {
        var sb = new StringBuilder(_impact ? "group,test,unit,round,app_off,app_on\n" : "group,test,unit,round,value\n");
        foreach (var m in metrics.Concat(machine))
            for (int i = 0; i < m.Off.Count; i++)
                sb.AppendJoin(',', Csv(m.Def.Group), Csv(m.Def.Name), Csv(m.Def.Unit), (i + 1).ToString(Inv), R(m.Off[i])).Append(_impact ? $",{R(m.On[i])}\n" : "\n");
        return sb.ToString();
    }

    // ------------------------------------------------------------ Markdown

    private const string HowImpact = "Every round measures the machine with the app off and on; the change is the mean of the per-round ratios with its 95% confidence interval (paired t-test on logarithms). " +
        "A test is called slower only when the p-value, adjusted for the number of tests (Benjamini-Hochberg), is below 0.05. \"No effect\" means the whole interval lies within ±5%; \"unclear\" means these rounds cannot tell.";

    public string Markdown()
    {
        var sb = new StringBuilder(_impact ? "# membench impact report\n\n" : "# membench system report\n\n");
        if (app != null) sb.Append("**App:** ").Append(app).Append("\n\n**").Append(Headline(metrics)).Append("**\n\n");
        foreach (var (k, v) in env) sb.Append("- **").Append(k).Append(":** ").Append(v).Append('\n');
        foreach (var n in notes) sb.Append("- Note: ").Append(n).Append('\n');
        sb.Append('\n');
        if (_impact)
        {
            sb.Append("| Test | App off | App on | Change | 95% CI | p (adjusted) | Result |\n|---|---|---|---|---|---|---|\n");
            foreach (var m in metrics)
                sb.Append($"| {m.Def.Name} ({m.Def.Unit}) | {Num(m.MedianOff)} | {Num(m.MedianOn)} | {Signed(m.Pct * 100)} | {Signed(m.LowPct * 100)} to {Signed(m.HighPct * 100)} | {PText(m.Q)} | {m.StatusText} |\n");
            sb.Append('\n').Append(HowImpact).Append("\n\n## The machine while nothing but the app is working\n\n| | App off | App on | Difference (95% CI) |\n|---|---|---|---|\n");
            foreach (var m in machine) sb.Append($"| {m.Def.Name} ({m.Def.Unit}) | {Num(m.MedianOff)} | {Num(m.MedianOn)} | {DiffText(m)} |\n");
            if (quiet.Count > 0)
            {
                sb.Append("\n## What the app itself uses\n\n| | By itself | During the tests |\n|---|---|---|\n");
                foreach (var (name, get, unit) in UseRows()) sb.Append($"| {name}{(unit.Length > 0 ? $" ({unit})" : "")} | {Use(quiet, get, unit)} | {Use(load, get, unit)} |\n");
            }
        }
        else
        {
            sb.Append("| Test | Median | Mean ±95% CI | CV | Better | What it measures |\n|---|---|---|---|---|---|\n");
            foreach (var m in metrics)
                sb.Append($"| {m.Def.Name} | {Num(m.MedianOff)} {m.Def.Unit} | {Num(Stat.Mean(m.Off))} ±{Num(Stat.Ci95(m.Off))} | {(Stat.Cv(m.Off) * 100).ToString("0.0", Inv)}% | {(m.Def.HigherIsBetter ? "higher" : "lower")} | {m.Def.What} |\n");
        }
        return sb.ToString();
    }

    private static string DiffText(MetricResult m) => Diff(m) is { } d ? $"{(d.Diff >= 0 ? "+" : "-")}{Num(Math.Abs(d.Diff))} ({Num(d.Low)} to {Num(d.High)})" : "-";

    // ------------------------------------------------------------ HTML

    private static string P(double v) => v.ToString("0.#", Inv);

    /// <summary>Speed with the app on as a share of the speed without it: a dot per test, its 95% CI, and 100% as the reference.</summary>
    private string SpeedChart()
    {
        const int Row = 24, L = 270, W = 860, R = 60, T = 26;
        var rows = metrics.Where(m => m.Change != null).ToList();
        int hgt = T + rows.Count * Row + 30;
        double max = Math.Clamp(Math.Ceiling(rows.Max(m => Math.Max(m.Speed.Mid * 1.05, Math.Min(m.Speed.High, 1.5))) * 5) / 5, 1.2, 3);
        double X(double v) => L + Math.Clamp(v, 0, max) / max * (W - L - R);
        var sb = new StringBuilder($"<div class=\"chart\" style=\"max-width:{W}px\"><svg viewBox=\"0 0 {W} {hgt}\" role=\"img\" aria-label=\"Speed with the app on compared with the app off\">");
        for (double v = 0; v <= max + 1e-9; v += max > 2 ? 0.5 : 0.2)
            sb.Append($"<line x1=\"{P(X(v))}\" x2=\"{P(X(v))}\" y1=\"{T - 6}\" y2=\"{hgt - 24}\" class=\"grid\"/><text x=\"{P(X(v))}\" y=\"{hgt - 8}\" class=\"tick\" text-anchor=\"middle\">{v * 100:0}%</text>");
        sb.Append($"<line x1=\"{P(X(1))}\" x2=\"{P(X(1))}\" y1=\"{T - 8}\" y2=\"{hgt - 24}\" class=\"ref\"/><text x=\"{P(X(1))}\" y=\"12\" class=\"tick\" text-anchor=\"middle\">same as without the app</text>");
        for (int i = 0; i < rows.Count; i++)
        {
            var m = rows[i];
            var (mid, lo, hi) = m.Speed;
            double y = T + i * Row + Row / 2.0;
            bool real = m.Status is "EFFECT" or "SMALL" or "BETTER";
            sb.Append($"<text x=\"{L - 12}\" y=\"{P(y + 4)}\" class=\"name\" text-anchor=\"end\">{H(m.Def.Name)}</text>");
            sb.Append($"<line x1=\"{P(X(lo))}\" x2=\"{P(X(hi))}\" y1=\"{P(y)}\" y2=\"{P(y)}\" class=\"ci\"/><circle cx=\"{P(X(mid))}\" cy=\"{P(y)}\" r=\"5\" class=\"{(real ? "pt" : "off")}\"/>");
            sb.Append($"<text x=\"{W - R + 8}\" y=\"{P(y + 4)}\" class=\"{(real ? "label" : "tick")}\">{mid * 100:0}%</text>");
            sb.Append($"<rect x=\"0\" y=\"{P(y - Row / 2.0)}\" width=\"{W}\" height=\"{Row}\" class=\"hit\"><title>{H(m.Def.Name)}: {Num(m.MedianOff)} to {Num(m.MedianOn)} {H(m.Def.Unit)} ({Signed(m.Pct * 100)}); speed {mid * 100:0.0}% [{lo * 100:0.0}, {hi * 100:0.0}], {m.StatusText}</title></rect>");
        }
        sb.Append("</svg><div class=\"legend\" style=\"margin-left:0\"><span><i class=\"k dot\" style=\"background:var(--series)\"></i>real difference</span><span><i class=\"k dot\" style=\"background:var(--muted);border-color:var(--muted)\"></i>none, or cannot tell</span><span><i class=\"k ci\"></i>95% confidence interval</span></div></div>");
        return sb.ToString();
    }

    /// <summary>Every round of one metric on its own scale: hollow dots with the app off, filled ones with it on.</summary>
    private static string Rounds(MetricResult m)
    {
        const int W = 170, Hh = 26;
        double max = m.Off.Concat(m.On).DefaultIfEmpty(1).Max();
        double X(double v) => 5 + (max > 0 ? v / max : 0) * (W - 10);
        var sb = new StringBuilder($"<svg width=\"{W}\" height=\"{Hh}\" viewBox=\"0 0 {W} {Hh}\" role=\"img\" aria-label=\"{H(m.Def.Name)}, every round\"><line x1=\"5\" x2=\"{W - 5}\" y1=\"{Hh - 1}\" y2=\"{Hh - 1}\" class=\"axis\"/>");
        for (int i = 0; i < m.Off.Count; i++)
        {
            sb.Append($"<circle cx=\"{P(X(m.Off[i]))}\" cy=\"{(m.On.Count > 0 ? 7 : 12)}\" r=\"3.5\" class=\"run\"><title>round {i + 1}{(m.On.Count > 0 ? ", app off" : "")}: {Num(m.Off[i])} {H(m.Def.Unit)}</title></circle>");
            if (i < m.On.Count) sb.Append($"<circle cx=\"{P(X(m.On[i]))}\" cy=\"18\" r=\"3.5\" class=\"pt\" style=\"stroke-width:1\"><title>round {i + 1}, app on: {Num(m.On[i])} {H(m.Def.Unit)}</title></circle>");
        }
        return sb.Append("</svg>").ToString();
    }

    public string Html()
    {
        var sb = new StringBuilder(_impact ? HtmlHead("membench impact report", "What the app costs this machine") : HtmlHead("membench system report", "How fast this machine is"));
        sb.Append($"<p class=\"sub\">{H(app ?? env.First(e => e.Key == "Host").Value)} &middot; {H(env.First(e => e.Key == "Started").Value)}</p>");
        if (_impact)
        {
            sb.Append("<div class=\"chips\">");
            foreach (var (st, label) in new[] { ("EFFECT", "slower"), ("SMALL", "slightly slower"), ("BETTER", "faster"), ("NONE", "no effect"), ("UNCLEAR", "unclear") })
                sb.Append($"<span class=\"chip\"><b>{metrics.Count(m => m.Status == st)}</b><span class=\"badge {st}\">{label}</span></span>");
            sb.Append($"</div><section class=\"card\"><h2>Speed with the app on</h2><p class=\"desc\">{H(char.ToUpperInvariant(Headline(metrics)[0]) + Headline(metrics)[1..])} 100% = as fast as without the app; latencies are shown as speed too, so further left is always worse.</p>{SpeedChart()}</section>");
        }
        foreach (var n in notes) sb.Append($"<p class=\"find WARN\">{H(n)}</p>");

        if (_impact)
        {
            sb.Append("<div class=\"grid2\">");
            if (quiet.Count > 0)
            {
                sb.Append("<section class=\"card\"><h2>What the app itself uses</h2><table><tr><th></th><th class=\"n\">By itself</th><th class=\"n\">During the tests</th></tr>");
                foreach (var (name, get, unit) in UseRows())
                    sb.Append($"<tr><td>{name}</td><td class=\"n\">{Use(quiet, get, unit)} {unit}</td><td class=\"n\">{Use(load, get, unit)} {unit}</td></tr>");
                sb.Append("</table></section>");
            }
            sb.Append("<section class=\"card\"><h2>The machine while only the app is working</h2><table><tr><th></th><th class=\"n\">App off</th><th class=\"n\">App on</th><th class=\"n\">Difference (95% CI)</th></tr>");
            foreach (var m in machine)
                sb.Append($"<tr><td title=\"{H(m.Def.What)}\">{H(m.Def.Name)} <span class=\"find\">{H(m.Def.Unit)}</span></td><td class=\"n\">{Num(m.MedianOff)}</td><td class=\"n\">{Num(m.MedianOn)}</td><td class=\"n\">{H(DiffText(m))}</td></tr>");
            sb.Append("</table></section></div>");
        }

        foreach (var g in metrics.GroupBy(m => m.Def.Group))
        {
            sb.Append($"<section class=\"card\"><h2>{H(g.Key)}</h2><table class=\"wide\"><tr><th>Test</th>");
            sb.Append(_impact ? "<th class=\"n\">App off</th><th class=\"n\">App on</th><th>Rounds (top: off, bottom: on)</th><th class=\"n\">Change</th><th class=\"n\">95% CI</th><th class=\"n\">p, adjusted</th><th>Result</th></tr>"
                              : "<th class=\"n\">Median</th><th class=\"n\">Mean ±95% CI</th><th class=\"n\">CV</th><th>Rounds</th><th>Better</th></tr>");
            foreach (var m in g)
            {
                sb.Append($"<tr><td>{H(m.Def.Name)}<div class=\"find\">{H(m.Def.What)}</div></td>");
                if (_impact)
                    sb.Append($"<td class=\"n\">{Num(m.MedianOff)} {H(m.Def.Unit)}</td><td class=\"n big\">{Num(m.MedianOn)} {H(m.Def.Unit)}</td><td>{Rounds(m)}</td><td class=\"n big\">{Signed(m.Pct * 100)}</td>" +
                              $"<td class=\"n\">{Signed(m.LowPct * 100)} to {Signed(m.HighPct * 100)}</td><td class=\"n\">{PText(m.Q)}</td><td><span class=\"badge {m.Status}\">{m.StatusText}</span></td></tr>");
                else
                    sb.Append($"<td class=\"n big\">{Num(m.MedianOff)} {H(m.Def.Unit)}</td><td class=\"n\">{Num(Stat.Mean(m.Off))} ±{Num(Stat.Ci95(m.Off))}</td><td class=\"n\">{(Stat.Cv(m.Off) * 100).ToString("0.0", Inv)}%</td>" +
                              $"<td>{Rounds(m)}</td><td>{(m.Def.HigherIsBetter ? "higher" : "lower")}</td></tr>");
            }
            sb.Append("</table></section>");
        }

        sb.Append("<div class=\"grid2\"><section class=\"card\"><h2>Environment</h2><dl style=\"margin-top:10px\">");
        foreach (var (k, v) in env) sb.Append($"<dt>{H(k)}</dt><dd>{H(v)}</dd>");
        sb.Append("</dl></section><section class=\"card explain\"><h2 style=\"color:var(--text)\">How to read it</h2><p>");
        sb.Append(_impact ? H(HowImpact) : "The median of the rounds is the headline number. Mean ±95% CI is an interval built so that it contains the true mean in 95% of repeated experiments; CV is the variation between rounds. Tests that vary get up to 10 rounds. Compare two machines or two moments with <code>membench compare</code>.");
        sb.Append("</p></section></div><p class=\"find\">Every round is in runs.csv and results.json; the console output is in log.txt.</p></main></body></html>\n");
        return sb.ToString();
    }
}
