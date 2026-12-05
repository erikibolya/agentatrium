using System.Linq.Expressions;
using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>A minimal project entry for the global project switcher and the project cards.</summary>
/// <param name="Id">The project id.</param>
/// <param name="Name">The project name shown on the card and in the switcher.</param>
/// <param name="RepoPath">The repository checkout; never a delete target.</param>
/// <param name="DefaultBranch">The branch recorded by the project.</param>
/// <param name="WorktreeRoot">Optional worktree root used by the delete copy.</param>
/// <param name="BudgetUsd">The project budget shown on the card.</param>
/// <param name="ArchivedAt">Null for an active project; the archive timestamp otherwise.</param>
/// <param name="Counts">The recorded inventory used by the lifecycle dialogs.</param>
public sealed record ProjectOption(
    Guid Id,
    string Name,
    string RepoPath = "",
    string DefaultBranch = "main",
    string? WorktreeRoot = null,
    decimal BudgetUsd = 0m,
    DateTimeOffset? ArchivedAt = null,
    ProjectArtifactCounts? Counts = null)
{
    public bool IsArchived => ArchivedAt is not null;
}

/// <summary>
/// Reads the project list without loading a full board snapshot. The switcher is present on every
/// page, so this must stay a cheap two-column query.
/// </summary>
/// <remarks>
/// An archived project is read-only history and is invisible to <see cref="ListAsync"/>: it is not
/// offered as a switcher entry or a board default. <see cref="ListArchivedAsync"/> is the explicit
/// path used by the Projects page's Archived filter. Restore is the only path back.
/// </remarks>
public interface IProjectDirectory
{
    /// <summary>Active projects only, ordered oldest first.</summary>
    Task<IReadOnlyList<ProjectOption>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>Archived projects only, newest archive first.</summary>
    Task<IReadOnlyList<ProjectOption>> ListArchivedAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ProjectOption>>([]);

    /// <summary>One project with its recorded inventory, including an archived project.</summary>
    Task<ProjectOption?> GetAsync(Guid projectId, CancellationToken cancellationToken = default) =>
        Task.FromResult<ProjectOption?>(null);
}

/// <inheritdoc />
public sealed class ProjectDirectory(IDbContextFactory<AtriumDbContext> factory) : IProjectDirectory
{
    public Task<IReadOnlyList<ProjectOption>> ListAsync(CancellationToken cancellationToken = default) =>
        ListCoreAsync(project => project.ArchivedAt == null, cancellationToken);

    public Task<IReadOnlyList<ProjectOption>> ListArchivedAsync(CancellationToken cancellationToken = default) =>
        ListCoreAsync(project => project.ArchivedAt != null, cancellationToken);

    public async Task<ProjectOption?> GetAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        var projects = await ListCoreAsync(project => project.Id == projectId, cancellationToken);
        return projects.Count == 0 ? null : projects[0];
    }

    private async Task<IReadOnlyList<ProjectOption>> ListCoreAsync(
        Expression<Func<Project, bool>> predicate,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var projects = await db.Projects
            .AsNoTracking()
            .Where(predicate)
            .OrderBy(project => project.CreatedAt)
            .ThenBy(project => project.Id)
            .ToListAsync(cancellationToken);

        if (projects.Count == 0)
        {
            return [];
        }

        var projectIds = projects.Select(project => project.Id).ToArray();

        var taskRows = await db.TaskItems
            .AsNoTracking()
            .Where(task => projectIds.Contains(task.ProjectId))
            .Select(task => new { task.Id, task.ProjectId })
            .ToListAsync(cancellationToken);

        var agentCounts = await db.Agents
            .AsNoTracking()
            .Where(agent => projectIds.Contains(agent.ProjectId))
            .GroupBy(agent => agent.ProjectId)
            .Select(group => new { ProjectId = group.Key, Count = group.Count() })
            .ToDictionaryAsync(row => row.ProjectId, row => row.Count, cancellationToken);

        var runRows = await db.Runs
            .AsNoTracking()
            .Where(run => projectIds.Contains(run.Task.ProjectId))
            .Select(run => new
            {
                ProjectId = run.Task.ProjectId,
                run.Id,
                run.WorktreePath,
                run.BranchName,
                TaskStatus = run.Task.Status
            })
            .ToListAsync(cancellationToken);

        var runEventCounts = await db.RunEvents
            .AsNoTracking()
            .Where(runEvent => projectIds.Contains(runEvent.Run.Task.ProjectId))
            .GroupBy(runEvent => runEvent.Run.Task.ProjectId)
            .Select(group => new { ProjectId = group.Key, Count = group.Count() })
            .ToDictionaryAsync(row => row.ProjectId, row => row.Count, cancellationToken);

        var approvalCounts = await db.Approvals
            .AsNoTracking()
            .Where(approval => projectIds.Contains(approval.Run.Task.ProjectId))
            .GroupBy(approval => approval.Run.Task.ProjectId)
            .Select(group => new { ProjectId = group.Key, Count = group.Count() })
            .ToDictionaryAsync(row => row.ProjectId, row => row.Count, cancellationToken);

        var runGroups = runRows
            .GroupBy(run => run.ProjectId)
            .ToDictionary(group => group.Key, group => group.ToArray());

        return projects.Select(project =>
        {
            var runs = runGroups.GetValueOrDefault(project.Id) ?? [];
            var tasks = taskRows
                .Where(task => task.ProjectId == project.Id)
                .Select(task => task.Id)
                .ToArray();
            var branches = runs
                .Where(run => !string.IsNullOrWhiteSpace(run.BranchName))
                .GroupBy(run => run.BranchName!, StringComparer.Ordinal)
                .ToArray();

            // The delete dialog must describe the same inventory the service removes. An evidence
            // or intake folder that is already gone is not reported as a removal target.
            var evidenceRoot = ChildRoot(project.RepoPath, "evidence");
            var intakeRoot = ChildRoot(project.RepoPath, "intake");

            var counts = new ProjectArtifactCounts(
                tasks.Length,
                runs.Length,
                runEventCounts.GetValueOrDefault(project.Id),
                approvalCounts.GetValueOrDefault(project.Id),
                agentCounts.GetValueOrDefault(project.Id),
                runs.Count(run => !string.IsNullOrWhiteSpace(run.WorktreePath)),
                branches.Length,
                runs.Count(run => ChildDirectoryExists(evidenceRoot, run.Id.ToString())),
                tasks.Count(taskId => ChildDirectoryExists(intakeRoot, taskId.ToString())),
                branches.Count(branch => branch.All(run => run.TaskStatus != WorkItemStatus.Done)));

            return new ProjectOption(
                project.Id,
                project.Name,
                project.RepoPath,
                project.DefaultBranch,
                project.WorktreeRoot,
                project.BudgetUsd,
                project.ArchivedAt,
                counts);
        }).ToArray();
    }

    private static string ChildRoot(string repoPath, string child) =>
        string.IsNullOrWhiteSpace(repoPath)
            ? string.Empty
            : Path.Combine(repoPath.Trim(), ".atrium", child);

    private static bool ChildDirectoryExists(string root, string name)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return false;
        }

        try
        {
            return Directory.Exists(Path.Combine(root, name));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            // A malformed configured path cannot name a real folder, so it is not a removal target.
            return false;
        }
    }
}
