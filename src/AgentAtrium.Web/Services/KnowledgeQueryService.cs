using System.Globalization;
using System.Text;
using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Web.Localization;
using AgentAtrium.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>
/// Server-side reads for the knowledge pages. Filtering, search, sorting and paging all happen
/// here, never in the browser, so a filtered view, its result count and its page count describe the
/// whole persisted set. Every query starts from the project id.
/// </summary>
public sealed class KnowledgeQueryService(
    IDbContextFactory<AtriumDbContext> factory,
    TimeProvider time)
{
    public const int PageSize = 20;

    public async Task<KnowledgeProject?> GetProjectAsync(
        Guid? projectId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var query = db.Projects.AsNoTracking();
        var project = projectId is { } id
            ? await query.SingleOrDefaultAsync(row => row.Id == id, cancellationToken)
            : await query
                .Where(row => row.ArchivedAt == null)
                .OrderBy(row => row.CreatedAt)
                .ThenBy(row => row.Id)
                .FirstOrDefaultAsync(cancellationToken);
        return project is null
            ? null
            : new KnowledgeProject(project.Id, project.Name, project.ArchivedAt is not null);
    }

    public async Task<int> GetPendingCountAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.KnowledgeEntries
            .AsNoTracking()
            .CountAsync(
                row => row.ProjectId == projectId && row.Status == KnowledgeStatus.Proposed,
                cancellationToken);
    }

    public async Task<IReadOnlyList<KnowledgeRoleOption>> GetRolesAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var roles = await db.Roles
            .AsNoTracking()
            .OrderBy(role => role.Name)
            .Select(role => new { role.Id, role.Name })
            .ToListAsync(cancellationToken);
        var agents = await db.Agents
            .AsNoTracking()
            .Where(agent => agent.ProjectId == projectId)
            .GroupBy(agent => agent.RoleId)
            .Select(group => new { RoleId = group.Key, Count = group.Count() })
            .ToDictionaryAsync(row => row.RoleId, row => row.Count, cancellationToken);
        var knowledge = await db.KnowledgeEntries
            .AsNoTracking()
            .Where(entry => entry.ProjectId == projectId && entry.RoleId != null)
            .GroupBy(entry => new { entry.RoleId, entry.Status })
            .Select(group => new { group.Key.RoleId, group.Key.Status, Count = group.Count() })
            .ToListAsync(cancellationToken);

        return roles.Select(role => new KnowledgeRoleOption(
                role.Id,
                role.Name,
                UiText.Roles.Display(role.Name),
                agents.GetValueOrDefault(role.Id),
                knowledge
                    .Where(row => row.RoleId == role.Id && row.Status == KnowledgeStatus.Active)
                    .Sum(row => row.Count),
                knowledge
                    .Where(row => row.RoleId == role.Id && row.Status == KnowledgeStatus.Proposed)
                    .Sum(row => row.Count)))
            .ToArray();
    }

    public async Task<KnowledgeRoleOption?> GetRoleAsync(
        Guid projectId,
        Guid roleId,
        CancellationToken cancellationToken = default) =>
        (await GetRolesAsync(projectId, cancellationToken))
        .FirstOrDefault(role => role.Id == roleId);

    public async Task<KnowledgeListResult> ListEntriesAsync(
        Guid projectId,
        KnowledgeQuery query,
        KnowledgeScope? fixedScope = null,
        Guid? fixedRoleId = null,
        CancellationToken cancellationToken = default)
    {
        query = query.Normalize(inbox: false);
        var now = time.GetUtcNow();

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var scoped = ScopeEntries(db, projectId, query, fixedScope, fixedRoleId);
        var stats = await ReadStatsAsync(db, projectId, fixedRoleId, cancellationToken);

        var entries = await ApplyEntryStatus(scoped, query.Status, now)
            .Include(entry => entry.Role)
            .ToListAsync(cancellationToken);
        var maps = await LoadLookupsAsync(db, projectId, entries, cancellationToken);

        var filtered = entries
            .Where(entry => MatchesSearch(entry, maps, query.Search))
            .ToList();
        filtered = SortEntries(filtered, query.Sort, now);
        var total = filtered.Count;
        var pageCount = Math.Max(1, (int)Math.Ceiling(total / (double)PageSize));
        var page = Math.Clamp(query.Page, 1, pageCount);
        var items = filtered
            .Skip((page - 1) * PageSize)
            .Take(PageSize)
            .Select(entry => Map(entry, maps, now))
            .ToArray();

        return new KnowledgeListResult(items, total, page, pageCount, stats);
    }

    public async Task<KnowledgeInboxResult> ListProposalsAsync(
        Guid projectId,
        KnowledgeQuery query,
        CancellationToken cancellationToken = default)
    {
        query = query.Normalize(inbox: true);
        var now = time.GetUtcNow();

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var scoped = db.KnowledgeEntries
            .AsNoTracking()
            .Where(entry => entry.ProjectId == projectId);
        if (query.Scope == "project")
        {
            scoped = scoped.Where(entry => entry.Scope == KnowledgeScope.Project);
        }
        else if (query.Scope == "role")
        {
            scoped = scoped.Where(entry => entry.Scope == KnowledgeScope.Role);
            if (query.RoleId is { } roleId)
            {
                scoped = scoped.Where(entry => entry.RoleId == roleId);
            }
        }

        var stats = await ReadInboxStatsAsync(db, projectId, cancellationToken);
        var proposals = await ApplyProposalStatus(scoped, query.Status)
            .Include(entry => entry.Role)
            .ToListAsync(cancellationToken);
        var maps = await LoadLookupsAsync(db, projectId, proposals, cancellationToken);
        var activeTargets = await ReadActiveIdsAsync(db, proposals, cancellationToken);

        var filtered = proposals
            .Where(entry => MatchesSearch(entry, maps, query.Search))
            .ToList();
        filtered = SortProposals(filtered, query.Sort, now);
        var total = filtered.Count;
        var pageCount = Math.Max(1, (int)Math.Ceiling(total / (double)PageSize));
        var page = Math.Clamp(query.Page, 1, pageCount);
        var items = filtered
            .Skip((page - 1) * PageSize)
            .Take(PageSize)
            .Select(entry => Map(entry, maps, now, activeTargets))
            .ToArray();

        return new KnowledgeInboxResult(items, total, page, pageCount, stats);
    }

    public async Task<KnowledgeEntryDetail?> GetEntryDetailAsync(
        Guid projectId,
        Guid entryId,
        int? version,
        CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var entry = await db.KnowledgeEntries
            .AsNoTracking()
            .Include(row => row.Role)
            .Include(row => row.Versions)
            .Include(row => row.Audits)
            .SingleOrDefaultAsync(
                row => row.ProjectId == projectId && row.Id == entryId,
                cancellationToken);
        if (entry is null)
        {
            return null;
        }

        var maps = await LoadLookupsAsync(db, projectId, [entry], cancellationToken);
        var versions = entry.Versions
            .OrderByDescending(row => row.Version)
            .Select(row => new KnowledgeVersionView(
                row.Version,
                row.Kind.ToString(),
                row.Title,
                row.Body,
                row.Tags,
                row.Author,
                row.CreatedAt))
            .ToArray();

        KnowledgeVersionView? selected = null;
        int? selectedNumber = null;
        if (version is { } requested)
        {
            selected = versions.FirstOrDefault(row => row.Version == requested);
            selectedNumber = selected?.Version;
        }
        else if (versions.Length > 0)
        {
            selected = versions[0];
            selectedNumber = selected.Version;
        }

        var related = await db.KnowledgeEntries
            .AsNoTracking()
            .Include(row => row.Role)
            .Include(row => row.Audits)
            .Where(row => row.ProjectId == projectId &&
                          (row.RevisionOfEntryId == entryId ||
                           row.Id == entry.RevisionOfEntryId ||
                           row.Id == entry.SupersededById))
            .ToListAsync(cancellationToken);
        var relatedMaps = await LoadLookupsAsync(db, projectId, related, cancellationToken);

        var proposals = related
            .Where(row => row.RevisionOfEntryId == entryId)
            .OrderByDescending(row => row.CreatedAt)
            .ThenByDescending(row => row.Id)
            .Select(row => new KnowledgeProposalView(
                row.Id,
                row.Title,
                row.Status,
                row.Status == KnowledgeStatus.Archived && row.ApprovedAt is null,
                false,
                row.Author,
                row.CreatedAt,
                row.ApprovedAt ?? (row.Status == KnowledgeStatus.Proposed ? null : row.UpdatedAt),
                row.ApprovedAt is null && row.Status == KnowledgeStatus.Archived
                    ? row.Audits.FirstOrDefault(audit => audit.Action == KnowledgeAuditAction.Rejected)?.Detail
                    : null,
                row.Status == KnowledgeStatus.Active ? row.Id : null))
            .ToArray();

        var lastReview = entry.Audits
            .Where(audit => audit.Action == KnowledgeAuditAction.ReviewConfirmed)
            .OrderByDescending(audit => audit.CreatedAt)
            .ThenByDescending(audit => audit.Id)
            .FirstOrDefault();

        var successor = entry.SupersededById is { } successorId
            ? related.FirstOrDefault(row => row.Id == successorId)
            : null;
        var predecessor = entry.RevisionOfEntryId is { } predecessorId
            ? related.FirstOrDefault(row => row.Id == predecessorId)
            : null;

        var entryView = Map(entry, maps, now);
        if (entryView.IsProposal &&
            entry.RevisionOfEntryId is not null &&
            (predecessor is null || predecessor.Status != KnowledgeStatus.Active))
        {
            entryView = entryView with { IsStale = true };
        }

        return new KnowledgeEntryDetail(
            entryView,
            selected,
            selectedNumber,
            versions,
            proposals,
            entry.Audits
                .OrderByDescending(audit => audit.CreatedAt)
                .ThenByDescending(audit => audit.Id)
                .Select(audit => new KnowledgeAuditView(
                    audit.Action.ToString(),
                    audit.Actor,
                    audit.Detail,
                    audit.RelatedEntryId,
                    audit.CreatedAt))
                .ToArray(),
            successor is null ? null : Map(successor, relatedMaps, now),
            predecessor is null ? null : Map(predecessor, relatedMaps, now),
            lastReview?.CreatedAt,
            lastReview?.Actor);
    }

    public async Task<IReadOnlyList<KnowledgeSuccessorOption>> GetSuccessorsAsync(
        Guid projectId,
        Guid entryId,
        KnowledgeScope scope,
        Guid? roleId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.KnowledgeEntries
            .AsNoTracking()
            .Where(entry => entry.ProjectId == projectId &&
                            entry.Id != entryId &&
                            entry.Status == KnowledgeStatus.Active &&
                            entry.Scope == scope &&
                            (scope != KnowledgeScope.Role || entry.RoleId == roleId))
            .OrderByDescending(entry => entry.UpdatedAt)
            .Select(entry => new KnowledgeSuccessorOption(entry.Id, entry.Title, entry.Version))
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<KnowledgeTaskOption>> GetTasksAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.TaskItems
            .AsNoTracking()
            .Where(task => task.ProjectId == projectId)
            .OrderByDescending(task => task.CreatedAt)
            .Select(task => new KnowledgeTaskOption(
                task.Id,
                task.Title,
                task.Status.ToString(),
                task.Priority))
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<KnowledgeRunOption>> GetRunsAsync(
        Guid projectId,
        Guid taskId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var runs = await db.Runs
            .AsNoTracking()
            .Where(run => run.TaskId == taskId && run.Task.ProjectId == projectId)
            .OrderByDescending(run => run.StartedAt)
            .Select(run => new { run.Id, run.Attempt, run.Status, run.StartedAt })
            .ToListAsync(cancellationToken);
        return runs
            .Select(run => new KnowledgeRunOption(
                run.Id,
                taskId,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "#{0} · {1} · {2:yyyy-MM-dd HH:mm} UTC",
                    run.Attempt,
                    run.Status,
                    run.StartedAt)))
            .ToArray();
    }

    public async Task<KnowledgeTaskKnowledge> GetTaskKnowledgeAsync(
        Guid projectId,
        Guid taskId,
        int limit = 3,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var entries = await db.KnowledgeEntries
            .AsNoTracking()
            .Where(entry => entry.ProjectId == projectId &&
                            entry.SourceTaskId == taskId &&
                            entry.Status == KnowledgeStatus.Active)
            .OrderByDescending(entry => entry.Pinned)
            .ThenByDescending(entry => entry.UpdatedAt)
            .Select(entry => new { entry.Id, entry.Title })
            .ToListAsync(cancellationToken);
        return new KnowledgeTaskKnowledge(
            entries.Count,
            entries.Take(limit).Select(entry => new KnowledgeTaskEntry(entry.Id, entry.Title)).ToArray());
    }

    private static IQueryable<KnowledgeEntry> ScopeEntries(
        AtriumDbContext db,
        Guid projectId,
        KnowledgeQuery query,
        KnowledgeScope? fixedScope,
        Guid? fixedRoleId)
    {
        var scoped = db.KnowledgeEntries
            .AsNoTracking()
            .Where(entry => entry.ProjectId == projectId);

        if (fixedScope is { } scope)
        {
            scoped = scoped.Where(entry => entry.Scope == scope);
            if (fixedRoleId is { } roleId)
            {
                scoped = scoped.Where(entry => entry.RoleId == roleId);
            }

            return scoped;
        }

        scoped = query.Scope switch
        {
            "project" => scoped.Where(entry => entry.Scope == KnowledgeScope.Project),
            "role" => scoped.Where(entry => entry.Scope == KnowledgeScope.Role),
            _ => scoped
        };

        if (query.RoleId is { } filterRole && query.Scope != "project")
        {
            scoped = scoped.Where(entry => entry.RoleId == filterRole);
        }

        return scoped;
    }

    private static IQueryable<KnowledgeEntry> ApplyEntryStatus(
        IQueryable<KnowledgeEntry> query,
        string status,
        DateTimeOffset now) =>
        status switch
        {
            "all" => query.Where(entry =>
                entry.Status != KnowledgeStatus.Proposed &&
                !(entry.Status == KnowledgeStatus.Archived && entry.ApprovedAt == null)),
            "review-due" => query.Where(entry =>
                entry.Status == KnowledgeStatus.Active &&
                entry.ReviewAfter != null &&
                entry.ReviewAfter <= now),
            "archived" => query.Where(entry =>
                entry.Status == KnowledgeStatus.Archived && entry.ApprovedAt != null),
            "superseded" => query.Where(entry => entry.Status == KnowledgeStatus.Superseded),
            _ => query.Where(entry => entry.Status == KnowledgeStatus.Active)
        };

    private static IQueryable<KnowledgeEntry> ApplyProposalStatus(
        IQueryable<KnowledgeEntry> query,
        string status) =>
        status switch
        {
            "all" => query.Where(entry =>
                entry.Status == KnowledgeStatus.Proposed ||
                (entry.Status == KnowledgeStatus.Archived && entry.ApprovedAt == null) ||
                (entry.Status == KnowledgeStatus.Active && entry.RevisionOfEntryId != null)),
            "approved" => query.Where(entry =>
                entry.Status == KnowledgeStatus.Active && entry.RevisionOfEntryId != null),
            "rejected" => query.Where(entry =>
                entry.Status == KnowledgeStatus.Archived && entry.ApprovedAt == null),
            "withdrawn" => query.Where(entry => false),
            _ => query.Where(entry => entry.Status == KnowledgeStatus.Proposed)
        };

    private async Task<KnowledgeStats> ReadStatsAsync(
        AtriumDbContext db,
        Guid projectId,
        Guid? roleId,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var entries = db.KnowledgeEntries
            .AsNoTracking()
            .Where(entry => entry.ProjectId == projectId);
        if (roleId is { } filterRole)
        {
            entries = entries.Where(entry => entry.RoleId == filterRole);
        }

        var approved = await entries.CountAsync(
            entry => entry.Status == KnowledgeStatus.Active,
            cancellationToken);
        var due = await entries.CountAsync(
            entry => entry.Status == KnowledgeStatus.Active &&
                     entry.ReviewAfter != null &&
                     entry.ReviewAfter <= now,
            cancellationToken);
        var pinned = await entries.CountAsync(
            entry => entry.Status == KnowledgeStatus.Active && entry.Pinned,
            cancellationToken);
        var pending = await entries.CountAsync(
            entry => entry.Status == KnowledgeStatus.Proposed,
            cancellationToken);
        return new KnowledgeStats(approved, due, pinned, pending);
    }

    private async Task<KnowledgeInboxStats> ReadInboxStatsAsync(
        AtriumDbContext db,
        Guid projectId,
        CancellationToken cancellationToken)
    {
        var proposals = db.KnowledgeEntries
            .AsNoTracking()
            .Where(entry => entry.ProjectId == projectId && entry.Status == KnowledgeStatus.Proposed);
        var pending = await proposals.CountAsync(cancellationToken);
        var newEntries = await proposals.CountAsync(
            entry => entry.RevisionOfEntryId == null,
            cancellationToken);
        var edits = await proposals.CountAsync(
            entry => entry.RevisionOfEntryId != null,
            cancellationToken);
        var stale = await proposals.CountAsync(
            entry => entry.RevisionOfEntryId != null &&
                     !db.KnowledgeEntries.Any(target =>
                         target.Id == entry.RevisionOfEntryId &&
                         target.Status == KnowledgeStatus.Active),
            cancellationToken);
        return new KnowledgeInboxStats(pending, newEntries, edits, stale);
    }

    private static async Task<LookupMaps> LoadLookupsAsync(
        AtriumDbContext db,
        Guid projectId,
        IReadOnlyCollection<KnowledgeEntry> entries,
        CancellationToken cancellationToken)
    {
        var roleIds = entries
            .Where(entry => entry.RoleId is not null)
            .Select(entry => entry.RoleId!.Value)
            .Distinct()
            .ToArray();
        var taskIds = entries
            .Where(entry => entry.SourceTaskId is not null)
            .Select(entry => entry.SourceTaskId!.Value)
            .Distinct()
            .ToArray();
        var relatedIds = entries
            .Where(entry => entry.SupersededById is not null || entry.RevisionOfEntryId is not null)
            .SelectMany(entry => new[] { entry.SupersededById, entry.RevisionOfEntryId })
            .Where(id => id is not null)
            .Select(id => id!.Value)
            .Distinct()
            .ToArray();

        var roleNames = roleIds.Length == 0
            ? new Dictionary<Guid, string>()
            : await db.Roles
                .AsNoTracking()
                .Where(role => roleIds.Contains(role.Id))
                .ToDictionaryAsync(role => role.Id, role => role.Name, cancellationToken);
        var taskTitles = taskIds.Length == 0
            ? new Dictionary<Guid, string>()
            : await db.TaskItems
                .AsNoTracking()
                .Where(task => taskIds.Contains(task.Id) && task.ProjectId == projectId)
                .ToDictionaryAsync(task => task.Id, task => task.Title, cancellationToken);
        var relatedTitles = relatedIds.Length == 0
            ? new Dictionary<Guid, string>()
            : await db.KnowledgeEntries
                .AsNoTracking()
                .Where(entry => relatedIds.Contains(entry.Id) && entry.ProjectId == projectId)
                .ToDictionaryAsync(entry => entry.Id, entry => entry.Title, cancellationToken);

        return new LookupMaps(roleNames, taskTitles, relatedTitles);
    }

    private static async Task<HashSet<Guid>> ReadActiveIdsAsync(
        AtriumDbContext db,
        IReadOnlyCollection<KnowledgeEntry> proposals,
        CancellationToken cancellationToken)
    {
        var ids = proposals
            .Where(entry => entry.RevisionOfEntryId is not null)
            .Select(entry => entry.RevisionOfEntryId!.Value)
            .Distinct()
            .ToArray();
        if (ids.Length == 0)
        {
            return [];
        }

        return (await db.KnowledgeEntries
                .AsNoTracking()
                .Where(entry => ids.Contains(entry.Id) && entry.Status == KnowledgeStatus.Active)
                .Select(entry => entry.Id)
                .ToListAsync(cancellationToken))
            .ToHashSet();
    }

    private static bool MatchesSearch(
        KnowledgeEntry entry,
        LookupMaps maps,
        string? search)
    {
        if (string.IsNullOrWhiteSpace(search))
        {
            return true;
        }

        var haystack = Normalize(string.Join(
            ' ',
            entry.Title,
            entry.Body,
            string.Join(' ', entry.Tags),
            entry.Author,
            entry.RoleId is { } roleId ? maps.RoleNames.GetValueOrDefault(roleId) : null,
            entry.SourceTaskId is { } taskId ? maps.TaskTitles.GetValueOrDefault(taskId) : null,
            entry.SourceRunId?.ToString("N")));
        return search
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .All(term => haystack.Contains(Normalize(term), StringComparison.Ordinal));
    }

    private static List<KnowledgeEntry> SortEntries(
        List<KnowledgeEntry> entries,
        string sort,
        DateTimeOffset now) =>
        sort switch
        {
            "review-due" => entries
                .OrderByDescending(entry => IsDue(entry, now))
                .ThenByDescending(entry => entry.Pinned)
                .ThenByDescending(entry => entry.UpdatedAt)
                .ThenBy(entry => entry.Id)
                .ToList(),
            "updated" => entries
                .OrderByDescending(entry => entry.UpdatedAt)
                .ThenBy(entry => entry.Id)
                .ToList(),
            "title" => entries
                .OrderBy(entry => entry.Title, StringComparer.OrdinalIgnoreCase)
                .ThenBy(entry => entry.Id)
                .ToList(),
            _ => entries
                .OrderByDescending(entry => entry.Pinned)
                .ThenByDescending(entry => IsDue(entry, now))
                .ThenByDescending(entry => entry.UpdatedAt)
                .ThenBy(entry => entry.Id)
                .ToList()
        };

    private static List<KnowledgeEntry> SortProposals(
        List<KnowledgeEntry> proposals,
        string sort,
        DateTimeOffset now) =>
        sort switch
        {
            "newest" => proposals
                .OrderByDescending(entry => entry.CreatedAt)
                .ThenBy(entry => entry.Id)
                .ToList(),
            "review-due" => proposals
                .OrderByDescending(entry => entry.ReviewAfter is { } due && due <= now)
                .ThenBy(entry => entry.CreatedAt)
                .ThenBy(entry => entry.Id)
                .ToList(),
            _ => proposals
                .OrderBy(entry => entry.CreatedAt)
                .ThenBy(entry => entry.Id)
                .ToList()
        };

    private static bool IsDue(KnowledgeEntry entry, DateTimeOffset now) =>
        entry.Status == KnowledgeStatus.Active &&
        entry.ReviewAfter is { } due &&
        due <= now;

    private static KnowledgeEntryView Map(
        KnowledgeEntry entry,
        LookupMaps maps,
        DateTimeOffset now,
        HashSet<Guid>? activeTargets = null)
    {
        var excerpt = KnowledgeMarkdown.ToPlainText(entry.Body);
        if (excerpt.Length > 160)
        {
            excerpt = excerpt[..160].TrimEnd() + "…";
        }

        var isStale = IsDue(entry, now) ||
                      (entry.Status == KnowledgeStatus.Proposed &&
                       entry.RevisionOfEntryId is not null &&
                       activeTargets is not null &&
                       !activeTargets.Contains(entry.RevisionOfEntryId.Value));

        return new KnowledgeEntryView(
            entry.Id,
            entry.ProjectId,
            entry.Scope,
            entry.RoleId,
            entry.RoleId is { } roleId ? maps.RoleNames.GetValueOrDefault(roleId) : null,
            entry.Title,
            entry.Body,
            excerpt,
            entry.Status,
            entry.Status == KnowledgeStatus.Archived && entry.ApprovedAt is null,
            isStale,
            entry.Pinned,
            entry.Tags,
            entry.SourceKind,
            entry.SourceTaskId,
            entry.SourceTaskId is { } taskId ? maps.TaskTitles.GetValueOrDefault(taskId) : null,
            entry.SourceRunId,
            entry.Version,
            entry.CreatedAt,
            entry.UpdatedAt,
            entry.ReviewAfter,
            entry.Author,
            entry.ApprovedBy,
            entry.ApprovedAt,
            entry.SupersededById,
            entry.SupersededById is { } successorId
                ? maps.RelatedTitles.GetValueOrDefault(successorId)
                : null,
            entry.RevisionOfEntryId,
            entry.RevisionOfEntryId is { } revisionId
                ? maps.RelatedTitles.GetValueOrDefault(revisionId)
                : null);
    }

    private static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var decomposed = value.ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var character in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
            {
                builder.Append(character);
            }
        }

        return builder.ToString().Normalize(NormalizationForm.FormC);
    }

    private sealed record LookupMaps(
        IReadOnlyDictionary<Guid, string> RoleNames,
        IReadOnlyDictionary<Guid, string> TaskTitles,
        IReadOnlyDictionary<Guid, string> RelatedTitles);
}
