using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;

namespace MemBench;

/// <summary>What every report shares: the results folder, the console copy in log.txt, number formats and the page style.</summary>
internal sealed class Output : IDisposable
{
    public static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    public readonly string Dir;
    private readonly TextWriter _console = Console.Out;
    private readonly StreamWriter _log;

    public Output(string name, DateTime started)
    {
        string safe = string.Concat(name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' ? c : '_')).Trim('_');
        Dir = Path.Combine("membench-results", $"{started:yyyyMMdd-HHmmss}-{(safe.Length > 48 ? safe[..48] : safe)}");
        Directory.CreateDirectory(Dir);
        _log = new StreamWriter(Path.Combine(Dir, "log.txt")) { AutoFlush = true };
        Console.SetOut(new Tee(_console, _log));
    }

    public void Write(string file, string text) => File.WriteAllText(Path.Combine(Dir, file), text);

    public void Dispose() { Console.SetOut(_console); _log.Dispose(); }

    public static string Version => typeof(Output).Assembly.GetName().Version?.ToString(3) ?? "?";

    /// <summary>A number with about three significant digits, for values from nanoseconds to millions.</summary>
    public static string Num(double v) => !double.IsFinite(v) ? "-" : Math.Abs(v) switch
    {
        >= 1000 => v.ToString("#,0", Inv), >= 100 => v.ToString("0", Inv), >= 10 => v.ToString("0.0", Inv), >= 0.005 => v.ToString("0.00", Inv), 0 => "0", _ => v.ToString("0.0000", Inv),
    };
    public static string Signed(double pct) => double.IsNaN(pct) ? "-" : pct > 1000 ? ">+1000%" : pct.ToString(Math.Abs(pct) >= 100 ? "+0;-0;0" : "+0.0;-0.0;0.0", Inv) + "%";
    public static string PText(double p) => p < 0.001 ? "p<0.001" : $"p={p.ToString("0.000", Inv)}";
    public static string H(string? s) => WebUtility.HtmlEncode(s ?? "");
    public static string Csv(string? v) => v == null ? "" : v.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? $"\"{v.Replace("\"", "\"\"")}\"" : v;
    public static string Md(string s) => s.Replace("|", "\\|").Replace("\n", " ");

    /// <summary>This machine, for the environment block of a report.</summary>
    public static List<(string Key, string Value)> Machine()
    {
        string cpu = CpuModel() is { } m ? $"{m}, " : "";
        var env = new List<(string, string)>
        {
            ("Host", Environment.MachineName),
            ("System", $"{RuntimeInformation.OSDescription.Trim()}, {RuntimeInformation.OSArchitecture}"),
            ("CPU", $"{cpu}{Environment.ProcessorCount} logical CPUs"),
            ("Memory", MemServe.Util.Sizes.Human(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes)),
        };
        if (First("/sys/devices/system/cpu/cpu0/cpufreq/scaling_governor") is { } gov) env.Add(("CPU governor", gov));
        env.Add(("Tool", $"membench {Version}"));
        return env;
    }

    private static string? First(string path)
    {
        try { return File.Exists(path) ? File.ReadLines(path).FirstOrDefault()?.Trim() : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string? CpuModel()
    {
        try
        {
            if (OperatingSystem.IsLinux())
                return File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name"))?.Split(':', 2)[1].Trim();
            if (OperatingSystem.IsWindows())
                return Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null)?.ToString()?.Trim();
            if (OperatingSystem.IsMacOS() && Processes.Capture("sysctl", "-n", "machdep.cpu.brand_string") is { Code: 0 } r) return r.Out.Trim();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return null;
    }

    public static string HtmlHead(string title, string heading) => $"""
<!doctype html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<title>{H(title)}</title>
<style>
{Css}</style></head><body><main>
<h1>{H(heading)}</h1>

""";

    private const string Css = """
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
.EFFECT{background:var(--fail)}.SMALL{background:var(--warn)}.NONE{background:var(--pass)}.BETTER{background:var(--series)}.UNCLEAR{background:var(--skip)}
table.wide{min-width:900px}svg .ref{stroke:var(--text);stroke-width:1;stroke-dasharray:3 3;opacity:.6}svg .name{fill:var(--text);font-size:12px}svg .off{fill:var(--muted);stroke:var(--card);stroke-width:1.5}
ul.plain{margin:8px 0 0;padding-left:18px}ul.plain li{margin:3px 0}pre{white-space:pre-wrap;margin:0;font-size:12px}

""";

    /// <summary>Writes to the console and the log file at once.</summary>
    internal sealed class Tee(TextWriter a, TextWriter b) : TextWriter
    {
        public override Encoding Encoding => a.Encoding;
        public override void Write(char value) { a.Write(value); b.Write(value); }
        public override void Write(string? value) { a.Write(value); b.Write(value); }
        public override void WriteLine(string? value) { a.WriteLine(value); b.WriteLine(value); }
        public override void WriteLine() { a.WriteLine(); b.WriteLine(); }
        public override void Flush() { a.Flush(); b.Flush(); }
    }
}
