using System.Text;
using System.Text.Json;
using static MemBench.Output;

namespace MemBench;

/// <summary>
/// `membench compare A B`: two saved runs of the same kind, before and after a change. Exit code 1 when something got
/// clearly slower by 5% or more, so a CI job can use it as a gate.
/// </summary>
internal static class Compare
{
    internal sealed record Item(string Key, string Unit, bool HigherIsBetter, double[] Values);
    internal sealed record Saved(string Dir, string Kind, string Title, Dictionary<string, string> Env, List<Item> Items);

    internal sealed record Row(Item A, Item B, Stat.Comparison C)
    {
        public double Q = double.NaN;
        public double Pct => Math.Exp(C.Diff) - 1;
        public double Loss => 1 - Math.Exp(A.HigherIsBetter ? C.Diff : -C.Diff);   // share of the speed that was lost
        public string Result => Q >= 0.05 ? "same or unclear" : Loss >= MetricResult.Relevant ? "SLOWER" : Loss > 0 ? "slightly slower" : "faster";
    }

    public static int Run(string a, string b)
    {
        Saved x, y;
        try { x = Load(a); y = Load(b); }
        catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException) { Console.Error.WriteLine($"cannot read the results: {e.Message}"); return 2; }
        if (x.Kind != y.Kind) { Console.Error.WriteLine($"cannot compare a {x.Kind} run with {(y.Kind == "impact" ? "an" : "a")} {y.Kind} run"); return 2; }
        var rows = Rows(x, y);
        if (rows.Count == 0) { Console.Error.WriteLine("the two runs have no test in common with at least 2 successful rounds each"); return 2; }

