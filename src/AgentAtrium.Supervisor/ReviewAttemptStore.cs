using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Supervisor;

/// <summary>
/// The durable reviewer claim returned by <see cref="ReviewAttemptStore.TryClaimAsync"/>. A busy
/// claim is not an error: another process or tick owns the run's reviewer attempt and this caller
/// must not create a second session.
/// </summary>
internal sealed record ReviewAttemptClaim(
    bool Acquired,
    Guid Id,
    string LeaseOwner,
    int Attempt,
    string? SessionId,
    string? Directory)
{
    public static ReviewAttemptClaim BusyClaim(Guid? id = null) =>
        new(false, id ?? Guid.Empty, string.Empty, 0, null, null);

    public static ReviewAttemptClaim New(
        Guid id,
        string leaseOwner,
        int attempt,
        string? sessionId,
        string? directory) =>
        new(true, id, leaseOwner, attempt, sessionId, directory);

    /// <summary>True when a recorded OpenCode session must be resumed instead of creating one.</summary>
    public bool CanResume => Acquired && !string.IsNullOrWhiteSpace(SessionId);
}

/// <summary>
/// Owns the durable <see cref="ReviewAttempt"/> claim. The row is inserted before the reviewer
/// session is created, and every later write is fenced by the lease owner so a process that lost
/// the claim can never persist a duplicate verdict.
/// </summary>
/// <remarks>
/// The one-active-claim invariant is the unique partial index
/// <c>ux_review_attempts_active_run</c>; the conditional UPDATEs below are the second fence. An
/// expired claim is not deleted: a new process takes the same row over, which is what lets the
/// reviewer session id survive a crash between the prompt and the approval.
/// </remarks>
internal sealed class ReviewAttemptStore(
    IDbContextFactory<AtriumDbContext> factory,
    IOptions<SupervisorOptions> options,
    TimeProvider time)
{
    private TimeSpan Lease =>
        TimeSpan.FromSeconds(Math.Max(5, options.Value.ReviewAttemptLeaseSeconds));

    /// <summary>
    /// Claims the run's reviewer lane, or reports that another owner has it. An expired attempt is
    /// taken over in place, keeping its attempt number and recorded session so the caller can
    /// resume it; a run without an active attempt gets a new attempt row.
    /// </summary>
    public async Task<ReviewAttemptClaim> TryClaimAsync(Run run, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var expiresAt = now + Lease;
        var owner = Guid.NewGuid().ToString("N");

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var active = await db.ReviewAttempts
            .AsNoTracking()
            .Where(row => row.RunId == run.Id &&
                          (row.Status == ReviewAttemptStatus.Pending ||
                           row.Status == ReviewAttemptStatus.Prompted))
            .OrderByDescending(row => row.Attempt)
            .FirstOrDefaultAsync(cancellationToken);

        if (active is not null)
        {
            if (active.LeaseExpiresAt > now)
            {
                return ReviewAttemptClaim.BusyClaim(active.Id);
            }

            // One conditional statement decides the takeover: two processes that both saw the
            // expired lease cannot both win.
            var taken = await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE "ReviewAttempts"
                SET "LeaseOwner" = {owner},
                    "LeaseExpiresAt" = {expiresAt},
                    "UpdatedAt" = {now}
                WHERE "Id" = {active.Id}
                  AND "Status" IN ('Pending', 'Prompted')
                  AND "LeaseExpiresAt" <= {now}
                """,
                cancellationToken);

            return taken == 1
                ? ReviewAttemptClaim.New(
                    active.Id,
                    owner,
                    active.Attempt,
                    active.OpenCodeSessionId,
                    active.Directory)
                : ReviewAttemptClaim.BusyClaim(active.Id);
        }

        var previousAttempts = await db.ReviewAttempts
            .AsNoTracking()
            .Where(row => row.RunId == run.Id)
            .MaxAsync(row => (int?)row.Attempt, cancellationToken) ?? 0;

        var id = Guid.NewGuid();
        var attempt = previousAttempts + 1;

        // The unique partial index (or the run/attempt key) makes exactly one concurrent insert
        // win; the loser observes zero rows and must report a conflict.
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "ReviewAttempts"
                ("Id", "RunId", "TaskId", "WorkerId", "OpenCodeSessionId", "Directory",
                 "Status", "Attempt", "LeaseOwner", "LeaseExpiresAt", "CreatedAt", "UpdatedAt")
            VALUES
                ({id}, {run.Id}, {run.TaskId}, {run.WorkerId}, NULL, NULL,
                 {ReviewAttemptStatus.Pending.ToString()}, {attempt}, {owner}, {expiresAt}, {now}, {now})
            ON CONFLICT DO NOTHING
            """,
            cancellationToken);

        return inserted == 1
            ? ReviewAttemptClaim.New(id, owner, attempt, null, null)
            : ReviewAttemptClaim.BusyClaim();
    }

    /// <summary>
    /// Extends the lease while the attempt is still owned. Returns false when the claim was lost;
    /// the caller must then stop instead of writing evidence another process may also write.
    /// </summary>
    public async Task<bool> TryExtendAsync(
        ReviewAttemptClaim claim,
        CancellationToken cancellationToken)
    {
        if (!claim.Acquired)
        {
            return false;
        }

        var now = time.GetUtcNow();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var rows = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "ReviewAttempts"
            SET "LeaseExpiresAt" = {now + Lease},
                "UpdatedAt" = {now}
            WHERE "Id" = {claim.Id}
              AND "LeaseOwner" = {claim.LeaseOwner}
              AND "Status" IN ('Pending', 'Prompted')
            """,
            cancellationToken);
        return rows == 1;
    }

    /// <summary>
    /// Records the created OpenCode session before the prompt is sent. The session id is the
    /// crash-recovery key: after a lost process the new owner can wait on this exact session.
    /// </summary>
    public async Task<bool> AttachSessionAsync(
        ReviewAttemptClaim claim,
        string sessionId,
        string directory,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var rows = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "ReviewAttempts"
            SET "OpenCodeSessionId" = {sessionId},
                "Directory" = {directory},
                "Status" = {ReviewAttemptStatus.Prompted.ToString()},
                "LeaseExpiresAt" = {now + Lease},
                "UpdatedAt" = {now}
            WHERE "Id" = {claim.Id}
              AND "LeaseOwner" = {claim.LeaseOwner}
              AND "Status" IN ('Pending', 'Prompted')
            """,
            cancellationToken);
        return rows == 1;
    }

    /// <summary>Closes the attempt after a verdict, error or interruption. Idempotent.</summary>
    public async Task CompleteAsync(
        ReviewAttemptClaim claim,
        ReviewAttemptStatus status,
        CancellationToken cancellationToken)
    {
        if (!claim.Acquired ||
            status is ReviewAttemptStatus.Pending or ReviewAttemptStatus.Prompted)
        {
            return;
        }

        var now = time.GetUtcNow();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "ReviewAttempts"
            SET "Status" = {status.ToString()},
                "LeaseExpiresAt" = {now},
                "UpdatedAt" = {now},
                "CompletedAt" = {now}
            WHERE "Id" = {claim.Id}
              AND "LeaseOwner" = {claim.LeaseOwner}
              AND "Status" IN ('Pending', 'Prompted')
            """,
            cancellationToken);
    }

    /// <summary>
    /// Closes any active attempt for a run that already has review evidence. This repairs the
    /// narrow crash window after the approval insert and before the attempt was completed.
    /// </summary>
    public async Task CloseActiveForRunAsync(
        Guid runId,
        ReviewAttemptStatus status,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "ReviewAttempts"
            SET "Status" = {status.ToString()},
                "LeaseExpiresAt" = {now},
                "UpdatedAt" = {now},
                "CompletedAt" = {now}
            WHERE "RunId" = {runId}
              AND "Status" IN ('Pending', 'Prompted')
            """,
            cancellationToken);
    }
}
