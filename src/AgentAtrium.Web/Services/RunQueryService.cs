using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Web.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Web.Services;

/// <summary>
/// Read-only projections of persisted runs for the history pages. Every method uses a
/// no-tracking context and never writes. Missing task or agent rows render as
/// <see cref="RunDisplay.Missing"/> instead of inventing data.
/// </summary>
public sealed record RunListQuery(
    Guid? ProjectId = null,
    Guid? TaskId = null,
    Guid? AgentId = null,
    string? Status = null,
    DateTimeOffset? Since = null,
    int Limit = ReadPaging.DefaultLimit,
    int Offset = 0);

public sealed class RunQueryService(
    IDbContextFactory<AtriumDbContext> factory,
    IReviewEvidenceStore? evidence = null,
    IProjectAccess? access = null,
    ILogger<RunQueryService>? logger = null) : IRunQueryService
{
    public async Task<IReadOnlyList<RunListItem>> ListAsync(
        Guid? projectId,
        CancellationToken cancellationToken = default)
    {
        if (projectId is { } selected &&
            !await access.AllowsAsync(selected, ProjectCapability.Read, cancellationToken))
        {
            return [];
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var query = db.Runs.AsNoTracking();
        var visibleProjectIds = await access.VisibleProjectIdsOrAllAsync(cancellationToken);
        if (visibleProjectIds is { Count: 0 })
        {
            return [];
        }

        if (visibleProjectIds is not null)
        {
            query = query.Where(run => visibleProjectIds.Contains(run.Task.ProjectId));
        }

        if (projectId is { } selectedProject)
        {
            query = query.Where(run => run.Task.ProjectId == selectedProject);
        }

        return await ProjectAsync(
            db,
            query.OrderByDescending(run => run.StartedAt).ThenByDescending(run => run.Id),
            cancellationToken);
    }

    /// <summary>
    /// The filtered, paged run list used by the MCP surface. It reuses the same projection as the
    /// history page so status, agent, task and approval evidence cannot drift between the two.
    /// </summary>
    public async Task<PageResult<RunListItem>> ListPageAsync(
        RunListQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var (limit, offset) = ReadPaging.Normalize(query.Limit, query.Offset);
        var status = ParseStatus(query.Status);

        if (query.ProjectId is { } selected &&
            !await access.AllowsAsync(selected, ProjectCapability.Read, cancellationToken))
        {
            return new PageResult<RunListItem>([], 0, limit, offset);
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var runs = db.Runs.AsNoTracking();
        var visibleProjectIds = await access.VisibleProjectIdsOrAllAsync(cancellationToken);
        if (visibleProjectIds is { Count: 0 })
        {
            return new PageResult<RunListItem>([], 0, limit, offset);
        }

        if (visibleProjectIds is not null)
        {
            runs = runs.Where(run => visibleProjectIds.Contains(run.Task.ProjectId));
        }

        if (query.ProjectId is { } projectId)
        {
            runs = runs.Where(run => run.Task.ProjectId == projectId);
        }

        if (query.TaskId is { } taskId)
        {
            runs = runs.Where(run => run.TaskId == taskId);
        }

        if (query.AgentId is { } agentId)
        {
            runs = runs.Where(run => run.AgentInstanceId == agentId);
        }

        if (status is { } selectedStatus)
        {
            runs = runs.Where(run => run.Status == selectedStatus);
        }

        if (query.Since is { } since)
        {
            runs = runs.Where(run => run.StartedAt >= since);
        }

        var total = await runs.CountAsync(cancellationToken);

        var ids = await runs
            .OrderByDescending(run => run.StartedAt)
            .ThenByDescending(run => run.Id)
            .Skip(offset)
            .Take(limit)
            .Select(run => run.Id)
            .ToListAsync(cancellationToken);

        if (ids.Count == 0)
        {
            return new PageResult<RunListItem>([], total, limit, offset);
        }

        var projected = await ProjectAsync(
            db,
            db.Runs.AsNoTracking().Where(run => ids.Contains(run.Id)),
            cancellationToken);

        var byId = projected.ToDictionary(run => run.Id);
        var items = ids
            .Where(byId.ContainsKey)
            .Select(id => byId[id])
            .ToArray();

        return new PageResult<RunListItem>(items, total, limit, offset);
    }

    /// <summary>
    /// Reads one run's event timeline with an optional event-type filter. An unknown run is a typed
    /// read error; an existing run with no events returns an empty page.
    /// </summary>
    public async Task<PageResult<RunEventLine>> ListEventsAsync(
        Guid runId,
        string? type,
        int limit,
        int offset,
        CancellationToken cancellationToken = default)
    {
        var (normalizedLimit, normalizedOffset) = ReadPaging.Normalize(limit, offset);

        if (!await access.AllowsRunAsync(runId, ProjectCapability.Read, cancellationToken))
        {
            throw new AtriumReadException($"Run '{runId}' was not found.");
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        if (!await db.Runs.AsNoTracking().AnyAsync(run => run.Id == runId, cancellationToken))
        {
            throw new AtriumReadException($"Run '{runId}' was not found.");
        }

        var events = db.RunEvents.AsNoTracking().Where(runEvent => runEvent.RunId == runId);
        if (!string.IsNullOrWhiteSpace(type))
        {
            var eventType = type.Trim();
            events = events.Where(runEvent => runEvent.Type == eventType);
        }

        var total = await events.CountAsync(cancellationToken);

        var items = await events
            .OrderBy(runEvent => runEvent.CreatedAt)
            .ThenBy(runEvent => runEvent.Id)
            .Skip(normalizedOffset)
            .Take(normalizedLimit)
            .Select(runEvent => new RunEventLine(
                runEvent.Id,
                runEvent.Type,
                runEvent.PayloadJson,
                runEvent.CreatedAt))
            .ToListAsync(cancellationToken);

        return new PageResult<RunEventLine>(
            items,
            total,
            normalizedLimit,
            normalizedOffset);
    }

    private static async Task<IReadOnlyList<RunListItem>> ProjectAsync(
        AtriumDbContext db,
        IQueryable<Run> query,
        CancellationToken cancellationToken)
    {
        var runs = await query
            .Select(run => new
            {
                run.Id,
                run.TaskId,
                run.AgentInstanceId,
                run.Attempt,
                run.Status,
                run.StartedAt,
                run.EndedAt,
                run.CostUsd,
                run.ReviewCostUsd,
                run.Tokens,
                run.FailureReason,
                run.CommitSha,
                run.BranchName,
                run.VerifyExitCode
            })
            .ToListAsync(cancellationToken);

        if (runs.Count == 0)
        {
            return [];
        }

        var taskIds = runs.Select(run => run.TaskId).Distinct().ToList();
        var tasks = await db.TaskItems
            .AsNoTracking()
            .Where(task => taskIds.Contains(task.Id))
            .Select(task => new
            {
                task.Id,
                task.Title,
                task.ProjectId,
                ProjectName = task.Project.Name
            })
            .ToListAsync(cancellationToken);

        var agentIds = runs.Select(run => run.AgentInstanceId).Distinct().ToList();
        var agents = await db.Agents
            .AsNoTracking()
            .Where(agent => agentIds.Contains(agent.Id))
            .Select(agent => new
            {
                agent.Id,
                agent.DisplayName,
                agent.Initials,
                agent.Color
            })
            .ToListAsync(cancellationToken);

        var taskById = tasks.ToDictionary(task => task.Id);
        var agentById = agents.ToDictionary(agent => agent.Id);

        var runIds = runs.Select(run => run.Id).ToList();
        var approvals = await db.Approvals
            .AsNoTracking()
            .Where(approval => runIds.Contains(approval.RunId) &&
                               (approval.Kind == ReviewSchema.ReviewKind ||
                                approval.Kind == ReviewSchema.DecisionKind))
            .OrderBy(approval => approval.CreatedAt)
            .ThenBy(approval => approval.Id)
            .Select(approval => new
            {
                approval.Id,
                approval.RunId,
                approval.Kind,
                approval.PayloadJson,
                approval.CreatedAt
            })
            .ToListAsync(cancellationToken);

        var reviewByRun = new Dictionary<Guid, ReviewEvidence>();
        var decisionByRun = new Dictionary<Guid, ReviewDecisionEvidence>();
        foreach (var approval in approvals)
        {
            if (approval.Kind == ReviewSchema.ReviewKind &&
                ReviewEvidence.FromPayload(approval.Id, approval.PayloadJson, approval.CreatedAt) is { } review)
            {
                reviewByRun[approval.RunId] = review;
            }
            else if (approval.Kind == ReviewSchema.DecisionKind &&
                     ReviewDecisionEvidence.FromPayload(approval.Id, approval.PayloadJson, approval.CreatedAt) is { } decision)
            {
                decisionByRun[approval.RunId] = decision;
            }
        }

        return runs.Select(run =>
        {
            taskById.TryGetValue(run.TaskId, out var task);
            agentById.TryGetValue(run.AgentInstanceId, out var agent);
            reviewByRun.TryGetValue(run.Id, out var review);
            decisionByRun.TryGetValue(run.Id, out var decision);

            return new RunListItem(
                run.Id,
                RunDisplay.Text(task?.Title),
                RunDisplay.Text(agent?.DisplayName),
                RunDisplay.Text(agent?.Initials),
                string.IsNullOrWhiteSpace(agent?.Color) ? "#334155" : agent.Color,
                run.Attempt,
                run.Status,
                run.StartedAt,
                run.EndedAt,
                run.EndedAt is { } ended ? ended - run.StartedAt : null,
                run.CostUsd + run.ReviewCostUsd,
                run.FailureReason,
                review,
                decision,
                run.TaskId,
                task?.ProjectId ?? Guid.Empty,
                run.AgentInstanceId,
                task?.ProjectName,
                run.Tokens,
                run.CommitSha,
                run.BranchName,
                run.VerifyExitCode);
        }).ToArray();
    }

    private static AgentAtrium.Core.Domain.RunStatus? ParseStatus(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (Enum.TryParse<AgentAtrium.Core.Domain.RunStatus>(
                value.Trim(),
                ignoreCase: true,
                out var status) &&
            Enum.IsDefined(status))
        {
            return status;
        }

        throw new AtriumReadException(
            $"Unknown run status '{value}'. Valid values: {string.Join(", ", Enum.GetNames<AgentAtrium.Core.Domain.RunStatus>())}.");
    }

    /// <summary>
    /// Resolves the project filter header for <c>/runs?project=</c>. It queries <c>Projects</c>
    /// directly so an archived project still resolves; an unknown id returns null.
    /// </summary>
    public async Task<RunHistoryProject?> GetProjectAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        if (!await access.AllowsAsync(projectId, ProjectCapability.Read, cancellationToken))
        {
            return null;
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        return await db.Projects
            .AsNoTracking()
            .Where(project => project.Id == projectId)
            .Select(project => new RunHistoryProject(project.Id, project.Name, project.ArchivedAt))
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<RunDetail?> GetAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        if (!await access.AllowsRunAsync(runId, ProjectCapability.Read, cancellationToken))
        {
            return null;
        }

        var canReview = access is null ||
            (await access.CheckRunAsync(runId, ProjectCapability.ReviewDecision, cancellationToken)).Allowed;

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var run = await db.Runs
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == runId, cancellationToken);

        if (run is null)
        {
            return null;
        }

        var task = await db.TaskItems
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == run.TaskId, cancellationToken);

        var project = task is null
            ? null
            : await db.Projects
                .AsNoTracking()
                .Where(candidate => candidate.Id == task.ProjectId)
                .Select(candidate => new { candidate.Name, candidate.DefaultBranch, candidate.RepoPath })
                .FirstOrDefaultAsync(cancellationToken);

        var projectName = project?.Name;
        var projectDefaultBranch = project?.DefaultBranch;

        var latestRunId = await db.Runs
            .AsNoTracking()
            .Where(candidate => candidate.TaskId == run.TaskId)
            .OrderByDescending(candidate => candidate.Attempt)
            .ThenByDescending(candidate => candidate.StartedAt)
            .ThenByDescending(candidate => candidate.Id)
            .Select(candidate => candidate.Id)
            .FirstOrDefaultAsync(cancellationToken);

        var agent = await db.Agents
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == run.AgentInstanceId, cancellationToken);

        var workerName = run.WorkerId is { } workerId
            ? await db.Workers
                .AsNoTracking()
                .Where(worker => worker.Id == workerId)
                .Select(worker => worker.Name)
                .FirstOrDefaultAsync(cancellationToken)
            : null;

        var events = await db.RunEvents
            .AsNoTracking()
            .Where(runEvent => runEvent.RunId == runId)
            .OrderBy(runEvent => runEvent.CreatedAt)
            .ThenBy(runEvent => runEvent.Id)
            .Select(runEvent => new RunEventLine(
                runEvent.Id,
                runEvent.Type,
                runEvent.PayloadJson,
                runEvent.CreatedAt))
            .ToListAsync(cancellationToken);

        var approvals = await db.Approvals
            .AsNoTracking()
            .Where(approval => approval.RunId == runId &&
                               (approval.Kind == ReviewSchema.ReviewKind ||
                                approval.Kind == ReviewSchema.DecisionKind))
            .OrderBy(approval => approval.CreatedAt)
            .ThenBy(approval => approval.Id)
            .ToListAsync(cancellationToken);

        var review = approvals
            .Where(approval => approval.Kind == ReviewSchema.ReviewKind)
            .Select(ReviewEvidence.FromApproval)
            .LastOrDefault(evidence => evidence is not null);

        var decision = approvals
            .Where(approval => approval.Kind == ReviewSchema.DecisionKind)
            .Select(ReviewDecisionEvidence.FromApproval)
            .LastOrDefault(evidence => evidence is not null);

        IReadOnlyList<ReviewScreenshot> screenshots = [];
        if (evidence is not null)
        {
            try
            {
                screenshots = await evidence.ListAsync(runId, cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A broken evidence folder must not hide the run. The gallery is optional.
                screenshots = [];
            }
        }

        IReadOnlyList<KnowledgeCitationView> knowledgeCitations = [];
        var knowledgeCitationsFailed = false;
        try
        {
            var citationRows = await db.KnowledgeCitations
                .AsNoTracking()
                .Where(citation => citation.RunId == runId)
                .OrderBy(citation => citation.CreatedAt)
                .ThenBy(citation => citation.Id)
                .Select(citation => new CitationRow(
                    citation.DocumentId,
                    citation.EntryId,
                    citation.Scope,
                    citation.Title,
                    citation.Excerpt,
                    citation.Marker,
                    citation.EntryVersion,
                    citation.SourceTaskId,
                    citation.SourceRunId,
                    citation.CreatedAt))
                .ToListAsync(cancellationToken);

            var projectId = task?.ProjectId ?? Guid.Empty;
            var entryIds = citationRows
                .Select(row => row.EntryId ?? row.DocumentId)
                .Distinct()
                .ToArray();
            var entriesById = new Dictionary<Guid, CitationEntryRow>();
            if (entryIds.Length > 0 && projectId != Guid.Empty)
            {
                var entryRows = await db.KnowledgeEntries
                    .AsNoTracking()
                    .Where(entry => entry.ProjectId == projectId && entryIds.Contains(entry.Id))
                    .Select(entry => new CitationEntryRow(
                        entry.Id,
                        entry.Status,
                        entry.ReviewAfter,
                        entry.SupersededById,
                        entry.SupersededBy != null ? entry.SupersededBy.Title : null,
                        entry.SourceTaskId,
                        entry.SourceRunId,
                        entry.Version,
                        entry.UpdatedAt))
                    .ToListAsync(cancellationToken);
                foreach (var entry in entryRows)
                {
                    entriesById[entry.Id] = entry;
                }

                var successorIds = entryRows
                    .Where(entry => entry.SupersededById is not null)
                    .Select(entry => entry.SupersededById!.Value)
                    .Where(id => !entriesById.ContainsKey(id))
                    .Distinct()
                    .ToArray();
                if (successorIds.Length > 0)
                {
                    var successorRows = await db.KnowledgeEntries
                        .AsNoTracking()
                        .Where(entry => entry.ProjectId == projectId && successorIds.Contains(entry.Id))
                        .Select(entry => new CitationEntryRow(
                            entry.Id,
                            entry.Status,
                            entry.ReviewAfter,
                            entry.SupersededById,
                            entry.SupersededBy != null ? entry.SupersededBy.Title : null,
                            entry.SourceTaskId,
                            entry.SourceRunId,
                            entry.Version,
                            entry.UpdatedAt))
                        .ToListAsync(cancellationToken);
                    foreach (var successor in successorRows)
                    {
                        entriesById[successor.Id] = successor;
                    }
                }
            }

            var documentIds = citationRows
                .Select(row => row.DocumentId)
                .Distinct()
                .ToArray();
            var documentsById = new Dictionary<Guid, CitationDocumentRow>();
            if (documentIds.Length > 0 && projectId != Guid.Empty)
            {
                var documentRows = await db.KnowledgeDocuments
                    .AsNoTracking()
                    .Where(document => document.ProjectId == projectId && documentIds.Contains(document.Id))
                    .Select(document => new CitationDocumentRow(
                        document.Id,
                        document.Status,
                        document.ReviewAfter,
                        document.SupersededByDocumentId,
                        document.SupersededBy != null ? document.SupersededBy.Title : null,
                        document.UpdatedAt))
                    .ToListAsync(cancellationToken);
                foreach (var document in documentRows)
                {
                    documentsById[document.Id] = document;
                }
            }

            var resolved = new List<KnowledgeCitationView>(citationRows.Count);
            for (var index = 0; index < citationRows.Count; index++)
            {
                var row = citationRows[index];
                CitationEntryRow? entry = null;
                if (row.EntryId is { } explicitEntryId)
                {
                    entriesById.TryGetValue(explicitEntryId, out entry);
                }
                else if (entriesById.TryGetValue(row.DocumentId, out var matchedEntry))
                {
                    entry = matchedEntry;
                }

                documentsById.TryGetValue(row.DocumentId, out var document);
                if (entry is not null)
                {
                    document = null;
                }

                var status = entry?.Status ?? document?.Status;
                var reviewAfter = entry?.ReviewAfter ?? document?.ReviewAfter;
                var supersededById = entry?.SupersededById ?? document?.SupersededByDocumentId;
                var supersededByTitle = entry?.SupersededByTitle ?? document?.SupersededByTitle;
                var sourceTaskId = row.SourceTaskId ?? entry?.SourceTaskId;
                var sourceRunId = row.SourceRunId ?? entry?.SourceRunId;
                var changed = entry is not null
                    ? (row.EntryVersion > 0 ? row.EntryVersion : 1) < entry.Version
                    : document is not null && document.UpdatedAt > row.CreatedAt;
                Guid? supersededByEntryId = entry?.SupersededById is { } successorId &&
                                            entriesById.ContainsKey(successorId)
                    ? successorId
                    : null;
                var entryId = entry?.Id ?? row.DocumentId;
                var version = row.EntryVersion > 0
                    ? row.EntryVersion
                    : entry?.Version ?? 1;
                var marker = string.IsNullOrWhiteSpace(row.Marker)
                    ? "K" + (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : row.Marker;

                resolved.Add(new KnowledgeCitationView(
                    entryId,
                    row.Scope,
                    row.Title,
                    row.Excerpt,
                    row.CreatedAt,
                    status,
                    reviewAfter,
                    supersededById,
                    sourceTaskId,
                    sourceRunId,
                    changed,
                    supersededByTitle,
                    marker,
                    version,
                    entry is not null,
                    supersededByEntryId));
            }

            knowledgeCitations = resolved;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Citations are evidence, not a prerequisite: a failed read must not hide the run.
            logger?.LogWarning(
                exception,
                "Knowledge citations for run {RunId} could not be read.",
                runId);
            knowledgeCitationsFailed = true;
        }

        return new RunDetail(
            run.Id,
            RunDisplay.Text(task?.Title),
            RunDisplay.Text(task?.Description),
            RunDisplay.Text(task?.AcceptanceCriteria),
            RunDisplay.Text(projectName),
            RunDisplay.Text(agent?.DisplayName),
            RunDisplay.Text(agent?.Initials),
            string.IsNullOrWhiteSpace(agent?.Color) ? "#334155" : agent.Color,
            run.Attempt,
            run.Status,
            run.OpenCodeSessionId,
            run.PromptText,
            run.Summary,
            run.DiffStat,
            run.CommitSha,
            run.WorktreePath,
            run.BranchName,
            run.VerifyCommand,
            run.VerifyExitCode,
            run.VerifyStdout,
            run.VerifyStderr,
            run.VerifyDurationMs,
            run.FailureReason,
            run.Feedback,
            run.StartedAt,
            run.EndedAt,
            run.EndedAt is { } ended ? ended - run.StartedAt : null,
            run.CostUsd + run.ReviewCostUsd,
            run.Tokens,
            events,
            task?.Status,
            projectDefaultBranch,
            review,
            decision,
            latestRunId == run.Id,
            screenshots,
            workerName,
            run.TaskId,
            run.AgentInstanceId,
            task?.ProjectId ?? Guid.Empty,
            task?.AutonomySessionId,
            canReview,
            knowledgeCitations,
            run.KnowledgeCitationsRecorded,
            knowledgeCitationsFailed);
    }

    private sealed record CitationRow(
        Guid DocumentId,
        Guid? EntryId,
        KnowledgeScope Scope,
        string Title,
        string Excerpt,
        string Marker,
        int EntryVersion,
        Guid? SourceTaskId,
        Guid? SourceRunId,
        DateTimeOffset CreatedAt);

    private sealed record CitationEntryRow(
        Guid Id,
        KnowledgeStatus Status,
        DateTimeOffset? ReviewAfter,
        Guid? SupersededById,
        string? SupersededByTitle,
        Guid? SourceTaskId,
        Guid? SourceRunId,
        int Version,
        DateTimeOffset UpdatedAt);

    private sealed record CitationDocumentRow(
        Guid Id,
        KnowledgeStatus Status,
        DateTimeOffset? ReviewAfter,
        Guid? SupersededByDocumentId,
        string? SupersededByTitle,
        DateTimeOffset UpdatedAt);
}
