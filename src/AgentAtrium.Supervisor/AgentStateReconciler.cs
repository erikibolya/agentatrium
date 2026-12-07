using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Supervisor;

/// <summary>
/// Keeps agent availability truthful: an agent is only <see cref="AgentState.Error"/> while it
/// genuinely cannot work. A terminal run (a block, a crash, a restart) leaves the task's stop
/// reason on the task row; the agent returns to <see cref="AgentState.Idle"/> because it is free to
/// take the next task.
/// </summary>
/// <remarks>
/// <para>
/// The lifecycle already writes <see cref="AgentState.Idle"/> when a run ends, including a blocked
/// task. This reconciler is the repair path for state written by an older build, a hand-edited row
/// or a crash between the run ending and the lifecycle update. It runs once at worker startup and
/// on every supervisor tick, so a stale Error cannot survive a restart or a loop pass.
/// </para>
/// <para>
/// Only an agent with no active run is reset. An agent that still owns a
/// <see cref="RunStatus.Starting"/>, <see cref="RunStatus.Running"/> or
/// <see cref="RunStatus.WaitingForApproval"/> run is left alone: its live state belongs to that run.
/// </para>
/// </remarks>
public sealed class AgentStateReconciler(
    IDbContextFactory<AtriumDbContext> factory,
    TimeProvider time,
    ILogger<AgentStateReconciler> logger)
{
    /// <summary>
    /// Clears every stale <see cref="AgentState.Error"/> that has no active run.
    /// </summary>
    /// <returns>The number of agents reset to <see cref="AgentState.Idle"/>.</returns>
    public async Task<int> ReconcileAsync(CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var error = AgentState.Error.ToString();
        var idle = AgentState.Idle.ToString();

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var rows = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "Agents" AS a
            SET "State" = {idle},
                "CurrentTask" = NULL,
                "StateChangedAt" = {now}
            WHERE a."State" = {error}
              AND NOT EXISTS (
                  SELECT 1
                  FROM "Runs" AS active
                  WHERE active."AgentInstanceId" = a."Id"
                    AND active."Status" IN ('Starting', 'Running', 'WaitingForApproval')
              )
            """,
            cancellationToken);

        if (rows > 0)
        {
            logger.LogInformation(
                "Agent state reconciliation reset {AgentCount} stale Error agent(s) to Idle because no run is active.",
                rows);
        }

        return rows;
    }
}
