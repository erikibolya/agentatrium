namespace AgentAtrium.Core.Domain;

/// <summary>
/// One builder run's durable budget reservation. The project and daily gates must count budget
/// that is already committed to an in-flight run, not only the cost of terminal runs; otherwise N
/// concurrent claims can each pass the same gate and overspend by up to N run costs.
/// </summary>
/// <remarks>
/// <para>
/// A reservation is created before the work source is asked for a claim and is bound to the exact
/// claim (<see cref="TaskId"/>, <see cref="Attempt"/>) after the queue hands one out. While it is
/// unbound it is a pending claim and expires after a short lifetime, so a crashed tick cannot hold
/// budget forever. Once bound it stays outstanding until the lifecycle applies the terminal
/// outcome and releases it; the live poll raises <see cref="AmountUsd"/> to the observed cost so a
/// run that exceeds its estimate is no longer under-reserved.
/// </para>
/// <para>
/// The amount is an estimate, not a hard cap. A run can cost more than its reservation; the live
/// budget poll still interrupts it at the real limit. The ledger removes the concurrency window,
/// it does not replace the run's own budget enforcement.
/// </para>
/// </remarks>
public sealed class BudgetReservation
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }
    public Project Project { get; set; } = null!;

    /// <summary>
    /// The claimed task; null while the reservation is waiting for the work source. It is a loose
    /// claim key, not a foreign key: a reservation records the claim snapshot and a deleted task's
    /// row is collected by the next admission instead of constraining claim deletion.
    /// </summary>
    public Guid? TaskId { get; set; }

    /// <summary>The exact claim attempt the reservation owns, once bound.</summary>
    public int? Attempt { get; set; }

    /// <summary>The claim's lease owner, kept as evidence of which pipeline owns the reservation.</summary>
    public string? LeaseOwner { get; set; }

    /// <summary>
    /// Estimated maximum cost held against the project and daily budgets. It is raised, never
    /// lowered, when the live poll observes a higher accrued cost.
    /// </summary>
    public decimal AmountUsd { get; set; }

    /// <summary>
    /// The budget day the reservation belongs to. It matches <see cref="Run.StartedAt"/> closely
    /// enough that the daily gate counts the reservation and the run's terminal cost in the same
    /// UTC day.
    /// </summary>
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// Deadline for an unbound reservation. Null once the reservation is bound to a claim: a live
    /// run may take longer than any fixed claim window and must keep its budget reserved.
    /// </summary>
    public DateTimeOffset? ExpiresAt { get; set; }
}
