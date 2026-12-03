namespace AgentAtrium.Core.Domain;

/// <summary>
/// Global, durable supervisor settings. Exactly one row exists (see
/// <see cref="SupervisorConcurrencyLimits.SingletonId"/>); the row is written only after a human
/// changes a value and is read by the worker on every wake so a change applies without a process
/// restart.
/// </summary>
public sealed class SupervisorSettings
{
    public int Id { get; set; } = SupervisorConcurrencyLimits.SingletonId;

    /// <summary>Maximum number of supervisor pipelines that may run at the same time.</summary>
    public int MaxConcurrentRuns { get; set; } = SupervisorConcurrencyLimits.Default;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public string UpdatedBy { get; set; } = ProjectLoopActors.Migration;
}

/// <summary>
/// The validated bounds for <see cref="SupervisorSettings.MaxConcurrentRuns"/> and the matching
/// <c>Supervisor:MaxConcurrentRuns</c> configuration default. The options binder, the durable store
/// and the UI all use these values so an invalid number cannot reach a claim.
/// </summary>
public static class SupervisorConcurrencyLimits
{
    public const int SingletonId = 1;
    public const int Default = 2;
    public const int Min = 1;
    public const int Max = 32;

    public static bool IsValid(int value) => value is >= Min and <= Max;

    /// <summary>Clamps a defensively read value into the valid range.</summary>
    public static int Normalize(int value) => Math.Clamp(value, Min, Max);

    /// <summary>A human-readable validation message used by the store, API and panel.</summary>
    public static string ValidationMessage(int value) =>
        $"Max concurrent runs must be between {Min} and {Max}; {value} is not allowed.";
}
