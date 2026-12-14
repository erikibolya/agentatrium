using AgentAtrium.Supervisor;
using AgentAtrium.Web.Models;

namespace AgentAtrium.Web.Mcp;

/// <summary>
/// Maps the services' existing read DTOs into the MCP contract. Keeping the mapping pure means the
/// board, run-history and MCP surfaces share one source of persisted values.
/// </summary>
public static class McpReadMapping
{
    public static ProjectRead ToRead(this AgentAtrium.Web.Services.ProjectOption project) =>
        new(
            project.Id,
            project.Name,
            project.RepoPath,
            project.DefaultBranch,
            project.BudgetUsd,
            project.DailyBudgetUsd,
            project.ReviewMode,
            project.CreatedAt,
            project.ArchivedAt);

    public static SupervisorRead ToRead(this SupervisorSnapshot snapshot) =>        new(
            snapshot.IsAlive,
            snapshot.WorkerId,
            snapshot.Status,
            snapshot.LastTick,
            snapshot.ActiveTasks,
            snapshot.Capacity,
            snapshot.LastRecoveryAt,
            snapshot.LastRecoveredCount,
            McpRedaction.Text(snapshot.LastRecoveryError),
            snapshot.Lease is { } lease
                ? new SupervisorLeaseRead(
                    lease.IsOwner,
                    lease.InstanceId,
                    lease.OwnerId,
                    lease.WorkerId,
                    lease.LeaseExpiresAt,
                    lease.AcquiredAt,
                    lease.ReleasedAt,
                    lease.UpdatedAt,
                    McpRedaction.Text(lease.LastError))
                : null);

    public static BoardAgentRead ToBoardAgent(this AgentCard agent) =>
        new(
            agent.Id,
            agent.Name,
            agent.Role,
            agent.Initials,
            agent.Color,
            agent.State.ToString(),
            McpRedaction.Text(agent.CurrentTask),
            agent.DeskIndex,
            agent.StateChangedAt,
            agent.CostToday);

    public static BoardTaskRead ToBoardTask(this TaskCard task) =>
        new(
            task.Id,
            task.Title,
            task.Role,
            task.Status.ToString(),
            task.Priority,
            task.ParentTaskId,
            task.ParentTitle,
            task.CreatedAt,
            task.StartedAt,
            task.ChildTaskCount,
            task.ChildTasksDone,
            task.ChildTasksRunning,
            task.StopReason?.ToString(),
            McpRedaction.Text(task.StopDetail),
            task.LatestRun is { } run
                ? new BoardRunRead(
                    run.Id,
                    run.Status.ToString(),
                    run.Attempt,
                    McpRedaction.Text(run.FailureReason),
                    run.VerifyExitCode,
                    run.CommitSha,
                    run.BranchName,
                    run.CostUsd,
                    run.StartedAt,
                    run.EndedAt,
                    task.AgentName,
                    task.AgentInitials,
                    run.Review?.Verdict.ToString(),
                    run.Decision?.Decision.ToString())
                : null);

    public static RunSummaryRead ToSummary(this RunListItem run) =>
        new(
            run.Id,
            run.TaskId,
            McpRedaction.Text(run.TaskTitle) ?? string.Empty,
            run.ProjectId,
            run.ProjectName ?? string.Empty,
            run.AgentId,
            McpRedaction.Text(run.AgentName) ?? string.Empty,
            run.AgentInitials,
            run.Attempt,
            run.Status.ToString(),
            run.StartedAt,
            run.EndedAt,
            run.Duration?.TotalSeconds,
            run.CostUsd,
            run.Tokens,
            McpRedaction.Text(run.FailureReason),
            run.CommitSha,
            run.BranchName,
            run.VerifyExitCode);

    public static RunDetailRead ToRead(this RunDetail run) =>
        new(
            run.Id,
            run.TaskId,
            McpRedaction.Text(run.TaskTitle) ?? string.Empty,
            run.ProjectId,
            McpRedaction.Text(run.ProjectName) ?? string.Empty,
            run.AgentId,
            McpRedaction.Text(run.AgentName) ?? string.Empty,
            run.AgentInitials,
            run.Attempt,
            run.Status.ToString(),
            run.StartedAt,
            run.EndedAt,
            run.Duration?.TotalSeconds,
            run.CostUsd,
            run.Tokens,
            McpRedaction.Text(run.Summary),
            McpRedaction.Text(run.DiffStat),
            run.CommitSha,
            run.BranchName,
            run.VerifyExitCode,
            run.VerifyDurationMs,
            McpRedaction.Text(run.FailureReason),
            McpRedaction.Text(run.Feedback),
            run.TaskStatus?.ToString(),
            run.IsLatestRun,
            run.Events
                .TakeLast(200)
                .Select(runEvent => new RunEventRead(
                    runEvent.Id,
                    run.Id,
                    runEvent.Type,
                    runEvent.CreatedAt,
                    McpRedaction.Json(runEvent.PayloadJson)))
                .ToArray(),
            run.Review is { } review
                ? new ReviewSummaryRead(
                    review.Verdict.ToString(),
                    McpRedaction.Text(review.Summary) ?? string.Empty,
                    McpRedaction.Text(review.Feedback) ?? string.Empty,
                    McpRedaction.Text(review.ReviewerAgent) ?? string.Empty,
                    review.ReviewerRole,
                    review.ErrorCode,
                    McpRedaction.Text(review.Error),
                    review.CreatedAt,
                    review.Findings.Select(finding => new ReviewFindingRead(
                        finding.File,
                        finding.Line,
                        finding.Severity.ToString(),
                        McpRedaction.Text(finding.Message) ?? string.Empty)).ToArray())
                : null,
            run.Decision is { } decision
                ? new DecisionSummaryRead(
                    decision.Decision.ToString(),
                    decision.Actor,
                    McpRedaction.Text(decision.Feedback),
                    decision.Merged,
                    decision.MergeCommitSha,
                    decision.DecidedAt,
                    decision.ErrorCode,
                    McpRedaction.Text(decision.Error))
                : null);
}
