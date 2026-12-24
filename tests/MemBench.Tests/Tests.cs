using System.Text.Json;
using Xunit;

namespace MemBench.Tests;

public class StatTests
{
    [Fact]
    public void PairedMatchesTextbookValues()
    {
        // differences with mean 2, sd 2, n 4: t = 2, df = 3; P(|T| > 2) = 0.139326
        var c = Stat.Paired([0, 2, 2, 4.0 + 0]) ?? default;
        double sd = Math.Sqrt(8.0 / 3), se = sd / 2;
        Assert.Equal(2, c.Diff, 9);
        Assert.Equal(2 - 3.182 * se, c.Low, 6);
        Assert.Equal(2 + 3.182 * se, c.High, 6);
        Assert.Equal(0.139326, Stat.TwoSidedP(2, 3), 5);
        Assert.Null(Stat.Paired([1.0]));
    }

    [Fact]
    public void AdjustedPMatchesBenjaminiHochberg()
    {
        // R: p.adjust(c(0.01, 0.04, 0.03, 0.5), "BH")
        var q = Stat.AdjustP([0.01, 0.04, 0.03, 0.5]);
        Assert.Equal([0.04, 0.0533333, 0.0533333, 0.5], q.Select(x => Math.Round(x, 7)));
        Assert.Empty(Stat.AdjustP([]));
    }

    [Fact]
    public void NoEffectIsRarelyReportedAsOne()
    {
        // 1000 impact tests of an app that does nothing: 20 noisy metrics, 8 rounds each
        var rnd = new Random(42);
        double Noise() => 0.05 * Math.Sqrt(-2 * Math.Log(1 - rnd.NextDouble())) * Math.Cos(2 * Math.PI * rnd.NextDouble());
        int wrong = 0;
        for (int run = 0; run < 1000; run++)
        {
            var p = Enumerable.Range(0, 20).Select(_ => Stat.Paired(Enumerable.Range(0, 8).Select(_ => Noise()).ToArray())!.Value.P).ToArray();
            if (Stat.AdjustP(p).Any(q => q < 0.05)) wrong++;
        }
        Assert.InRange(wrong, 25, 80);   // about 5% of runs; without the adjustment it would be 64%
    }
}

public class MetricTests
{
    private static MetricResult Make(bool higherIsBetter, double factor, double noise = 0.005)
    {
        var m = new MetricResult(new MetricDef("x", "g", "x", "u", higherIsBetter, ""));
        for (int i = 0; i < 8; i++) { m.Off.Add(100 + i * 10); m.On.Add((100 + i * 10) * factor * (1 + (i % 2 == 0 ? noise : -noise))); }
        m.Analyze();
        m.Q = m.Change!.Value.P;
        return m;
    }

    [Theory]
    [InlineData(true, 0.7, "EFFECT")]     // 30% less throughput
    [InlineData(true, 0.97, "SMALL")]
    [InlineData(true, 1.3, "BETTER")]
    [InlineData(false, 1.5, "EFFECT")]    // 50% more latency
    [InlineData(false, 0.8, "BETTER")]    // 20% less latency
    public void DirectionAndSize(bool higher, double factor, string status) => Assert.Equal(status, Make(higher, factor).Status);

    [Fact]
    public void DriftBetweenRoundsDoesNotHideAnEffect() => Assert.InRange(Make(true, 0.7).Pct, -0.31, -0.29);   // the off values drift by 70%

    [Fact]
    public void WithoutAnEffect()
    {
        Assert.Equal("NONE", Make(true, 1.0).Status);
        Assert.Equal("UNCLEAR", Make(true, 1.0, noise: 0.3).Status);
    }
}

