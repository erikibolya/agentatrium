using System.ComponentModel;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Core.Metrics;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace AgentAtrium.Web.Mcp;

/// <summary>
/// The complete, closed MCP tool catalog. Every method is read-only except the single deliberate
/// <c>knowledge.propose</c> exception, which can only create a Proposed entry and can never
/// activate, approve or reject knowledge. The supervisor remains the only writer of task, run and
/// project state.
/// </summary>
[McpServerToolType]
public sealed class AtriumMcpTools(
    IDashboardService dashboard,
    RunQueryService runs,
    TaskQueryService tasks,
    QueueQueryService queue,
    AgentQueryService agents,
    IProjectDirectory projects,
    LoopQueryService loops,
    IMetricsService metrics,
    TimeProvider time,
    SupervisorState supervisor,
    IKnowledgeCurationService knowledge)
{
    [McpServerTool(
        Name = "atrium_list_projects",
        Title = "List projects",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Lists persisted Atrium projects. Archived projects are hidden by default. Read-only.")]
    public async Task<PageResult<ProjectRead>> ListProjects(
        [Description("Include archived read-only projects.")] bool includeArchived = false,
        [Description("Page size, 1-200. Default 50.")] int limit = ReadPaging.DefaultLimit,
        [Description("Zero-based row offset.")] int offset = 0,
        CancellationToken cancellationToken = default)
    {
        var (normalizedLimit, normalizedOffset) = ReadPaging.Normalize(limit, offset);
        var rows = await projects.ListAllAsync(includeArchived, cancellationToken);
        var items = rows
            .Skip(normalizedOffset)
            .Take(normalizedLimit)
            .Select(project => project.ToRead())
            .ToArray();

        return new PageResult<ProjectRead>(items, rows.Count, normalizedLimit, normalizedOffset);
    }

    [McpServerTool(
        Name = "atrium_get_project",
        Title = "Get project",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Reads one project by id, including its budget, review mode and archive state. Read-only.")]
    public async Task<ProjectRead> GetProject(
        [Description("Project id (GUID).")] Guid projectId,
        CancellationToken cancellationToken = default)
    {
        var project = await projects.GetBasicAsync(projectId, cancellationToken)
            ?? throw new McpException($"Project '{projectId}' was not found.");
        return project.ToRead();
    }

    [McpServerTool(
        Name = "atrium_list_tasks",
        Title = "List tasks",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Lists persisted tasks with project, status, priority, role, parent and search filters. Read-only.")]
    public async Task<PageResult<TaskSummaryRead>> ListTasks(
        [Description("Optional project id (GUID).")] Guid? projectId = null,
        [Description("Optional status: Backlog, Ready, Running, Review, Blocked, Done, Cancelled.")] string? status = null,
        [Description("Optional priority 1-5.")] int? priority = null,
        [Description("Optional role name.")] string? role = null,
        [Description("Optional parent task id; returns direct children.")] Guid? parentTaskId = null,
        [Description("Case-insensitive AND search over title, description, acceptance criteria, role and parent goal.")] string? search = null,
        [Description("When false, Done and Cancelled tasks are omitted. Default true.")] bool includeDone = true,
        [Description("Page size, 1-200. Default 50.")] int limit = ReadPaging.DefaultLimit,
        [Description("Zero-based row offset.")] int offset = 0,
        CancellationToken cancellationToken = default) =>
        await ReadAsync(() => tasks.ListAsync(
            new TaskListQuery(
                projectId,
                status,
                priority,
                role,
                parentTaskId,
                search,
                includeDone,
                limit,
                offset),
            cancellationToken));

    [McpServerTool(
        Name = "atrium_get_task",
        Title = "Get task",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Reads one task with acceptance criteria, dependency edges, work scope and recent runs. Read-only.")]
    public async Task<TaskDetailRead> GetTask(
        [Description("Task id (GUID).")] Guid taskId,
        CancellationToken cancellationToken = default) =>
        await ReadAsync(() => tasks.GetAsync(taskId, cancellationToken));

    [McpServerTool(
        Name = "atrium_get_board",
        Title = "Get board snapshot",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Returns the persisted board snapshot: active tasks, done tasks, goals, agents and loop. Read-only.")]
    public async Task<BoardRead> GetBoard(
        [Description("Optional project id. Omit for the default active project.")] Guid? projectId = null,
        CancellationToken cancellationToken = default)
    {
        var snapshot = await dashboard.GetSnapshotAsync(projectId, cancellationToken);
        if (snapshot is null)
        {
            if (projectId is { } selected)
            {
                throw new McpException($"Project '{selected}' was not found.");
            }

            return new BoardRead(
                null,
                null,
                null,
                false,
                [],
                [],
                [],
                [],
                null,
                supervisor.Snapshot().ToRead());
        }

        if (snapshot.ProjectId is not { } boardProjectId)
        {
            return new BoardRead(
                null,
                snapshot.ProjectName,
                snapshot.Branch,
                snapshot.OpenCode.IsOnline,
                snapshot.Agents.Select(agent => agent.ToBoardAgent()).ToArray(),
                [],
                [],
                [],
                null,
                snapshot.Supervisor.ToRead());
        }

        var loop = await ReadAsync(() => loops.GetAsync(boardProjectId, cancellationToken));
        var active = TaskSearch.ActiveTasks(snapshot.Tasks)
            .Select(task => task.ToBoardTask())
            .ToArray();
        var done = snapshot.Tasks
            .Where(task => task.Status is AgentAtrium.Core.Domain.WorkItemStatus.Done
                or AgentAtrium.Core.Domain.WorkItemStatus.Cancelled)
            .Select(task => task.ToBoardTask())
            .ToArray();
        var goals = snapshot.Tasks
            .Where(task => task.ParentTaskId is null && task.ChildTaskCount > 0)
            .Select(task => task.ToBoardTask())
            .ToArray();

        return new BoardRead(
            snapshot.ProjectId,
            snapshot.ProjectName,
            snapshot.Branch,
            snapshot.OpenCode.IsOnline,
            snapshot.Agents.Select(agent => agent.ToBoardAgent()).ToArray(),
            active,
            done,
            goals,
            loop,
            snapshot.Supervisor.ToRead());
    }

    [McpServerTool(
        Name = "atrium_get_queue",
        Title = "Get queue status",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Returns ready/claimable, archived-project, backoff, dependency-wait, scope-wait, blocked, review and active tasks with counts. Read-only.")]
    public async Task<QueueStatusRead> GetQueue(
        [Description("Project id (GUID).")] Guid projectId,
        [Description("Maximum rows per category, 1-200. Default 100.")] int limit = 100,
        CancellationToken cancellationToken = default) =>
        await ReadAsync(() => queue.GetAsync(projectId, limit, cancellationToken));

    [McpServerTool(
        Name = "atrium_list_runs",
        Title = "List runs",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Lists persisted runs with project, task, agent, status, start and since filters. Read-only.")]
    public async Task<PageResult<RunSummaryRead>> ListRuns(
        [Description("Optional project id (GUID).")] Guid? projectId = null,
        [Description("Optional task id (GUID).")] Guid? taskId = null,
        [Description("Optional agent id (GUID).")] Guid? agentId = null,
        [Description("Optional run status: Starting, Running, WaitingForApproval, Succeeded, Failed, TimedOut, Cancelled.")] string? status = null,
        [Description("Only runs started at or after this ISO-8601 instant.")] DateTimeOffset? since = null,
        [Description("Page size, 1-200. Default 50.")] int limit = ReadPaging.DefaultLimit,
        [Description("Zero-based row offset.")] int offset = 0,
        CancellationToken cancellationToken = default)
    {
        var page = await ReadAsync(() => runs.ListPageAsync(
            new RunListQuery(projectId, taskId, agentId, status, since, limit, offset),
            cancellationToken));
        return new PageResult<RunSummaryRead>(
            page.Items.Select(run => run.ToSummary()).ToArray(),
            page.Total,
            page.Limit,
            page.Offset);
    }

    [McpServerTool(
        Name = "atrium_get_run",
        Title = "Get run",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Reads one run with bounded events, review and decision evidence. No prompts, provider session ids or raw verify streams. Read-only.")]
    public async Task<RunDetailRead> GetRun(
        [Description("Run id (GUID).")] Guid runId,
        CancellationToken cancellationToken = default)
    {
        var run = await runs.GetAsync(runId, cancellationToken)
            ?? throw new McpException($"Run '{runId}' was not found.");
        return run.ToRead();
    }

    [McpServerTool(
        Name = "atrium_list_run_events",
        Title = "List run events",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Lists one run's persisted event timeline with an optional event-type filter. Payloads are scrubbed and bounded. Read-only.")]
    public async Task<PageResult<RunEventRead>> ListRunEvents(
        [Description("Run id (GUID).")] Guid runId,
        [Description("Optional exact event type such as run.started or verify.completed.")] string? type = null,
        [Description("Page size, 1-200. Default 100.")] int limit = 100,
        [Description("Zero-based row offset.")] int offset = 0,
        CancellationToken cancellationToken = default)
    {
        var page = await ReadAsync(() => runs.ListEventsAsync(runId, type, limit, offset, cancellationToken));
        return new PageResult<RunEventRead>(
            page.Items.Select(runEvent => new RunEventRead(
                runEvent.Id,
                runId,
                runEvent.Type,
                runEvent.CreatedAt,
                McpRedaction.Json(runEvent.PayloadJson))).ToArray(),
            page.Total,
            page.Limit,
            page.Offset);
    }

    [McpServerTool(
        Name = "atrium_list_agents",
        Title = "List agents",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Lists the persisted agent roster with state and current task. Tokens and provider credentials are never exposed. Read-only.")]
    public async Task<PageResult<AgentRead>> ListAgents(
        [Description("Optional project id (GUID).")] Guid? projectId = null,
        [Description("Optional state: Offline, Idle, Thinking, Working, WaitingForApproval, Error, Done.")] string? state = null,
        [Description("Optional case-insensitive search over display name, role and current task.")] string? search = null,
        [Description("Page size, 1-200. Default 50.")] int limit = ReadPaging.DefaultLimit,
        [Description("Zero-based row offset.")] int offset = 0,
        CancellationToken cancellationToken = default) =>
        await ReadAsync(() => agents.ListAsync(
            new AgentListQuery(projectId, state, search, limit, offset),
            cancellationToken));

    [McpServerTool(
        Name = "atrium_get_agent",
        Title = "Get agent",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Reads one agent's persisted roster state and current task. Read-only.")]
    public async Task<AgentRead> GetAgent(
        [Description("Agent id (GUID).")] Guid agentId,
        CancellationToken cancellationToken = default) =>
        await ReadAsync(() => agents.GetAsync(agentId, cancellationToken));

    [McpServerTool(
        Name = "atrium_get_loop",
        Title = "Get loop status",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Reads the durable project loop row, stop reason, deadline, this project's roster capacity and the process-wide supervisor pool. Never creates a loop row. Read-only.")]
    public async Task<LoopRead> GetLoop(
        [Description("Project id (GUID).")] Guid projectId,
        CancellationToken cancellationToken = default) =>
        await ReadAsync(() => loops.GetAsync(projectId, cancellationToken));

    [McpServerTool(
        Name = "atrium_list_task_transitions",
        Title = "List task transitions",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Lists persisted task transition events (transitioned, retried, delegated, reassigned, review.pending), newest first. Read-only.")]
    public async Task<PageResult<TaskTransitionRead>> ListTaskTransitions(
        [Description("Optional project id (GUID).")] Guid? projectId = null,
        [Description("Only transitions at or after this ISO-8601 instant.")] DateTimeOffset? since = null,
        [Description("Page size, 1-200. Default 50.")] int limit = ReadPaging.DefaultLimit,
        [Description("Zero-based row offset.")] int offset = 0,
        CancellationToken cancellationToken = default) =>
        await ReadAsync(() => tasks.ListTransitionsAsync(projectId, since, limit, offset, cancellationToken));

    [McpServerTool(
        Name = "atrium_get_metrics",
        Title = "Get metrics",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Returns throughput, task/run durations, queue waits, per-role utilization and the evidence-based hiring projection for a window. The read model is the metrics dashboard's own, so every number matches /metrics. Read-only.")]
    public async Task<MetricsDashboard> GetMetrics(
        [Description("Optional project id (GUID). Omit for the default active project.")] Guid? projectId = null,
        [Description("Optional role id (GUID); scopes the dashboard to one role, like the page filter.")] Guid? roleId = null,
        [Description("Window length in local days, 1-365. Default 7.")] int windowDays = 7,
        [Description("Optional IANA/Windows timezone id for the day boundaries. Default UTC.")] string? timeZoneId = null,
        CancellationToken cancellationToken = default)
    {
        if (windowDays is < 1 or > 365)
        {
            throw new McpException("windowDays must be between 1 and 365.");
        }

        var query = BuildMetricsQuery(projectId, roleId, windowDays, timeZoneId, time.GetUtcNow());
        var dashboard = await metrics.GetAsync(query, cancellationToken);
        if (dashboard is null)
        {
            throw new McpException(projectId is { } selected
                ? $"Project '{selected}' was not found."
                : "No project exists, so there are no metrics to read.");
        }

        return dashboard;
    }

    /// <summary>
    /// Lists active project knowledge. Proposed, rejected, archived and superseded rows are not
    /// returned: the read surface never exposes an unapproved entry.
    /// </summary>
    [McpServerTool(
        Name = "knowledge.list",
        Title = "List active knowledge",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Lists active project- or role-scoped knowledge entries. Proposed entries are never returned. Read-only.")]
    public async Task<PageResult<KnowledgeEntryRead>> ListKnowledge(
        [Description("Project id (GUID).")] Guid projectId,
        [Description("Optional scope: Project or Role.")] string? scope = null,
        [Description("Optional role id (GUID) for role-scoped entries.")] Guid? roleId = null,
        [Description("Page size, 1-200. Default 50.")] int limit = ReadPaging.DefaultLimit,
        [Description("Zero-based row offset.")] int offset = 0,
        CancellationToken cancellationToken = default)
    {
        await RequireProjectAsync(projectId, cancellationToken);
        var parsedScope = ParseKnowledgeScope(scope);
        var (normalizedLimit, normalizedOffset) = ReadPaging.Normalize(limit, offset);
        var rows = await ReadAsync(() => knowledge.ListActiveAsync(
            projectId,
            parsedScope,
            roleId,
            cancellationToken));
        return ToKnowledgePage(rows, normalizedLimit, normalizedOffset);
    }

    /// <summary>Searches active project knowledge; proposed entries are excluded by the service.</summary>
    [McpServerTool(
        Name = "knowledge.search",
        Title = "Search active knowledge",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Searches active project- or role-scoped knowledge. Proposed entries are never returned. Read-only.")]
    public async Task<PageResult<KnowledgeEntryRead>> SearchKnowledge(
        [Description("Project id (GUID).")] Guid projectId,
        [Description("Search text.")] string? query = null,
        [Description("Optional scope: Project or Role.")] string? scope = null,
        [Description("Optional role id (GUID) for role-scoped entries.")] Guid? roleId = null,
        [Description("Page size, 1-200. Default 50.")] int limit = ReadPaging.DefaultLimit,
        [Description("Zero-based row offset.")] int offset = 0,
        CancellationToken cancellationToken = default)
    {
        await RequireProjectAsync(projectId, cancellationToken);
        var parsedScope = ParseKnowledgeScope(scope);
        var (normalizedLimit, normalizedOffset) = ReadPaging.Normalize(limit, offset);
        var rows = await ReadAsync(() => knowledge.SearchAsync(
            new KnowledgeSearchRequest
            {
                ProjectId = projectId,
                Query = query,
                Scope = parsedScope,
                RoleId = roleId,
                Limit = 200
            },
            cancellationToken));
        return ToKnowledgePage(rows, normalizedLimit, normalizedOffset);
    }

    /// <summary>Reads one active entry. A proposed entry is reported as not found.</summary>
    [McpServerTool(
        Name = "knowledge.get",
        Title = "Get active knowledge",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Reads one active project- or role-scoped knowledge entry. A proposed entry is not visible. Read-only.")]
    public async Task<KnowledgeEntryRead> GetKnowledge(
        [Description("Project id (GUID).")] Guid projectId,
        [Description("Knowledge entry id (GUID).")] Guid entryId,
        CancellationToken cancellationToken = default)
    {
        await RequireProjectAsync(projectId, cancellationToken);
        var entry = await ReadAsync(() => knowledge.GetActiveAsync(projectId, entryId, cancellationToken));
        return entry is null
            ? throw new McpException(
                $"Knowledge entry '{entryId}' was not found in project '{projectId}' or is not active.")
            : ToKnowledgeRead(entry);
    }

    /// <summary>
    /// The single deliberate write exception on the machine surface. It always stores a Proposed
    /// entry; no actor, parameter or retry can approve, activate, reject or edit an existing row.
    /// </summary>
    [McpServerTool(
        Name = "knowledge.propose",
        Title = "Propose knowledge",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Proposes one knowledge entry for human curation. It is always stored as Proposed and can never activate or approve anything. The only write tool in the catalog.")]
    public async Task<KnowledgeEntryRead> ProposeKnowledge(
        [Description("Project id (GUID).")] Guid projectId,
        [Description("Scope: Project or Role.")] string scope,
        [Description("Knowledge title, at most 200 characters.")] string title,
        [Description("Knowledge body in Markdown, at most 20000 characters.")] string body,
        [Description("Role id (GUID); required for Role scope and rejected for Project scope.")] Guid? roleId = null,
        [Description("Optional tags, at most 32.")] string[]? tags = null,
        [Description("Optional source: Manual, Task, Run, Import or System. Default Manual.")] string? source = null,
        CancellationToken cancellationToken = default)
    {
        await RequireProjectAsync(projectId, cancellationToken);

        var parsedScope = ParseKnowledgeScope(scope)
            ?? throw new McpException("scope must be 'Project' or 'Role'.");
        if (parsedScope == KnowledgeScope.Role && roleId is null)
        {
            throw new McpException("A Role-scoped knowledge proposal requires roleId.");
        }

        if (parsedScope == KnowledgeScope.Project && roleId is not null)
        {
            throw new McpException("A Project-scoped knowledge proposal cannot carry roleId.");
        }

        if (!TryParseSourceKind(source, out var sourceKind))
        {
            // The MCP contract accepts a source label; a label that is not one of the enum names
            // is recorded as a machine-source proposal instead of being silently dropped.
            sourceKind = KnowledgeSourceKind.System;
        }

        try
        {
            var result = await knowledge.ProposeAsync(
                new KnowledgeProposeRequest
                {
                    ProjectId = projectId,
                    Scope = parsedScope,
                    RoleId = parsedScope == KnowledgeScope.Role ? roleId : null,
                    Title = title,
                    Body = body,
                    Tags = tags ?? [],
                    SourceKind = sourceKind,
                    Actor = KnowledgeActor.System("agent:mcp")
                },
                cancellationToken);
            return ToKnowledgeRead(result.Entry);
        }
        catch (KnowledgeException exception)
        {
            throw new McpException(exception.Message, exception);
        }
    }

    private async Task RequireProjectAsync(Guid projectId, CancellationToken cancellationToken)
    {
        var project = await projects.GetBasicAsync(projectId, cancellationToken);
        if (project is null)
        {
            throw new McpException($"Project '{projectId}' was not found.");
        }
    }

    private static KnowledgeScope? ParseKnowledgeScope(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return Enum.TryParse<KnowledgeScope>(value, ignoreCase: true, out var scope) &&
               Enum.IsDefined(scope)
            ? scope
            : throw new McpException("scope must be 'Project' or 'Role'.");
    }

    private static bool TryParseSourceKind(string? value, out KnowledgeSourceKind sourceKind)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            sourceKind = KnowledgeSourceKind.Manual;
            return true;
        }

        return Enum.TryParse(value, ignoreCase: true, out sourceKind) && Enum.IsDefined(sourceKind);
    }

    private static PageResult<KnowledgeEntryRead> ToKnowledgePage(
        IReadOnlyList<KnowledgeEntry> rows,
        int limit,
        int offset) =>
        new(
            rows.Skip(offset).Take(limit).Select(ToKnowledgeRead).ToArray(),
            rows.Count,
            limit,
            offset);

    private static KnowledgeEntryRead ToKnowledgeRead(KnowledgeEntry entry) =>
        new(
            entry.Id,
            entry.ProjectId,
            entry.Scope.ToString(),
            entry.RoleId,
            entry.Title,
            entry.Body,
            entry.Status.ToString(),
            entry.Pinned,
            entry.Tags.ToArray(),
            entry.SourceKind.ToString(),
            entry.SourceTaskId,
            entry.SourceRunId,
            entry.Author,
            entry.ApprovedBy,
            entry.ApprovedAt,
            entry.RevisionOfEntryId,
            entry.SupersededById,
            entry.CreatedAt,
            entry.UpdatedAt,
            entry.ReviewAfter,
            entry.Version);

    /// <summary>
    /// Maps the MCP window (an inclusive number of local days ending today) onto the metrics
    /// service's own <see cref="MetricsQuery"/>. Tests use it to compare the tool with the dashboard.
    /// </summary>
    public static MetricsQuery BuildMetricsQuery(
        Guid? projectId,
        Guid? roleId,
        int windowDays,
        string? timeZoneId,
        DateTimeOffset now)
    {
        var timeZone = MetricsPeriodResolver.ResolveTimeZone(timeZoneId);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, timeZone).DateTime);
        var from = today.AddDays(-(windowDays - 1));

        return new MetricsQuery(
            projectId,
            roleId,
            MetricsPeriodPreset.Custom,
            from,
            today,
            timeZoneId);
    }

    private static async Task<T> ReadAsync<T>(Func<Task<T>> read)
    {
        try
        {
            return await read();
        }
        catch (AtriumReadException exception)
        {
            throw new McpException(exception.Message, exception);
        }
    }
}
