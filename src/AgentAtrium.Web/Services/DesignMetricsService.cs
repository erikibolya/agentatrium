using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>
/// The design-cycle read model for one project. Everything is derived from persisted rows: study
/// creation/approval timestamps, rounds, design-run and review cost, and active preview sessions.
/// It never invents a metric from a prompt or a log line.
/// </summary>
public sealed record DesignMetrics(
    int Studies,
    int Approved,
    int InReview,
    double? AverageCycleHours,
    double? AverageRounds,
    decimal DesignCostUsd,
    int ActivePreviews)
{
    public static DesignMetrics Empty { get; } = new(0, 0, 0, null, null, 0m, 0);
}

/// <summary>The per-project design metrics used by the Design list header.</summary>
public interface IDesignMetricsService
{
    Task<DesignMetrics> GetAsync(
        Guid projectId,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class DesignMetricsService(
    IDbContextFactory<AtriumDbContext> factory,
    TimeProvider time,
    IProjectAccess? access = null) : IDesignMetricsService
{
    public async Task<DesignMetrics> GetAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        if (!await access.AllowsAsync(projectId, ProjectCapability.Read, cancellationToken))
        {
            return DesignMetrics.Empty;
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var now = time.GetUtcNow();

        var studies = await db.DesignStudies
            .AsNoTracking()
            .Where(study => study.ProjectId == projectId)
            .Select(study => new
            {
                study.Status,
                study.Round,
                study.CreatedAt,
                study.ApprovedAt
            })
            .ToListAsync(cancellationToken);

        var approved = studies.Where(study => study.Status == DesignStudyStatus.Approved).ToArray();
        var cycleHours = approved
            .Where(study => study.ApprovedAt is not null)
            .Select(study => (study.ApprovedAt!.Value - study.CreatedAt).TotalHours)
            .Where(hours => hours >= 0)
            .ToArray();

        // Design runs count toward project spend like any other run. The review cost is kept
        // separate on the run row, so both columns are summed here without double counting.
        var cost = await db.Runs
            .AsNoTracking()
            .Where(run => run.Task.ProjectId == projectId
                && run.Task.Kind == TaskKind.DesignStudy)
            .Select(run => run.CostUsd + run.ReviewCostUsd)
            .SumAsync(cancellationToken);

        var activePreviews = await db.DesignPreviewSessions
            .AsNoTracking()
            .CountAsync(
                session => session.Study.ProjectId == projectId
                    && session.Status == DesignPreviewStatus.Ready
                    && session.ExpiresAt > now,
                cancellationToken);

        return new DesignMetrics(
            studies.Count,
            approved.Length,
            studies.Count(study => study.Status == DesignStudyStatus.Review),
            cycleHours.Length == 0 ? null : Math.Round(cycleHours.Average(), 2),
            approved.Length == 0 ? null : Math.Round(approved.Average(study => (double)study.Round), 2),
            cost,
            activePreviews);
    }
}