public class CompareTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("membench-test").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private string Save(string name, object results)
    {
        var d = Directory.CreateDirectory(Path.Combine(_dir, name)).FullName;
        File.WriteAllText(Path.Combine(d, "results.json"), JsonSerializer.Serialize(results));
        return d;
    }

    private string System(string name, double speed, double latency) => Save(name, new
    {
        kind = "system",
        environment = new { host = "h", started = "now" },
        metrics = new[]
        {
            new { name = "speed", unit = "MB/s", higher_is_better = true, values = new[] { 1.0, 1.01, 0.99, 1.0, 1.005 }.Select(x => x * speed) },
            new { name = "latency", unit = "us", higher_is_better = false, values = new[] { 1.0, 1.01, 0.99, 1.0, 1.005 }.Select(x => x * latency) },
        },
    });

    [Fact]
    public void FindsRegressionsInBothDirections()
    {
        var a = Compare.Load(System("a", 100, 10));
        Assert.All(Compare.Rows(a, Compare.Load(System("same", 100, 10))), r => Assert.Equal("same or unclear", r.Result));
        Assert.All(Compare.Rows(a, Compare.Load(System("worse", 80, 13))), r => Assert.Equal("SLOWER", r.Result));
        Assert.All(Compare.Rows(a, Compare.Load(System("better", 120, 8))), r => Assert.Equal("faster", r.Result));
        Assert.All(Compare.Rows(a, Compare.Load(System("bit", 97, 10.3))), r => Assert.Equal("slightly slower", r.Result));
    }

    [Fact]
    public void ReadsNetworkRunsAndSkipsFailedOnes()
    {
        var d = Save("net", new
        {
            environment = new { server = "s" },   // files from 1.0.0 have no "kind"
            scenarios = new[] { new { name = "S", cases = new[] { new { name = "C", runs = new object[]
            {
                new { measurement = new { gbps = 10.0 } }, new { error = "timed out" }, new { measurement = new { gbps = 11.0 } }, new { error = "x", measurement = new { gbps = 1.0 } },
            } } } } },
        });
        var s = Compare.Load(d);
        Assert.Equal("network", s.Kind);
        Assert.Equal([10.0, 11.0], Assert.Single(s.Items).Values);
        Assert.Equal("S / C", s.Items[0].Key);
    }

    [Fact]
    public void ComparesTheCostOfTwoAppVersions()
    {
        string Impact(string name, double cost) => Save(name, new
        {
            kind = "impact", app = name, environment = new { host = "h" },
            metrics = new[] { new { name = "speed", unit = "MB/s", higher_is_better = true, off = new[] { 100.0, 110, 120, 105 }, on = new[] { 100.0, 111, 119, 105 }.Select(x => x * cost) } },
        });
        var rows = Compare.Rows(Compare.Load(Impact("v1", 0.9)), Compare.Load(Impact("v2", 0.6)));
        Assert.Equal("SLOWER", Assert.Single(rows).Result);
        Assert.Equal(-1.0 / 3, rows[0].Pct, 2);
    }
}

public class HelperTests
{
    [Theory]
    [InlineData("0:01.50", 1.5)]
    [InlineData("12:03.25", 723.25)]
    [InlineData("1:02:03", 3723)]
    [InlineData("2-01:00:00", 176400)]
    public void ReadsPsTimes(string text, double seconds) => Assert.Equal(seconds, Processes.PsTime(text), 6);

    /// <summary>Rounds alternate, so "on" follows "on" and "off" follows "off". There must never be two copies, or one left over.</summary>
    [Fact]
    public void AppRunsOnceWhenOnAndNotAtAllWhenOff()
    {
        var dir = Directory.CreateTempSubdirectory("membench-test");
        try
        {
            // the shell starts a child, which must end with it
            string sleep = $"sleep 60.{Environment.ProcessId}{Random.Shared.Next(1000, 9999)}";   // tells it from other programs' sleeps
            string command = OperatingSystem.IsWindows() ? "ping -n 60 127.0.0.1 & echo done" : $"{sleep}; echo done";
            HashSet<int> Running() => OperatingSystem.IsWindows()
                ? System.Diagnostics.Process.GetProcessesByName("PING").Select(p => { using (p) return p.Id; }).ToHashSet()
                : Processes.Capture("pgrep", "-f", "^" + sleep).Out.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToHashSet();
            static void Until(Func<bool> ok) { for (int i = 0; i < 100 && !ok(); i++) Thread.Sleep(50); Assert.True(ok()); }
            var before = Running();
            using var app = App.Create([command], dir.FullName);
            app.Off();
            for (int round = 0; round < 2; round++)
            {
                app.On();
                Until(() => Running().Except(before).Count() == 1);
                app.On();
                Until(() => Running().Except(before).Count() == 1);
                Thread.Sleep(300);
                Assert.Single(Running().Except(before));
                Assert.True(app.Measure()!.Value.Processes >= 1);
                app.Off();
                Until(() => !Running().Except(before).Any());
                app.Off();
            }
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void ProcessTreeContainsChildren()
    {
        using var p = OperatingSystem.IsWindows()
            ? global::System.Diagnostics.Process.Start("cmd.exe", "/c ping -n 30 127.0.0.1 >nul")
            : global::System.Diagnostics.Process.Start("/bin/sh", ["-c", "sleep 30 & wait"]);
        try
        {
            Assert.True(SpinWait.SpinUntil(() => Processes.Tree(p.Id).Count >= 2, 5000));
            Assert.Contains(p.Id, Processes.Tree(Environment.ProcessId));
            Assert.Contains(Environment.ProcessId, Processes.Ancestors());
            Assert.DoesNotContain(p.Id, Processes.Ancestors());
        }
        finally { p.Kill(true); }
    }

    [Theory]
    [InlineData(double.NaN, "-")]
    [InlineData(0, "0")]
    [InlineData(1234.4, "1,234")]
    [InlineData(12.34, "12.3")]
    public void NumberFormat(double v, string text) => Assert.Equal(text, Output.Num(v));
}
