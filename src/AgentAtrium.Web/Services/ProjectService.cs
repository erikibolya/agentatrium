using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Web.Localization;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>Editable fields for creating a project; the page binds this object directly.</summary>
public sealed class ProjectCreateInput
{
    public string Name { get; set; } = string.Empty;
    public string RepoPath { get; set; } = string.Empty;
    public string DefaultBranch { get; set; } = "dev";
    public string? VerifyCommand { get; set; }
    public string? SetupCommand { get; set; }
    public Guid? DefaultWorkerId { get; set; }
    public ReviewMode ReviewMode { get; set; } = ReviewMode.Human;
    public decimal BudgetUsd { get; set; } = 25m;
}

/// <summary>The persisted result of a project create request.</summary>
public sealed record ProjectCreateResult(bool Succeeded, Guid? ProjectId, string? Error)
{
    public static ProjectCreateResult Created(Guid projectId) => new(true, projectId, null);
    public static ProjectCreateResult Failed(string error) => new(false, null, error);
}

/// <summary>
/// Creates a project and its first agent roster. The roster is mapped from the global role
/// library so a new project can run work immediately; roles and per-agent models stay editable
/// in Settings.
/// </summary>
public interface IProjectService
{
    Task<ProjectCreateResult> CreateAsync(
        ProjectCreateInput input,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class ProjectService(
    IDbContextFactory<AtriumDbContext> factory,
    TimeProvider time,
    IProjectAccess? access = null) : IProjectService
{
    private static readonly (string Role, string Name, string Initials, string Color)[] Roster =
    [
        ("Orchestrator", "Aria", "AR", "#38bdf8"),
        ("Programmer", "Milo", "MI", "#a3e635"),
        ("Designer", "Nova", "NO", "#f472b6"),
        ("Reviewer", "Iris", "IR", "#fbbf24"),
        ("QA", "Lina", "LI", "#34d399")
    ];

    public async Task<ProjectCreateResult> CreateAsync(
        ProjectCreateInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (!await access.IsAdminOrSystemAsync(cancellationToken))
        {
            return ProjectCreateResult.Failed(UiText.Messages.AdminOnly);
        }

        var name = input.Name.Trim();
        var repoPath = input.RepoPath.Trim();
        var branch = string.IsNullOrWhiteSpace(input.DefaultBranch) ? "dev" : input.DefaultBranch.Trim();

        if (name.Length is 0 or > 120)
        {
            return ProjectCreateResult.Failed(string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Messages.ProjectNameInvalid, 120));
        }

        if (repoPath.Length is 0 or > 1024)
        {
            return ProjectCreateResult.Failed(string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Messages.RepositoryPathInvalid, 1024));
        }

        if (branch.Length > 200 || branch.Contains(' ', StringComparison.Ordinal))
        {
            return ProjectCreateResult.Failed(UiText.Projects.DefaultBranchNotSingle);
        }

        if (input.BudgetUsd < 0)
        {
            return ProjectCreateResult.Failed(UiText.Messages.ValidationBudget);
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        if (await db.Projects.AsNoTracking().AnyAsync(
                project => project.Name.ToLower() == name.ToLower(),
                cancellationToken))
        {
            return ProjectCreateResult.Failed(string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Messages.ProjectNameTaken, name));
        }

        if (input.DefaultWorkerId is { } workerId &&
            !await db.Workers.AsNoTracking().AnyAsync(
                worker => worker.Id == workerId && worker.RevokedAt == null,
                cancellationToken))
        {
            return ProjectCreateResult.Failed(UiText.Projects.WorkerRevoked);
        }

        // A new project is staffed only from the shared role library. A team role belongs to one
        // team of one project, so seeding from every role would let a new project borrow another
        // project's team role and duplicate its role id across projects.
        var roles = await db.Roles
            .AsNoTracking()
            .Where(role => role.TeamId == null)
            .ToListAsync(cancellationToken);
        if (roles.Count == 0)
        {
            return ProjectCreateResult.Failed(UiText.Projects.RoleLibraryEmpty);
        }

        var reviewer = roles.FirstOrDefault(role =>
            string.Equals(role.Name, "Reviewer", StringComparison.OrdinalIgnoreCase));
        if (reviewer is null)
        {
            return ProjectCreateResult.Failed(UiText.Projects.ReviewerRoleMissingNoName);
        }

        var createdAt = time.GetUtcNow();
        var project = new Project
        {
            Name = name,
            RepoPath = repoPath,
            DefaultBranch = branch,
            SetupCommand = EmptyToNull(input.SetupCommand),
            VerifyCommand = EmptyToNull(input.VerifyCommand),
            DefaultWorkerId = input.DefaultWorkerId,
            ReviewMode = input.ReviewMode,
            ReviewerRoleName = reviewer.Name,
            BudgetUsd = input.BudgetUsd,
            CreatedAt = createdAt
        };

        // The default team exists before any agent: every agent belongs to one team of its project,
        // and the teams settings write path requires a project to own at least one team.
        var team = new Team
        {
            Project = project,
            Name = Team.DefaultName,
            Slug = Team.DefaultSlug,
            Color = Team.DefaultColor,
            IsDefault = true,
            CreatedAt = createdAt,
            UpdatedAt = createdAt
        };

        var rosterRoles = ResolveRoster(roles);
        for (var index = 0; index < rosterRoles.Count; index++)
        {
            var (role, displayName, initials, color) = rosterRoles[index];
            project.Agents.Add(new AgentInstance
            {
                Project = project,
                Team = team,
                RoleId = role.Id,
                DisplayName = displayName,
                Initials = initials,
                Color = color,
                DeskIndex = index,
                State = AgentState.Idle
            });
        }

        db.Projects.Add(project);
        db.Teams.Add(team);

        var creatorId = access is null ? null : await access.GetAccountIdAsync(cancellationToken);
        if (creatorId is { } accountId)
        {
            project.OwnerAccountId = accountId;
            db.ProjectMemberships.Add(new ProjectMembership
            {
                ProjectId = project.Id,
                AccountId = accountId,
                CanReview = true,
                CreatedAt = time.GetUtcNow(),
                UpdatedAt = time.GetUtcNow(),
                CreatedByAccountId = accountId,
                UpdatedByAccountId = accountId
            });
        }

        await db.SaveChangesAsync(cancellationToken);

        return ProjectCreateResult.Created(project.Id);
    }

    private static List<(Role Role, string Name, string Initials, string Color)> ResolveRoster(
        IReadOnlyList<Role> roles)
    {
        var result = new List<(Role, string, string, string)>(Roster.Length);
        var used = new HashSet<Guid>();

        foreach (var entry in Roster)
        {
            var role = roles.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, entry.Role, StringComparison.OrdinalIgnoreCase));
            if (role is null || !used.Add(role.Id))
            {
                continue;
            }

            result.Add((role, entry.Name, entry.Initials, entry.Color));
        }

        // A custom role library still gets one agent per role, with a deterministic name.
        foreach (var role in roles.Where(role => used.Add(role.Id)))
        {
            var initials = new string(role.Name
                .Where(char.IsLetter)
                .Take(2)
                .Select(char.ToUpperInvariant)
                .ToArray());
            result.Add((role, role.Name, initials.Length == 0 ? "AG" : initials, "#94a3b8"));
        }

        return result;
    }

    private static string? EmptyToNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
