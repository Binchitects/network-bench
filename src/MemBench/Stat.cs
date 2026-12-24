namespace MemBench;

/// <summary>
/// Small-sample statistics for repeated benchmark runs: robust centre (median), spread (sd, CV, MAD),
/// Student-t confidence intervals and Welch's t-test for "is this difference larger than the noise".
/// </summary>
internal static class Stat
{
    public static double Mean(IReadOnlyList<double> x) => x.Count == 0 ? double.NaN : x.Average();

    /// <summary>Sample standard deviation (n-1).</summary>
    public static double Sd(IReadOnlyList<double> x)
    {
        if (x.Count < 2) return 0;
        double m = x.Average();
        return Math.Sqrt(x.Sum(v => (v - m) * (v - m)) / (x.Count - 1));
    }

    /// <summary>Coefficient of variation: sd / mean (0 when the mean is 0).</summary>
    public static double Cv(IReadOnlyList<double> x) => x.Count < 2 || Mean(x) == 0 ? 0 : Sd(x) / Mean(x);

    /// <summary>Linear-interpolation quantile (the R-7 / Excel PERCENTILE.INC definition) of a SORTED list.</summary>
    public static double Quantile(IReadOnlyList<double> sorted, double q)
    {
        if (sorted.Count == 0) return double.NaN;
        double h = (sorted.Count - 1) * q;
        int lo = (int)Math.Floor(h), hi = Math.Min(lo + 1, sorted.Count - 1);
        return sorted[lo] + (h - lo) * (sorted[hi] - sorted[lo]);
    }

    public static double Median(IEnumerable<double> x) => Quantile(x.Order().ToArray(), 0.5);

    /// <summary>Median absolute deviation, scaled to estimate sd for normal data.</summary>
    public static double Mad(IReadOnlyList<double> x)
    {
        double m = Median(x);
        return 1.4826 * Median(x.Select(v => Math.Abs(v - m)));
    }

    /// <summary>Indexes of runs far from the others (modified z-score above 3.5; Iglewicz and Hoaglin).</summary>
    public static int[] Outliers(IReadOnlyList<double> x)
    {
        if (x.Count < 4) return [];
        double m = Median(x), mad = Mad(x);
        if (mad <= 1e-12 * Math.Max(1, Math.Abs(m))) return [];
        return Enumerable.Range(0, x.Count).Where(i => Math.Abs(x[i] - m) / mad > 3.5).ToArray();
    }

    // two-sided 95% Student-t critical values for df 1..30
    private static readonly double[] T95 =
    [
        12.706, 4.303, 3.182, 2.776, 2.571, 2.447, 2.365, 2.306, 2.262, 2.228,
        2.201, 2.179, 2.160, 2.145, 2.131, 2.120, 2.110, 2.101, 2.093, 2.086,
        2.080, 2.074, 2.069, 2.064, 2.060, 2.056, 2.052, 2.048, 2.045, 2.042,
    ];

    public static double TCrit95(double df) =>
        df < 1 ? double.NaN : df <= 30 ? T95[(int)Math.Floor(df) - 1] : 1.96 + 2.4 / df; // above 30: close to the normal 1.96

    /// <summary>Half-width of the 95% confidence interval of the mean (NaN below 2 runs).</summary>
    public static double Ci95(IReadOnlyList<double> x) => x.Count < 2 ? double.NaN : TCrit95(x.Count - 1) * Sd(x) / Math.Sqrt(x.Count);

    /// <summary>Jain's fairness index of per-connection rates: 1 = perfectly even, 1/n = one connection got everything.</summary>
    public static double Jain(IReadOnlyList<double> x)
    {
        double s = x.Sum(), s2 = x.Sum(v => v * v);
        return x.Count == 0 || s2 == 0 ? 1 : s * s / (x.Count * s2);
    }

    /// <summary>Least-squares slope of y over 0, 1, 2 ... (drift across rounds).</summary>
    public static double Slope(IReadOnlyList<double> y)
    {
        int n = y.Count;
        if (n < 2) return 0;
        double mx = (n - 1) / 2.0, my = y.Average(), num = 0, den = 0;
        for (int i = 0; i < n; i++) { num += (i - mx) * (y[i] - my); den += (i - mx) * (i - mx); }
        return num / den;
    }

    public readonly record struct Comparison(double Diff, double Low, double High, double P, double Df)
    {
        public bool Significant => P < 0.05;
    }

