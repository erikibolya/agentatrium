namespace AgentAtrium.Core.Workers;

/// <summary>
/// The separate, visible limit for full test/verify suites on one worker. It is deliberately not
/// the hardware session recommendation: a worker can run many API sessions (up to
/// <see cref="WorkerHardwareCapacity.HardCeiling"/>) while only a small number of full suites
/// compile and run at once. Two to four is the recommended range; the hardware maximum is never the
/// default because each suite starts a build, a test host and its own database.
/// </summary>
/// <remarks>
/// The coding/run limit and the suite limit answer different questions. The operator cap on
/// <see cref="WorkerHardwareCapacity"/> decides how many OpenCode sessions may be active; this cap
/// decides how many full suites the verify lane may execute at the same time. Lowering it never
/// reduces the number of coding runs, and raising the run cap never silently raises suite
/// concurrency.
/// </remarks>
public static class WorkerTestSuiteCapacity
{
    /// <summary>A worker always allows one full suite.</summary>
    public const int Minimum = 1;

    /// <summary>The low end of the recommended range for full suites.</summary>
    public const int RecommendedMinimum = 2;

    /// <summary>The high end of the recommended range for full suites.</summary>
    public const int RecommendedMaximum = 4;

    /// <summary>
    /// The absolute bound for an operator override. It is intentionally the same hard ceiling as
    /// sessions so a deliberate administrator choice is representable, but it is not the default.
    /// </summary>
    public const int HardCeiling = WorkerHardwareCapacity.HardCeiling;

    /// <summary>
    /// The conservative production default: two suites, inside the recommended 2-4 range and well
    /// below the hardware maximum.
    /// </summary>
    public const int Default = RecommendedMinimum;

    /// <summary>Clamps a reported or configured value into the accepted range.</summary>
    public static int Clamp(int value) => Math.Clamp(value, Minimum, HardCeiling);

    /// <summary>
    /// The effective suite cap for a persisted worker: the operator override when positive,
    /// otherwise the worker's reported lane width, otherwise the conservative default. Nothing is
    /// ever widened past <see cref="HardCeiling"/>.
    /// </summary>
    public static int EffectiveOrDefault(int? overrideSuites, int? reportedSuites)
    {
        var value = overrideSuites is > 0
            ? overrideSuites.Value
            : reportedSuites is > 0
                ? reportedSuites.Value
                : Default;
        return Clamp(value);
    }

    /// <summary>A short operator hint shared by the page and the docs.</summary>
    public static string Recommendation => $"recommended {RecommendedMinimum}-{RecommendedMaximum}; default {Default}";
}
