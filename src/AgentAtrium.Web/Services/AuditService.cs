using AgentAtrium.Core.Audit;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>The dialog input for starting one audit.</summary>
public sealed record AuditStartInput(
    AuditScope Scope,
    AuditMode Mode,
    AuditSeverity AutoThreshold,
    int AutoMaxTasks,
    decimal? BudgetUsd,
    string? FocusNote)
{
    public static AuditStartInput Default { get; } = new(
        AuditScope.Code,
        AuditMode.ReportOnly,
        AuditSeverity.High,
        AuditLimits.DefaultAutoMaxTasks,
        null,
        null);
}

/// <summary>Typed start result; the UI/API never receives a half-created audit.</summary>
public sealed record AuditStartResult(bool Succeeded, Guid? AuditId, string? ErrorCode, string? Error)
{
    public static AuditStartResult Started(Guid auditId) => new(true, auditId, null, null);

    public static AuditStartResult Failed(string code, string error) => new(false, null, code, error);
}

public sealed record AuditSeverityCounts(int Critical, int High, int Medium, int Low, int Info)
{
    public int Total => Critical + High + Medium + Low + Info;
}

/// <summary>One audit in the project history list.</summary>
public sealed record AuditSummaryView(
    Guid Id,
    Guid ProjectId,
    Guid AuditTaskId,
    string Title,
    AuditScope Scope,
    AuditMode Mode,
    ProjectAuditStatus Status,
    AuditSeverity AutoThreshold,
    int AutoMaxTasks,
    int FindingCount,
    AuditSeverityCounts Counts,
    string? Error,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt);

/// <summary>One finding with its remediation task link.</summary>
public sealed record AuditFindingView(
    Guid Id,
    AuditSeverity Severity,
    string Area,
    string Title,
    string Evidence,
    string Impact,
    string SuggestedFix,
    string TestGap,
    string SuggestedRole,
    int Priority,
    AuditFindingStatus Status,
    Guid? RemediationTaskId,
    string? RemediationTaskTitle,
    WorkItemStatus? RemediationTaskStatus,
    string? DismissReason);

/// <summary>The full report page read model.</summary>
public sealed record AuditReportView(
    Guid Id,
    Guid ProjectId,
    Guid AuditTaskId,
    string Title,
    AuditScope Scope,
    AuditMode Mode,
    ProjectAuditStatus Status,
    string Summary,
    string? FocusNote,
    AuditSeverity AutoThreshold,
    int AutoMaxTasks,
    int FindingCount,
    string? Error,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    WorkItemStatus AuditTaskStatus,
    TaskStopReason? AuditTaskStopReason,
    string? AuditTaskStopDetail,
    string? LatestRunSummary,
    AuditSeverityCounts Counts,
    IReadOnlyList<AuditFindingView> Findings);

/// <summary>The write result for manual finding selection.</summary>
public sealed record AuditTaskCreateView(
    bool Succeeded,
    bool Forbidden,
    bool NotFound,
    string? Error,
    AuditRemediationResult? Result);

/// <summary>The write result for dismissing findings.</summary>
public sealed record AuditDismissView(
    bool Succeeded,
    bool Forbidden,
    bool NotFound,
    string? Error,
    AuditDismissResult? Result);

