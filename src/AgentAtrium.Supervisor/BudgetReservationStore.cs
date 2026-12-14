using System.Globalization;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Supervisor;

/// <summary>One durable reservation a caller must bind to a claim or release.</summary>
internal sealed record BudgetReservationTicket(Guid Id, decimal AmountUsd)
{
    /// <summary>A ticket with no row, used when the project row is gone and no gate applies.</summary>
    public static BudgetReservationTicket None { get; } = new(Guid.Empty, 0m);

    public bool HasRow => Id != Guid.Empty;
}

/// <summary>The result of an admission attempt before a claim is requested.</summary>
internal readonly record struct BudgetReservationAttempt(
    bool Acquired,
    BudgetReservationTicket? Ticket,
    LoopBudgetDecision Decision,
    bool TerminalExhausted)
{
    public static BudgetReservationAttempt Allowed(BudgetReservationTicket? ticket) =>
        new(true, ticket, LoopBudgetDecision.None, false);

    public static BudgetReservationAttempt Refused(
        LoopBudgetDecision decision,
        bool terminalExhausted) =>
        new(false, null, decision, terminalExhausted);
}

/// <summary>
/// A snapshot of the project's live reservations and the caller's share of it.
/// </summary>
internal readonly record struct OutstandingBudgetReservations(
    decimal TotalUsd,
    decimal TodayUsd,
    decimal OwnUsd)
{
    /// <summary>Reserved by other in-flight runs; the caller's own reservation is excluded.</summary>
    public decimal OthersUsd => Math.Max(0m, TotalUsd - OwnUsd);

    public decimal OthersTodayUsd => Math.Max(0m, TodayUsd - OwnUsd);
}