        using var output = new Output("compare", DateTime.Now);
        Console.WriteLine($"membench compare ({x.Kind} runs)");
        Console.WriteLine($"  A: {x.Title}  ({x.Dir})");
        Console.WriteLine($"  B: {y.Title}  ({y.Dir})");
        var notes = Notes(x, y);
        foreach (var n in notes) Console.WriteLine($"  note: {n}");
        Console.WriteLine();
        Console.WriteLine($"{"",-58} {"A",10} {"B",10} {"",-7} {"change",8}  95% CI");
        foreach (var r in rows)
            Console.WriteLine($"{(r.A.Key.Length > 58 ? r.A.Key[..58] : r.A.Key),-58} {Num(Stat.Median(r.A.Values)),10} {Num(Stat.Median(r.B.Values)),10} {r.A.Unit,-7} {Signed(r.Pct * 100),8}  [{Signed((Math.Exp(r.C.Low) - 1) * 100)}, {Signed((Math.Exp(r.C.High) - 1) * 100)}]  {r.Result}");
        int slower = rows.Count(r => r.Result == "SLOWER");
        string summary = $"{slower} slower by 5% or more, {rows.Count(r => r.Result == "slightly slower")} slightly slower, {rows.Count(r => r.Result == "faster")} faster, {rows.Count(r => r.Result == "same or unclear")} the same or unclear";
        Console.WriteLine($"\nSummary: B against A: {summary}");
        output.Write("compare.md", Markdown(x, y, rows, notes, summary));
        output.Write("compare.html", Html(x, y, rows, notes, summary));
        Console.WriteLine($"Report: {Path.Combine(output.Dir, "compare.html")} (and compare.md)");
        return slower > 0 ? 1 : 0;
    }

    internal static List<Row> Rows(Saved x, Saved y)
    {
        var other = y.Items.ToDictionary(i => i.Key);
        var rows = new List<Row>();
        foreach (var i in x.Items)
            if (other.TryGetValue(i.Key, out var j) && i.Values.Concat(j.Values).All(v => v > 0) &&
                Stat.Welch(i.Values.Select(v => Math.Log(v)).ToArray(), j.Values.Select(v => Math.Log(v)).ToArray()) is { } c) rows.Add(new Row(i, j, c));
        var q = Stat.AdjustP(rows.Select(r => r.C.P).ToArray());
        for (int k = 0; k < q.Length; k++) rows[k].Q = q[k];
        return rows;
    }

    private static List<string> Notes(Saved x, Saved y)
    {
        var notes = new List<string>();
        foreach (var key in new[] { "host", "client", "system", "cpu", "memory", "server_tls", "network", "cpu_governor", "each_run" })
            if (x.Env.TryGetValue(key, out var a) && y.Env.TryGetValue(key, out var b) && a != b) notes.Add($"different {key.Replace('_', ' ')}: A has {a}; B has {b}");
        notes.Add("the runs were made at different times, so anything else that changed on the machine in between is part of the difference");
        return notes;
    }

    internal static Saved Load(string path)
    {
        string file = Directory.Exists(path) ? Path.Combine(path, "results.json") : path;
        using var doc = JsonDocument.Parse(File.ReadAllText(file));
        var r = doc.RootElement;
        string kind = r.TryGetProperty("kind", out var k) ? k.GetString()! : r.TryGetProperty("scenarios", out _) ? "network" : throw new JsonException("not a membench results.json");
        var env = r.GetProperty("environment").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "");
        double[] Values(JsonElement m, string name) => m.GetProperty(name).EnumerateArray().Where(v => v.ValueKind == JsonValueKind.Number).Select(v => v.GetDouble()).ToArray();
        var items = new List<Item>();
        if (kind == "network")
            foreach (var s in r.GetProperty("scenarios").EnumerateArray())
                foreach (var c in s.GetProperty("cases").EnumerateArray())
                    items.Add(new Item($"{s.GetProperty("name").GetString()} / {c.GetProperty("name").GetString()}", "Gb/s", true,
                        c.GetProperty("runs").EnumerateArray().Where(x => !x.TryGetProperty("error", out _) && x.TryGetProperty("measurement", out _))
                         .Select(x => x.GetProperty("measurement").GetProperty("gbps").GetDouble()).ToArray()));
        else
            foreach (var m in r.GetProperty("metrics").EnumerateArray())
            {
                string name = m.GetProperty("name").GetString()!;
                bool higher = m.GetProperty("higher_is_better").GetBoolean();
                // two impact runs (two versions of an app): compare how much each one changes the machine, not the machine itself
                if (kind == "impact")
                    items.Add(new Item(name, "on/off", higher, Values(m, "off").Zip(Values(m, "on"), (off, on) => off > 0 ? on / off : 0).ToArray()));
                else items.Add(new Item(name, m.GetProperty("unit").GetString()!, higher, Values(m, "values")));
            }
        string title = kind == "impact" ? r.GetProperty("app").GetString()! : env.GetValueOrDefault("server") ?? env.GetValueOrDefault("host") ?? "?";
        if (env.TryGetValue("started", out var when)) title += ", " + when;
        return new Saved(path, kind, title, env, items);
    }

    private const string How = "Change: B relative to A, the ratio of geometric means with its 95% confidence interval (Welch's t-test on logarithms). A result other than \"same or unclear\" needs a p-value below 0.05 after adjusting for the number of tests (Benjamini-Hochberg).";

    private static string Markdown(Saved x, Saved y, List<Row> rows, List<string> notes, string summary)
    {
        var sb = new StringBuilder($"# membench compare\n\n- **A:** {x.Title}\n- **B:** {y.Title}\n\n**B against A: {summary}**\n\n| Test | A | B | Change | 95% CI | p (adjusted) | Result |\n|---|---|---|---|---|---|---|\n");
        foreach (var r in rows)
            sb.Append($"| {Md(r.A.Key)} ({r.A.Unit}) | {Num(Stat.Median(r.A.Values))} | {Num(Stat.Median(r.B.Values))} | {Signed(r.Pct * 100)} | {Signed((Math.Exp(r.C.Low) - 1) * 100)} to {Signed((Math.Exp(r.C.High) - 1) * 100)} | {PText(r.Q)} | {r.Result} |\n");
        sb.Append('\n').Append(How).Append('\n');
        foreach (var n in notes) sb.Append("\n- ").Append(n);
        return sb.Append('\n').ToString();
    }

    private static string Html(Saved x, Saved y, List<Row> rows, List<string> notes, string summary)
    {
        var sb = new StringBuilder(HtmlHead("membench compare", "Before and after"));
        sb.Append($"<section class=\"card\"><dl><dt>A</dt><dd>{H(x.Title)}</dd><dt>B</dt><dd>{H(y.Title)}</dd></dl><p class=\"big\">B against A: {H(summary)}</p>");
        foreach (var n in notes) sb.Append($"<p class=\"find\">{H(n)}</p>");
        sb.Append("</section><section class=\"card\"><table class=\"wide\"><tr><th>Test</th><th class=\"n\">A</th><th class=\"n\">B</th><th class=\"n\">Change</th><th class=\"n\">95% CI</th><th class=\"n\">p, adjusted</th><th>Result</th></tr>");
        foreach (var r in rows)
        {
            string badge = r.Result switch { "SLOWER" => "EFFECT", "slightly slower" => "SMALL", "faster" => "BETTER", _ => "UNCLEAR" };
            sb.Append($"<tr><td>{H(r.A.Key)}</td><td class=\"n\">{Num(Stat.Median(r.A.Values))} {r.A.Unit}</td><td class=\"n\">{Num(Stat.Median(r.B.Values))} {r.A.Unit}</td><td class=\"n big\">{Signed(r.Pct * 100)}</td>" +
                      $"<td class=\"n\">{Signed((Math.Exp(r.C.Low) - 1) * 100)} to {Signed((Math.Exp(r.C.High) - 1) * 100)}</td><td class=\"n\">{PText(r.Q)}</td><td><span class=\"badge {badge}\">{r.Result.ToLowerInvariant()}</span></td></tr>");
        }
        return sb.Append($"</table><p class=\"find\">{H(How)}</p></section></main></body></html>\n").ToString();
    }
}