/// <summary>
/// The project-scoped audit surface. It owns access checks, the Orchestrator requirement, task and
/// report creation, history/report reads and the shared remediation service calls. Agent output is
/// never accepted here: a report can only arrive through the persisted parser path.
/// </summary>
public interface IAuditService
{
    Task<AuditStartResult> StartAsync(
        Guid projectId,
        AuditStartInput input,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AuditSummaryView>> ListAsync(
        Guid projectId,
        CancellationToken cancellationToken = default);

    Task<AuditReportView?> GetAsync(
        Guid projectId,
        Guid auditId,
        CancellationToken cancellationToken = default);

    /// <summary>Resolves a foreign audit for the HTTP authorization gate; null means not found.</summary>
    Task<Guid?> FindProjectAsync(Guid auditId, CancellationToken cancellationToken = default);

    Task<AuditTaskCreateView> CreateTasksAsync(
        Guid projectId,
        Guid auditId,
        IReadOnlyCollection<Guid> findingIds,
        CancellationToken cancellationToken = default);

    Task<AuditDismissView> DismissAsync(
        Guid projectId,
        Guid auditId,
        IReadOnlyCollection<Guid> findingIds,
        string? reason,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class AuditService(
    IDbContextFactory<AtriumDbContext> factory,
    IAuditRemediationService remediation,
    TimeProvider time,
    IProjectAccess? access = null,
    SupervisorSignal? signal = null,
    SupervisorEvents? events = null) : IAuditService
{
    private const int DefaultMaxAttempts = 3;

    public async Task<AuditStartResult> StartAsync(
        Guid projectId,
        AuditStartInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        var decision = await CheckAsync(projectId, ProjectCapability.ManageProject, cancellationToken);
        if (decision is not null && !decision.Allowed)
        {
            return decision.Error == ProjectAccessError.Forbidden
                ? AuditStartResult.Failed("forbidden", "Your account cannot start an audit in this project.")
                : AuditStartResult.Failed("project_not_found", "The requested project is not available.");
        }

        if (!Enum.IsDefined(input.Scope) ||
            !Enum.IsDefined(input.Mode) ||
            !Enum.IsDefined(input.AutoThreshold))
        {
            return AuditStartResult.Failed("validation", "The audit scope, mode or threshold is invalid.");
        }

        if (input.BudgetUsd is < 0)
        {
            return AuditStartResult.Failed("validation", "The audit budget cannot be negative.");
        }

        var cleanedFocus = KnowledgeText.Clean(input.FocusNote);
        var secret = KnowledgeSecretScanner.FindFinding(cleanedFocus);
        if (secret is not null)
        {
            return AuditStartResult.Failed(
                "secret_detected",
                $"The focus note contains a possible {secret}; remove it before starting the audit.");
        }

        var focus = KnowledgeText.TakeUtf8Prefix(cleanedFocus, AuditLimits.FocusBytes);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var project = await db.Projects
            .AsNoTracking()
            .Where(row => row.Id == projectId)
            .Select(row => new { row.Id, row.Name, row.RepoPath, row.DefaultBranch, row.ArchivedAt })
            .SingleOrDefaultAsync(cancellationToken);
        if (project is null)
        {
            return AuditStartResult.Failed("project_not_found", "The requested project is not available.");
        }

        if (project.ArchivedAt is not null)
        {
            return AuditStartResult.Failed("archived", "An archived project cannot start an audit.");
        }

        var orchestrator = await db.Agents
            .AsNoTracking()
            .Where(agent => agent.ProjectId == projectId &&
                            agent.Role.Name == AuditRoleNames.Orchestrator &&
                            (agent.TemporaryUntil == null || agent.TemporaryUntil > time.GetUtcNow()) &&
                            (agent.TemporaryBoostId == null ||
                             agent.TemporaryBoost!.Status == TemporaryBoostStatus.Active))
            .OrderBy(agent => agent.DeskIndex)
            .ThenBy(agent => agent.Id)
            .Select(agent => new { agent.RoleId })
            .FirstOrDefaultAsync(cancellationToken);
        if (orchestrator is null)
        {
            return AuditStartResult.Failed(
                "orchestrator_missing",
                "This project has no Orchestrator agent. Staff the Orchestrator role before running an audit.");
        }

        var max = Math.Clamp(
            input.AutoMaxTasks,
            AuditLimits.AutoMaxTasksMin,
            AuditLimits.AutoMaxTasksMax);
        var now = time.GetUtcNow();
        var accountId = await GetAccountIdAsync(cancellationToken);
        var actor = Actor(accountId);
        var scopeLabel = ScopeLabel(input.Scope);
        var title = CapChars($"Audit: {scopeLabel} — {project.Name}", AuditLimits.TitleChars);

        string description;
        try
        {
            description = AuditPromptRenderer.Render(new AuditPromptInput
            {
                ProjectName = project.Name,
                RepositoryPath = project.RepoPath,
                DefaultBranch = project.DefaultBranch,
                Scope = input.Scope,
                FocusNote = focus,
                Dossier = AuditDossier.Empty
            });
        }
        catch (ArgumentException ex)
        {
            return AuditStartResult.Failed("validation", ex.Message);
        }

        description = KnowledgeText.TakeUtf8Prefix(description, AuditLimits.TaskDescriptionBytes);

        var task = new TaskItem
        {
            ProjectId = projectId,
            RoleId = orchestrator.RoleId,
            Kind = TaskKind.Audit,
            Title = title,
            Description = description,
            AcceptanceCriteria = AuditTaskContract.AcceptanceCriteria,
            Status = WorkItemStatus.Ready,
            Priority = 1,
            MaxAttempts = DefaultMaxAttempts,
            Attempts = 0,
            AgentAttempts = 0,
            CreatedAt = now,
            AvailableAt = now,
            BudgetUsd = input.BudgetUsd,
            CreatedByAccountId = accountId,
            OwnerAccountId = accountId
        };

        var audit = new ProjectAudit
        {
            ProjectId = projectId,
            AuditTask = task,
            Title = title,
            Scope = input.Scope,
            Mode = input.Mode,
            Status = ProjectAuditStatus.Queued,
            FocusNote = string.IsNullOrWhiteSpace(focus) ? null : focus,
            AutoThreshold = input.AutoThreshold,
            AutoMaxTasks = max,
            FindingCount = 0,
            CreatedByAccountId = accountId,
            CreatedBy = actor,
            CreatedAt = now,
            UpdatedAt = now
        };

        db.TaskItems.Add(task);
        db.ProjectAudits.Add(audit);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception)
        {
            return AuditStartResult.Failed(
                "create_failed",
                "The audit task and report could not be created: " + exception.GetBaseException().Message);
        }

        signal?.Signal();
        events?.NotifyChanged();
        return AuditStartResult.Started(audit.Id);
    }

    public async Task<IReadOnlyList<AuditSummaryView>> ListAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        var decision = await CheckAsync(projectId, ProjectCapability.Read, cancellationToken);
        if (decision is not null && !decision.Allowed)
        {
            return [];
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var audits = await db.ProjectAudits
            .AsNoTracking()
            .Where(row => row.ProjectId == projectId)
            .OrderByDescending(row => row.CreatedAt)
            .ThenByDescending(row => row.Id)
            .Select(row => new
            {
                row.Id,
                row.ProjectId,
                row.AuditTaskId,
                row.Title,
                row.Scope,
                row.Mode,
                row.Status,
                row.AutoThreshold,
                row.AutoMaxTasks,
                row.FindingCount,
                row.Error,
                row.CreatedBy,
                row.CreatedAt,
                row.StartedAt,
                row.CompletedAt
            })
            .ToListAsync(cancellationToken);

        if (audits.Count == 0)
        {
            return [];
        }

        var ids = audits.Select(row => row.Id).ToArray();
        var counts = await db.AuditFindings
            .AsNoTracking()
            .Where(row => row.ProjectId == projectId && ids.Contains(row.ProjectAuditId))
            .GroupBy(row => new { row.ProjectAuditId, row.Severity })
            .Select(group => new
            {
                group.Key.ProjectAuditId,
                group.Key.Severity,
                Count = group.Count()
            })
            .ToListAsync(cancellationToken);

        return audits.Select(row =>
        {
            var own = counts.Where(count => count.ProjectAuditId == row.Id).ToArray();
            return new AuditSummaryView(
                row.Id,
                row.ProjectId,
                row.AuditTaskId,
                row.Title,
                row.Scope,
                row.Mode,
                row.Status,
                row.AutoThreshold,
                row.AutoMaxTasks,
                row.FindingCount,
                Counts(own.Select(count => (count.Severity, count.Count))),
                row.Error,
                row.CreatedBy,
                row.CreatedAt,
                row.StartedAt,
                row.CompletedAt);
        }).ToArray();
    }

    public async Task<AuditReportView?> GetAsync(
        Guid projectId,
        Guid auditId,
        CancellationToken cancellationToken = default)
    {
        var decision = await CheckAsync(projectId, ProjectCapability.Read, cancellationToken);
        if (decision is not null && !decision.Allowed)
        {
            return null;
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var audit = await db.ProjectAudits
            .AsNoTracking()
            .Include(row => row.AuditTask)
            .Include(row => row.Findings)
                .ThenInclude(row => row.RemediationTask)
            .SingleOrDefaultAsync(
                row => row.Id == auditId && row.ProjectId == projectId,
                cancellationToken);
        if (audit is null)
        {
            return null;
        }

        var latestRun = await db.Runs
            .AsNoTracking()
            .Where(run => run.TaskId == audit.AuditTaskId)
            .OrderByDescending(run => run.Attempt)
            .ThenByDescending(run => run.StartedAt)
            .ThenByDescending(run => run.Id)
            .Select(run => new { run.Id, run.Summary })
            .FirstOrDefaultAsync(cancellationToken);

        // The raw run summary is agent output, so the collapsed report surface gets the same
        // redaction and byte bound as the structured fields. It is never promoted to knowledge.
        var rawSummary = latestRun?.Summary is { } summary
            ? KnowledgeText.TakeUtf8Prefix(KnowledgeSecretScanner.Redact(summary), 32 * 1024)
            : null;

        var findings = audit.Findings
            .OrderBy(row => row.ReportOrder)
            .ThenBy(row => row.Id)
            .Select(row => new AuditFindingView(
                row.Id,
                row.Severity,
                row.Area,
                row.Title,
                row.Evidence,
                row.Impact,
                row.SuggestedFix,
                row.TestGap,
                row.SuggestedRole,
                row.Priority,
                row.Status,
                row.RemediationTaskId,
                row.RemediationTask?.Title,
                row.RemediationTask?.Status,
                row.DismissReason))
            .ToArray();

        return new AuditReportView(
            audit.Id,
            audit.ProjectId,
            audit.AuditTaskId,
            audit.Title,
            audit.Scope,
            audit.Mode,
            audit.Status,
            audit.Summary,
            audit.FocusNote,
            audit.AutoThreshold,
            audit.AutoMaxTasks,
            audit.FindingCount,
            audit.Error,
            audit.CreatedBy,
            audit.CreatedAt,
            audit.StartedAt,
            audit.CompletedAt,
            audit.AuditTask.Status,
            audit.AuditTask.StopReason,
            audit.AuditTask.StopDetail,
            rawSummary,
            Counts(findings.Select(row => (row.Severity, 1))),
            findings);
    }

    public async Task<Guid?> FindProjectAsync(
        Guid auditId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.ProjectAudits
            .AsNoTracking()
            .Where(row => row.Id == auditId)
            .Select(row => (Guid?)row.ProjectId)
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<AuditTaskCreateView> CreateTasksAsync(
        Guid projectId,
        Guid auditId,
        IReadOnlyCollection<Guid> findingIds,
        CancellationToken cancellationToken = default)
    {
        var decision = await CheckAsync(projectId, ProjectCapability.ManageProject, cancellationToken);
        if (decision is not null && !decision.Allowed)
        {
            return new AuditTaskCreateView(
                false,
                decision.Error == ProjectAccessError.Forbidden,
                decision.Error is ProjectAccessError.ProjectNotFound or ProjectAccessError.NotMember,
                "Your account cannot create remediation tasks in this project.",
                null);
        }

        var result = await remediation.CreateTasksAsync(
            projectId,
            auditId,
            findingIds,
            Actor(await GetAccountIdAsync(cancellationToken)),
            cancellationToken);
        if (result.NotFound)
        {
            return new AuditTaskCreateView(
                false,
                false,
                true,
                result.Error ?? "The audit report does not exist in this project.",
                result);
        }

        events?.NotifyChanged();
        return new AuditTaskCreateView(result.Succeeded, false, false, result.Error, result);
    }

    public async Task<AuditDismissView> DismissAsync(
        Guid projectId,
        Guid auditId,
        IReadOnlyCollection<Guid> findingIds,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        var decision = await CheckAsync(projectId, ProjectCapability.ManageProject, cancellationToken);
        if (decision is not null && !decision.Allowed)
        {
            return new AuditDismissView(
                false,
                decision.Error == ProjectAccessError.Forbidden,
                decision.Error is ProjectAccessError.ProjectNotFound or ProjectAccessError.NotMember,
                "Your account cannot dismiss findings in this project.",
                null);
        }

        var result = await remediation.DismissAsync(
            projectId,
            auditId,
            findingIds,
            reason,
            Actor(await GetAccountIdAsync(cancellationToken)),
            cancellationToken);
        if (result.NotFound)
        {
            return new AuditDismissView(
                false,
                false,
                true,
                result.Error ?? "The audit report does not exist in this project.",
                result);
        }

        events?.NotifyChanged();
        return new AuditDismissView(result.Succeeded, false, false, result.Error, result);
    }

    private async Task<ProjectAccessDecision?> CheckAsync(
        Guid projectId,
        ProjectCapability capability,
        CancellationToken cancellationToken)
    {
        return access is null
            ? null
            : await access.CheckAsync(projectId, capability, cancellationToken);
    }

    private async Task<Guid?> GetAccountIdAsync(CancellationToken cancellationToken) =>
        access is null ? null : await access.GetAccountIdAsync(cancellationToken);

    private static string Actor(Guid? accountId) =>
        accountId is { } id ? $"account:{id:N}" : "system";

    private static AuditSeverityCounts Counts(IEnumerable<(AuditSeverity Severity, int Count)> values)
    {
        var rows = values.ToArray();
        return new AuditSeverityCounts(
            rows.Where(row => row.Severity == AuditSeverity.Critical).Sum(row => row.Count),
            rows.Where(row => row.Severity == AuditSeverity.High).Sum(row => row.Count),
            rows.Where(row => row.Severity == AuditSeverity.Medium).Sum(row => row.Count),
            rows.Where(row => row.Severity == AuditSeverity.Low).Sum(row => row.Count),
            rows.Where(row => row.Severity == AuditSeverity.Info).Sum(row => row.Count));
    }

    private static string ScopeLabel(AuditScope scope) => scope switch
    {
        AuditScope.Code => "Code",
        AuditScope.Docs => "Docs",
        _ => "All"
    };

    private static string CapChars(string value, int maxChars) =>
        value.Length <= maxChars ? value : value[..maxChars];
}
