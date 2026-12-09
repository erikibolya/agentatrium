using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Infrastructure.Security;

/// <summary>
/// Keeps the bootstrap administrator's membership rows in sync with the project table. The admin
/// bypasses membership for authorization, but the rows make an existing installation's sharing
/// history explicit and keep a later role change from silently losing access to old projects.
/// </summary>
internal static class ProjectMembershipBackfill
{
    public static async Task<int> EnsureAdminMembershipsAsync(
        AtriumDbContext db,
        Guid adminId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var existingProjectIds = await db.ProjectMemberships
            .AsNoTracking()
            .Where(row => row.AccountId == adminId)
            .Select(row => row.ProjectId)
            .ToListAsync(cancellationToken);

        var existing = existingProjectIds.ToHashSet();
        var missingProjectIds = await db.Projects
            .AsNoTracking()
            .Where(row => !existing.Contains(row.Id))
            .Select(row => row.Id)
            .ToListAsync(cancellationToken);

        if (missingProjectIds.Count == 0)
        {
            return 0;
        }

        db.ProjectMemberships.AddRange(missingProjectIds.Select(projectId => new ProjectMembership
        {
            ProjectId = projectId,
            AccountId = adminId,
            CanReview = true,
            CreatedAt = now,
            UpdatedAt = now,
            CreatedByAccountId = adminId,
            UpdatedByAccountId = adminId
        }));

        await db.SaveChangesAsync(cancellationToken);
        return missingProjectIds.Count;
    }
}