    /// <summary>
    /// Welch's t-test of mean(b) - mean(a): the difference, its 95% confidence interval and the two-sided p-value.
    /// Does not assume equal variances. Needs at least 2 runs on each side.
    /// </summary>
    public static Comparison? Welch(IReadOnlyList<double> a, IReadOnlyList<double> b)
    {
        if (a.Count < 2 || b.Count < 2) return null;
        double va = Sd(a) * Sd(a) / a.Count, vb = Sd(b) * Sd(b) / b.Count;
        double diff = Mean(b) - Mean(a), se = Math.Sqrt(va + vb);
        if (se <= 1e-12 * Math.Max(1, Math.Abs(diff)))
            return new Comparison(diff, diff, diff, diff == 0 ? 1 : 0, a.Count + b.Count - 2);
        double df = (va + vb) * (va + vb) / (va * va / (a.Count - 1) + vb * vb / (b.Count - 1));
        double t = diff / se, half = TCrit95(df) * se;
        return new Comparison(diff, diff - half, diff + half, TwoSidedP(t, df), df);
    }

    /// <summary>
    /// Paired t-test: the mean of the per-round differences, its 95% confidence interval and p-value. Anything that slows
    /// both halves of a round alike (other load, heat) cancels out.
    /// </summary>
    public static Comparison? Paired(IReadOnlyList<double> diffs)
    {
        if (diffs.Count < 2) return null;
        double m = Mean(diffs), se = Sd(diffs) / Math.Sqrt(diffs.Count), df = diffs.Count - 1;
        if (se <= 1e-12 * Math.Max(1, Math.Abs(m))) return new Comparison(m, m, m, m == 0 ? 1 : 0, df);
        double half = TCrit95(df) * se;
        return new Comparison(m, m - half, m + half, TwoSidedP(m / se, df), df);
    }

    /// <summary>
    /// Benjamini-Hochberg adjusted p-values. Testing 20 metrics at p &lt; 0.05 finds one "effect" by luck alone; keeping
    /// the adjusted value below 0.05 limits the false ones to 5% of everything reported as real.
    /// </summary>
    public static double[] AdjustP(IReadOnlyList<double> p)
    {
        var q = new double[p.Count];
        double min = 1;
        int rank = p.Count;
        foreach (int i in Enumerable.Range(0, p.Count).OrderByDescending(i => p[i]))
            q[i] = min = Math.Min(min, p[i] * p.Count / rank--);
        return q;
    }

    /// <summary>P(|T| &gt; |t|) for Student's t with df degrees of freedom.</summary>
    public static double TwoSidedP(double t, double df) => IncompleteBeta(df / 2, 0.5, df / (df + t * t));

    // regularized incomplete beta I_x(a, b), continued fraction (Numerical Recipes, betacf)
    private static double IncompleteBeta(double a, double b, double x)
    {
        if (x <= 0) return 0;
        if (x >= 1) return 1;
        double front = Math.Exp(LogGamma(a + b) - LogGamma(a) - LogGamma(b) + a * Math.Log(x) + b * Math.Log(1 - x));
        return x < (a + 1) / (a + b + 2) ? front * BetaCf(a, b, x) / a : 1 - front * BetaCf(b, a, 1 - x) / b;
    }

    private static double BetaCf(double a, double b, double x)
    {
        const double tiny = 1e-300;
        double qab = a + b, qap = a + 1, qam = a - 1, c = 1, d = 1 - qab * x / qap;
        if (Math.Abs(d) < tiny) d = tiny;
        d = 1 / d;
        double h = d;
        for (int m = 1; m <= 300; m++)
        {
            int m2 = 2 * m;
            double aa = m * (b - m) * x / ((qam + m2) * (a + m2));
            d = 1 + aa * d; if (Math.Abs(d) < tiny) d = tiny;
            c = 1 + aa / c; if (Math.Abs(c) < tiny) c = tiny;
            d = 1 / d; h *= d * c;
            aa = -(a + m) * (qab + m) * x / ((a + m2) * (qap + m2));
            d = 1 + aa * d; if (Math.Abs(d) < tiny) d = tiny;
            c = 1 + aa / c; if (Math.Abs(c) < tiny) c = tiny;
            d = 1 / d;
            double del = d * c;
            h *= del;
            if (Math.Abs(del - 1) < 3e-14) break;
        }
        return h;
    }

    // Lanczos approximation (g = 7, n = 9)
    private static readonly double[] Lanczos =
    [
        0.99999999999980993, 676.5203681218851, -1259.1392167224028, 771.32342877765313, -176.61502916214059,
        12.507343278686905, -0.13857109526572012, 9.9843695780195716e-6, 1.5056327351493116e-7,
    ];

    private static double LogGamma(double z)
    {
        if (z < 0.5) return Math.Log(Math.PI / Math.Abs(Math.Sin(Math.PI * z))) - LogGamma(1 - z);
        z -= 1;
        double x = Lanczos[0];
        for (int i = 1; i < 9; i++) x += Lanczos[i] / (z + i);
        double t = z + 7.5;
        return 0.5 * Math.Log(2 * Math.PI) + (z + 0.5) * Math.Log(t) - t + Math.Log(x);
    }
}
