namespace Licenta.Core.Training;

/// <summary>
/// The numbers of a model, computed by the application from the four numbers of its confusion
/// matrix on the fixed test set: accuracy, miss rate, false reject rate and their exact
/// (Clopper–Pearson) 95% intervals. Pure functions; nothing here trusts the ML server.
/// </summary>
public static class TrainingMetrics
{
    /// <summary>How far a proportion or a bound the ML server reports may be from the one computed here.</summary>
    public const double Tolerance = 1e-3;

    /// <summary>1 − confidence level: each tail of an interval holds half of it.</summary>
    private const double Alpha = 1 - TrainingRules.ConfidenceLevel;

    private const int MaxBisectionSteps = 200;
    private const double BisectionWidth = 1e-13;

    /// <summary>The metrics of a confusion matrix (positive means DEFECT). Counts must not be negative.</summary>
    public static TestMetrics FromConfusion(int truePositives, int falseNegatives, int falsePositives, int trueNegatives)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(truePositives);
        ArgumentOutOfRangeException.ThrowIfNegative(falseNegatives);
        ArgumentOutOfRangeException.ThrowIfNegative(falsePositives);
        ArgumentOutOfRangeException.ThrowIfNegative(trueNegatives);

        var defect = (long)truePositives + falseNegatives;
        var ok = (long)falsePositives + trueNegatives;
        var images = defect + ok;
        if (images > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(truePositives), "The confusion matrix is too large.");
        }

        return new TestMetrics(
            truePositives,
            falseNegatives,
            falsePositives,
            trueNegatives,
            Proportion(truePositives + trueNegatives, (int)images),
            Proportion(falseNegatives, (int)defect),
            Proportion(falsePositives, (int)ok));
    }

    /// <summary><paramref name="successes"/> out of <paramref name="trials"/> with its interval; null when there were no trials.</summary>
    public static ProportionInterval? Proportion(int successes, int trials)
    {
        if (trials == 0)
        {
            ArgumentOutOfRangeException.ThrowIfNotEqual(successes, 0);
            return null;
        }

        var (low, high) = ClopperPearson(successes, trials);
        return new ProportionInterval((double)successes / trials, low, high);
    }

    /// <summary>
    /// The exact two-sided 95% interval of a binomial proportion: the lower bound is the p at
    /// which P(X ≥ k) = 2.5%, the upper bound the p at which P(X ≤ k) = 2.5%.
    /// </summary>
    public static (double Low, double High) ClopperPearson(int successes, int trials)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(trials, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(successes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(successes, trials);

        // The two ends have a closed form (the sum has a single term).
        var edge = Math.Pow(Alpha / 2, 1.0 / trials);
        if (successes == 0)
        {
            return (0, 1 - edge);
        }

        if (successes == trials)
        {
            return (edge, 1);
        }

        var logChoose = LogBinomialCoefficients(trials);

        // P(X >= k) grows with p; P(X <= k) falls with p.
        var low = Bisect(p => LogTail(logChoose, trials, p, successes, trials) < Math.Log(Alpha / 2));
        var high = Bisect(p => LogTail(logChoose, trials, p, 0, successes) > Math.Log(Alpha / 2));
        return (low, high);
    }

    /// <summary>
    /// True when the lower bound of the accuracy interval reaches the project target: only then
    /// may the page say the target is met.
    /// </summary>
    public static bool TargetSupported(double lowAccuracy, int targetPermille) =>
        double.IsFinite(lowAccuracy) && lowAccuracy >= targetPermille / 1000.0;

    /// <summary>
    /// The smallest test set whose accuracy interval can reach the target at all, which needs
    /// every test image right: below it, no result supports the target.
    /// </summary>
    public static int MinTestImagesForTarget(int targetPermille)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(targetPermille, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(targetPermille, 999);

        var target = targetPermille / 1000.0;
        var n = Math.Max(1, (int)Math.Ceiling(Math.Log(Alpha / 2) / Math.Log(target)));

        // The closed form may be one off after rounding: settled with the same bound TargetSupported sees.
        while (n > 1 && TargetSupported(ClopperPearson(n - 1, n - 1).Low, targetPermille))
        {
            n--;
        }

        while (!TargetSupported(ClopperPearson(n, n).Low, targetPermille))
        {
            n++;
        }

        return n;
    }

    /// <summary>True when every part of <paramref name="reported"/> is within <see cref="Tolerance"/> of <paramref name="computed"/>.</summary>
    public static bool Agrees(ProportionInterval reported, ProportionInterval computed) =>
        Math.Abs(reported.Value - computed.Value) <= Tolerance
        && Math.Abs(reported.Low - computed.Low) <= Tolerance
        && Math.Abs(reported.High - computed.High) <= Tolerance;

    /// <summary>log C(n, i) for i = 0..n, built by the recurrence C(n, i+1) = C(n, i)·(n−i)/(i+1).</summary>
    private static double[] LogBinomialCoefficients(int n)
    {
        var values = new double[n + 1];
        for (var i = 0; i < n; i++)
        {
            values[i + 1] = values[i] + Math.Log(n - i) - Math.Log(i + 1);
        }

        return values;
    }

    /// <summary>log P(from ≤ X ≤ to) for X ~ Binomial(n, p), 0 &lt; p &lt; 1, summed in log space.</summary>
    private static double LogTail(double[] logChoose, int n, double p, int from, int to)
    {
        var logP = Math.Log(p);
        var logQ = double.LogP1(-p);
        var max = double.NegativeInfinity;
        for (var i = from; i <= to; i++)
        {
            max = Math.Max(max, logChoose[i] + (i * logP) + ((n - i) * logQ));
        }

        if (double.IsNegativeInfinity(max))
        {
            return max;
        }

        var sum = 0.0;
        for (var i = from; i <= to; i++)
        {
            sum += Math.Exp(logChoose[i] + (i * logP) + ((n - i) * logQ) - max);
        }

        return max + Math.Log(sum);
    }

    /// <summary>The boundary in (0, 1) where <paramref name="isBelow"/> turns from true to false.</summary>
    private static double Bisect(Func<double, bool> isBelow)
    {
        double low = 0, high = 1;
        for (var step = 0; step < MaxBisectionSteps && high - low > BisectionWidth; step++)
        {
            var middle = low + ((high - low) / 2);
            if (isBelow(middle))
            {
                low = middle;
            }
            else
            {
                high = middle;
            }
        }

        return low + ((high - low) / 2);
    }
}
