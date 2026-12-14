using AgentAtrium.Core.Design;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Supervisor;

/// <summary>
/// The bounded branch-retention job. An approved design branch is kept while its implementation
/// task is in flight; it is deleted once that task is Done or Cancelled, or when the retention
/// window expires. A design branch is never merged, so the job is the only owner of its lifetime.
/// </summary>
public interface IDesignBranchCleanupService
{
    /// <summary>Deletes every eligible retained design branch and returns how many were released.</summary>
    Task<int> CleanupAsync(CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class DesignBranchCleanupService(
    IDbContextFactory<AtriumDbContext> factory,
    IWorktreeService worktrees,
    IOptions<DesignStudioOptions> options,
    TimeProvider time,
    ILogger<DesignBranchCleanupService> logger) : IDesignBranchCleanupService
{
    public async Task<int> CleanupAsync(CancellationToken cancellationToken = default)
    {
        var retention = TimeSpan.FromDays(Math.Max(0, options.Value.BranchRetentionDays));
        var now = time.GetUtcNow();

        List<DesignStudy> candidates;
        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            candidates = await db.DesignStudies
                .AsNoTracking()
                .Include(study => study.Project)
                .Include(study => study.ImplementationTask)
                .Where(study => study.Status == DesignStudyStatus.Approved
                    && study.BranchRetained
                    && study.BranchName != null)
                .ToListAsync(cancellationToken);
        }

        var cleaned = 0;
        foreach (var candidate in candidates)
        {
            var implementationTerminal = candidate.ImplementationTask?.Status is
                WorkItemStatus.Done or WorkItemStatus.Cancelled;
            var retentionExpired = candidate.ApprovedAt is { } approvedAt
                && approvedAt + retention <= now;

            if (!implementationTerminal && !retentionExpired)
            {
                continue;
            }

            try
            {
                await worktrees.DeleteBranchAsync(
                    candidate.Project,
                    candidate.BranchName!,
                    force: true,
                    cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(
                    ex,
                    "The retained design branch {Branch} of study {StudyId} could not be deleted; the next cleanup pass retries.",
                    candidate.BranchName,
                    candidate.Id);
                continue;
            }

            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            var study = await db.DesignStudies.SingleOrDefaultAsync(
                row => row.Id == candidate.Id,
                cancellationToken);
            if (study is not null && study.BranchRetained)
            {
                study.BranchRetained = false;
                study.UpdatedAt = now;
                await db.SaveChangesAsync(cancellationToken);
            }

            cleaned++;
            logger.LogInformation(
                "Retention released design branch {Branch} of study {StudyId} after implementation status {Status}.",
                candidate.BranchName,
                candidate.Id,
                candidate.ImplementationTask?.Status.ToString() ?? "(none)");
        }

        return cleaned;
    }
}