/// <summary>
/// The durable budget reservation ledger. A builder claim first takes a reservation; the project
/// and daily gates count terminal spend plus every live reservation, so concurrent claims cannot
/// all pass the same terminal-spend check and overspend by N run costs.
/// </summary>
/// <remarks>
/// <para>
/// Admission is serialized per project with a transaction-scoped PostgreSQL advisory lock. The
/// lock covers the read of terminal spend and outstanding reservations and the insert, so two
/// processes cannot both observe the same headroom and insert. Inside the lock the reservation
/// size is the configured estimate capped by the project and daily headroom; a reservation that
/// cannot be taken is reported, never forced past the limit.
/// </para>
/// <para>
/// A reservation is live only while it is an unexpired pending claim or its task is still Running
/// at the exact claim attempt and no terminal run exists for that attempt. A stale row therefore
/// cannot block budget forever after a crash, and a terminal run cannot be counted twice: its cost
/// is in the terminal sum and its reservation is excluded.
/// </para>
/// </remarks>
public sealed class BudgetReservationStore(
    IDbContextFactory<AtriumDbContext> factory,
    IOptions<SupervisorOptions> options,
    TimeProvider time)
{
    /// <summary>How long an unbound reservation waits for the work source before it expires.</summary>
    internal static readonly TimeSpan PendingLifetime = TimeSpan.FromMinutes(2);

    private static readonly RunStatus[] TerminalRunStatuses =
    [
        RunStatus.Succeeded,
        RunStatus.Failed,
        RunStatus.TimedOut,
        RunStatus.Cancelled
    ];

    /// <summary>
    /// Takes one reservation for a builder claim in the project, or reports why it cannot.
    /// The caller must bind it to the exact claim or release it.
    /// </summary>
    internal async Task<BudgetReservationAttempt> TryReserveAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        var configuredAmount = options.Value.BudgetReservationUsd;
        if (configuredAmount <= 0m)
        {
            configuredAmount = SupervisorOptions.DefaultBudgetReservationUsd;
        }

        await using var strategyDb = await factory.CreateDbContextAsync(cancellationToken);
        var strategy = strategyDb.Database.CreateExecutionStrategy();

        return await strategy.ExecuteAsync(
            async token =>
            {
                var now = time.GetUtcNow();

                await using var db = await factory.CreateDbContextAsync(token);
                await using var transaction = await db.Database.BeginTransactionAsync(token);

                // One admission at a time per project. The lock is released on commit/rollback;
                // it is the same primitive the queue uses for its cross-process claim fences.
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT pg_advisory_xact_lock(hashtextextended({projectId.ToString("D")}, 0));",
                    token);

                await CleanupStaleAsync(db, projectId, now, token);

                var project = await db.Projects
                    .AsNoTracking()
                    .Where(row => row.Id == projectId)
                    .Select(row => new { row.BudgetUsd, row.DailyBudgetUsd })
                    .SingleOrDefaultAsync(token);

                if (project is null)
                {
                    await transaction.CommitAsync(CancellationToken.None);
                    return BudgetReservationAttempt.Allowed(BudgetReservationTicket.None);
                }

                var terminalRuns = db.Runs
                    .AsNoTracking()
                    .Where(run => run.Task.ProjectId == projectId
                        && TerminalRunStatuses.Contains(run.Status));

                var totalSpent = await terminalRuns.SumAsync(
                    run => run.CostUsd + run.ReviewCostUsd,
                    token);

                var dayStart = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
                var dayEnd = dayStart.AddDays(1);
                var spentToday = project.DailyBudgetUsd is null
                    ? 0m
                    : await terminalRuns
                        .Where(run => run.StartedAt >= dayStart && run.StartedAt < dayEnd)
                        .SumAsync(run => run.CostUsd + run.ReviewCostUsd, token);

                var outstanding = await ReadOutstandingCoreAsync(
                    db,
                    projectId,
                    now,
                    taskId: null,
                    attempt: null,
                    token);

                // Terminal spend alone exhausted is a durable budget stop. Reservations exhausting
                // the headroom is temporary; the caller waits for them to settle instead.
                var terminalDecision = LoopBudgetCalculator.Evaluate(
                    totalSpent,
                    project.BudgetUsd,
                    spentToday,
                    project.DailyBudgetUsd);
                if (terminalDecision.Exhausted)
                {
                    await transaction.CommitAsync(CancellationToken.None);
                    return BudgetReservationAttempt.Refused(terminalDecision, terminalExhausted: true);
                }

                var admission = LoopBudgetCalculator.Evaluate(
                    totalSpent,
                    outstanding.TotalUsd,
                    project.BudgetUsd,
                    spentToday,
                    outstanding.TodayUsd,
                    project.DailyBudgetUsd);
                if (admission.Exhausted)
                {
                    await transaction.CommitAsync(CancellationToken.None);
                    return BudgetReservationAttempt.Refused(admission, terminalExhausted: false);
                }

                var remainingProject = project.BudgetUsd - totalSpent - outstanding.TotalUsd;
                var remainingToday = project.DailyBudgetUsd is { } daily
                    ? daily - spentToday - outstanding.TodayUsd
                    : decimal.MaxValue;

                var reserve = Math.Min(configuredAmount, Math.Min(remainingProject, remainingToday));
                if (reserve < 0.0001m)
                {
                    await transaction.CommitAsync(CancellationToken.None);
                    return BudgetReservationAttempt.Refused(
                        NoHeadroomDecision(totalSpent, spentToday, project.BudgetUsd, project.DailyBudgetUsd, remainingToday),
                        terminalExhausted: false);
                }

                var id = Guid.NewGuid();
                var amount = decimal.Round(reserve, 4, MidpointRounding.ToZero);

                db.BudgetReservations.Add(new BudgetReservation
                {
                    Id = id,
                    ProjectId = projectId,
                    AmountUsd = amount,
                    StartedAt = now,
                    CreatedAt = now,
                    ExpiresAt = now + PendingLifetime
                });

                await db.SaveChangesAsync(token);
                await transaction.CommitAsync(CancellationToken.None);

                return BudgetReservationAttempt.Allowed(new BudgetReservationTicket(id, amount));
            },
            cancellationToken);
    }

    /// <summary>
    /// Binds a pending reservation to the exact claim. A false result means the row is gone (for
    /// example it expired); the caller must not start the run without a reservation.
    /// </summary>
    internal async Task<bool> AttachAsync(
        BudgetReservationTicket ticket,
        TaskClaim claim,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(claim);

        if (!ticket.HasRow)
        {
            return true;
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var rows = await db.BudgetReservations
            .Where(row => row.Id == ticket.Id && row.TaskId == null)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(row => row.TaskId, claim.TaskId)
                    .SetProperty(row => row.Attempt, claim.Attempt)
                    .SetProperty(row => row.LeaseOwner, claim.LeaseOwner)
                    .SetProperty(row => row.ExpiresAt, (DateTimeOffset?)null),
                cancellationToken);

        return rows == 1;
    }

    /// <summary>Releases one unresolved ticket. A missing row is already released.</summary>
    internal async Task ReleaseAsync(
        BudgetReservationTicket ticket,
        CancellationToken cancellationToken = default)
    {
        if (!ticket.HasRow)
        {
            return;
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await db.BudgetReservations
            .Where(row => row.Id == ticket.Id)
            .ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>
    /// Releases the reservation owned by one exact claim. It is deliberately idempotent and is
    /// called for every terminal run outcome (success, failure, timeout or cancellation) and for
    /// a run-less budget block, where no run row was created.
    /// </summary>
    internal async Task ReleaseClaimAsync(
        TaskClaim claim,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(claim);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await db.BudgetReservations
            .Where(row => row.TaskId == claim.TaskId && row.Attempt == claim.Attempt)
            .ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>
    /// Raises the reservation to the live accrued cost. The reservation never shrinks; keeping
    /// the higher estimate protects the budget if the final cost exceeds the earlier poll.
    /// </summary>
    internal async Task TrueUpAsync(
        TaskClaim claim,
        decimal liveCostUsd,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(claim);
        if (liveCostUsd <= 0m)
        {
            return;
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await db.BudgetReservations
            .Where(row => row.TaskId == claim.TaskId
                && row.Attempt == claim.Attempt
                && row.AmountUsd < liveCostUsd)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(row => row.AmountUsd, liveCostUsd),
                cancellationToken);
    }

    /// <summary>
    /// Reads the live reservation ledger for a project. <paramref name="taskId"/> and
    /// <paramref name="attempt"/> identify the caller's own reservation so the live poll can
    /// replace it with the run's observed cost instead of counting both.
    /// </summary>
    internal async Task<OutstandingBudgetReservations> ReadOutstandingAsync(
        Guid projectId,
        DateTimeOffset now,
        Guid? taskId = null,
        int? attempt = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await ReadOutstandingCoreAsync(db, projectId, now, taskId, attempt, cancellationToken);
    }

    private static async Task<OutstandingBudgetReservations> ReadOutstandingCoreAsync(
        AtriumDbContext db,
        Guid projectId,
        DateTimeOffset now,
        Guid? taskId,
        int? attempt,
        CancellationToken cancellationToken)
    {
        var dayStart = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var dayEnd = dayStart.AddDays(1);

        var row = await db.Database.SqlQuery<OutstandingRow>($"""
            SELECT
                COALESCE(SUM(r."AmountUsd"), 0) AS "TotalUsd",
                COALESCE(
                    SUM(CASE
                        WHEN r."StartedAt" >= {dayStart} AND r."StartedAt" < {dayEnd}
                        THEN r."AmountUsd" ELSE 0 END),
                    0) AS "TodayUsd",
                COALESCE(
                    SUM(CASE
                        WHEN r."TaskId" = {taskId} AND r."Attempt" = {attempt}
                        THEN r."AmountUsd" ELSE 0 END),
                    0) AS "OwnUsd"
            FROM "BudgetReservations" AS r
            WHERE r."ProjectId" = {projectId}
              AND (
                  (r."TaskId" IS NULL AND r."ExpiresAt" IS NOT NULL AND r."ExpiresAt" > {now})
                  OR (
                      r."TaskId" IS NOT NULL
                      AND r."Attempt" IS NOT NULL
                      AND EXISTS (
                          SELECT 1
                          FROM "TaskItems" AS t
                          WHERE t."Id" = r."TaskId"
                            AND t."Status" = 'Running'
                            AND t."Attempts" = r."Attempt"
                      )
                      AND NOT EXISTS (
                          SELECT 1
                          FROM "Runs" AS run
                          WHERE run."TaskId" = r."TaskId"
                            AND run."Attempt" = r."Attempt"
                            AND run."Status" IN ('Succeeded', 'Failed', 'TimedOut', 'Cancelled')
                      )
                  )
              )
            """).SingleAsync(cancellationToken);

        return new OutstandingBudgetReservations(row.TotalUsd, row.TodayUsd, row.OwnUsd);
    }

    private static Task<int> CleanupStaleAsync(
        AtriumDbContext db,
        Guid projectId,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            DELETE FROM "BudgetReservations" AS r
            WHERE r."ProjectId" = {projectId}
              AND NOT (
                  (r."TaskId" IS NULL AND r."ExpiresAt" IS NOT NULL AND r."ExpiresAt" > {now})
                  OR (
                      r."TaskId" IS NOT NULL
                      AND r."Attempt" IS NOT NULL
                      AND EXISTS (
                          SELECT 1
                          FROM "TaskItems" AS t
                          WHERE t."Id" = r."TaskId"
                            AND t."Status" = 'Running'
                            AND t."Attempts" = r."Attempt"
                      )
                      AND NOT EXISTS (
                          SELECT 1
                          FROM "Runs" AS run
                          WHERE run."TaskId" = r."TaskId"
                            AND run."Attempt" = r."Attempt"
                            AND run."Status" IN ('Succeeded', 'Failed', 'TimedOut', 'Cancelled')
                      )
                  )
              )
            """,
            cancellationToken);

    private static LoopBudgetDecision NoHeadroomDecision(
        decimal totalSpentUsd,
        decimal spentTodayUsd,
        decimal projectBudgetUsd,
        decimal? dailyBudgetUsd,
        decimal remainingToday)
    {
        var limit = dailyBudgetUsd is { } daily && remainingToday <= projectBudgetUsd - totalSpentUsd
            ? new LoopBudgetDecision(
                LoopBudgetGate.Daily,
                spentTodayUsd,
                daily,
                $"The daily budget of ${Format(daily)} has no headroom left for another run reservation.")
            : new LoopBudgetDecision(
                LoopBudgetGate.Project,
                totalSpentUsd,
                projectBudgetUsd,
                $"The project budget of ${Format(projectBudgetUsd)} has no headroom left for another run reservation.");

        return limit;
    }

    private static string Format(decimal value) =>
        value.ToString("0.00##", CultureInfo.InvariantCulture);

    private sealed class OutstandingRow
    {
        public decimal TotalUsd { get; set; }
        public decimal TodayUsd { get; set; }
        public decimal OwnUsd { get; set; }
    }
}
