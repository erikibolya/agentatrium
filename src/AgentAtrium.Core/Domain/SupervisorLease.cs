namespace AgentAtrium.Core.Domain;

/// <summary>
/// The single durable lease that owns supervisor scheduling for the whole database. The app is
/// designed for one scheduler process; this row makes that rule explicit instead of relying on the
/// deployment to keep a second instance passive. Only the owner may claim work, write loop stops,
/// run recovery/keep-alive, schedule reviews or mutate the shared project checkout.
/// </summary>
/// <remarks>
/// The table is a singleton: the primary key is always <see cref="SingletonId"/> and a check
/// constraint rejects a second row. A lease is taken with one conditional
/// <c>INSERT ... ON CONFLICT DO UPDATE</c>; an expired owner is replaced in place, a live owner is
/// never displaced. Every timestamp is written with the PostgreSQL clock, so two app containers do
/// not need synchronised host clocks.
/// </remarks>
public sealed class SupervisorLease
{
    /// <summary>The only allowed primary key. The check constraint enforces it in the database.</summary>
    public const int SingletonId = 1;

    public int Id { get; set; } = SingletonId;

    /// <summary>Identity of the app process that currently owns scheduling.</summary>
    public string OwnerId { get; set; } = string.Empty;

    /// <summary>The configured worker identity, kept for the status projection and logs.</summary>
    public string WorkerId { get; set; } = string.Empty;

    /// <summary>After this instant a different process may take the lease over.</summary>
    public DateTimeOffset LeaseExpiresAt { get; set; }

    /// <summary>When the current ownership period began (renewals keep the original value).</summary>
    public DateTimeOffset AcquiredAt { get; set; }

    /// <summary>When this owner last extended the lease.</summary>
    public DateTimeOffset RenewedAt { get; set; }

    /// <summary>Set when the owner released the lease on graceful shutdown.</summary>
    public DateTimeOffset? ReleasedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
