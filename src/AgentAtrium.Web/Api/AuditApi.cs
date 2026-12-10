using AgentAtrium.Core.Audit;
using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Services;

namespace AgentAtrium.Web.Api;

/// <summary>The start dialog body. Unknown or omitted values fall back to safe defaults.</summary>
public sealed record AuditStartRequest(
    string? Scope = null,
    string? Mode = null,
    string? Threshold = null,
    int? MaxTasks = null,
    decimal? BudgetUsd = null,
    string? FocusNote = null);

public sealed record AuditStartResponse(Guid AuditId);

public sealed record AuditSeverityCountsResponse(int Critical, int High, int Medium, int Low, int Info)
{
    public static AuditSeverityCountsResponse From(AuditSeverityCounts counts) =>
        new(counts.Critical, counts.High, counts.Medium, counts.Low, counts.Info);
}

public sealed record AuditSummaryResponse(
    Guid Id,
    Guid ProjectId,
    Guid AuditTaskId,
    string Title,
    string Scope,
    string Mode,
    string Status,
    string Threshold,
    int AutoMaxTasks,
    int FindingCount,
    AuditSeverityCountsResponse Counts,
    string? Error,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt)
{
    public static AuditSummaryResponse From(AuditSummaryView view) =>
        new(
            view.Id,
            view.ProjectId,
            view.AuditTaskId,
            view.Title,
            view.Scope.ToString(),
            view.Mode.ToString(),
            view.Status.ToString(),
            view.AutoThreshold.ToString(),
            view.AutoMaxTasks,
            view.FindingCount,
            AuditSeverityCountsResponse.From(view.Counts),
            view.Error,
            view.CreatedBy,
            view.CreatedAt,
            view.StartedAt,
            view.CompletedAt);
}

public sealed record AuditFindingResponse(
    Guid Id,
    string Severity,
    string Area,
    string Title,
    string Evidence,
    string Impact,
    string SuggestedFix,
    string TestGap,
    string SuggestedRole,
    int Priority,
    string Status,
    Guid? RemediationTaskId,
    string? RemediationTaskTitle,
    string? RemediationTaskStatus,
    string? DismissReason)
{
    public static AuditFindingResponse From(AuditFindingView view) =>
        new(
            view.Id,
            view.Severity.ToString(),
            view.Area,
            view.Title,
            view.Evidence,
            view.Impact,
            view.SuggestedFix,
            view.TestGap,
            view.SuggestedRole,
            view.Priority,
            view.Status.ToString(),
            view.RemediationTaskId,
            view.RemediationTaskTitle,
            view.RemediationTaskStatus?.ToString(),
            view.DismissReason);
}

public sealed record AuditReportResponse(
    Guid Id,
    Guid ProjectId,
    Guid AuditTaskId,
    string Title,
    string Scope,
    string Mode,
    string Status,
    string Summary,
    string? FocusNote,
    string Threshold,
    int AutoMaxTasks,
    int FindingCount,
    string? Error,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    string AuditTaskStatus,
    string? AuditTaskStopReason,
    string? AuditTaskStopDetail,
    string? LatestRunSummary,
    AuditSeverityCountsResponse Counts,
    IReadOnlyList<AuditFindingResponse> Findings)
{
    public static AuditReportResponse From(AuditReportView view) =>
        new(
            view.Id,
            view.ProjectId,
            view.AuditTaskId,
            view.Title,
            view.Scope.ToString(),
            view.Mode.ToString(),
            view.Status.ToString(),
            view.Summary,
            view.FocusNote,
            view.AutoThreshold.ToString(),
            view.AutoMaxTasks,
            view.FindingCount,
            view.Error,
            view.CreatedBy,
            view.CreatedAt,
            view.StartedAt,
            view.CompletedAt,
            view.AuditTaskStatus.ToString(),
            view.AuditTaskStopReason?.ToString(),
            view.AuditTaskStopDetail,
            view.LatestRunSummary,
            AuditSeverityCountsResponse.From(view.Counts),
            view.Findings.Select(AuditFindingResponse.From).ToArray());
}

public sealed record AuditFindingIdsRequest(IReadOnlyList<Guid>? FindingIds);

public sealed record AuditDismissRequest(IReadOnlyList<Guid>? FindingIds, string? Reason);

public sealed record AuditRemediationItemResponse(
    Guid FindingId,
    string Outcome,
    Guid? TaskId,
    string? Reason)
{
    public static AuditRemediationItemResponse From(AuditRemediationItem item) =>
        new(item.FindingId, item.Outcome.ToString(), item.TaskId, item.Reason);
}

public sealed record AuditTaskCreateResponse(
    bool Succeeded,
    int Created,
    int Existing,
    int Skipped,
    int RoleUnresolved,
    int Failed,
    IReadOnlyList<AuditRemediationItemResponse> Items,
    string? Error);

public sealed record AuditDismissResponse(
    bool Succeeded,
    int Dismissed,
    IReadOnlyList<Guid> Skipped,
    string? Error);

/// <summary>
/// The project-scoped audit API. Every route is guarded by the first-party cookie gate and the
/// project capability check; a foreign or unknown audit is 404, never a partial report.
/// </summary>
public static class AuditApi
{
    public static IEndpointRouteBuilder MapAuditApi(this IEndpointRouteBuilder app)
    {
        var projects = app.MapGroup("/api/projects/{projectId:guid}/audits");
        projects.MapPost("/", StartAsync);
        projects.MapGet("/", ListAsync);

        var audits = app.MapGroup("/api/audits");
        audits.MapGet("/{auditId:guid}", ReportAsync);
        audits.MapPost("/{auditId:guid}/findings/create", CreateTasksAsync);
        audits.MapPost("/{auditId:guid}/findings/dismiss", DismissAsync);

        return app;
    }

    private static async Task<IResult> StartAsync(
        Guid projectId,
        AuditStartRequest request,
        HttpContext context,
        IAuditService audits,
        CancellationToken cancellationToken)
    {
        if (await context.AuthorizeProjectAsync(
                projectId,
                ProjectCapability.ManageProject,
                cancellationToken) is { } denied)
        {
            return denied;
        }

        if (!TryParseScope(request.Scope, out var scope) ||
            !TryParseMode(request.Mode, out var mode) ||
            !TryParseThreshold(request.Threshold, out var threshold))
        {
            return Results.BadRequest(new AuditErrorResponse(
                "validation",
                "scope, mode or threshold has an unsupported value."));
        }

        var result = await audits.StartAsync(
            projectId,
            new AuditStartInput(
                scope,
                mode,
                threshold,
                request.MaxTasks ?? AuditLimits.DefaultAutoMaxTasks,
                request.BudgetUsd,
                request.FocusNote),
            cancellationToken);
        if (!result.Succeeded || result.AuditId is not { } auditId)
        {
            return ToStartError(result);
        }

        return Results.Ok(new AuditStartResponse(auditId));
    }

    private static async Task<IResult> ListAsync(
        Guid projectId,
        HttpContext context,
        IAuditService audits,
        CancellationToken cancellationToken)
    {
        if (await context.AuthorizeProjectAsync(
                projectId,
                ProjectCapability.Read,
                cancellationToken) is { } denied)
        {
            return denied;
        }

        var list = await audits.ListAsync(projectId, cancellationToken);
        return Results.Ok(list.Select(AuditSummaryResponse.From).ToArray());
    }

    private static async Task<IResult> ReportAsync(
        Guid auditId,
        HttpContext context,
        IAuditService audits,
        CancellationToken cancellationToken)
    {
        var projectId = await audits.FindProjectAsync(auditId, cancellationToken);
        if (projectId is null)
        {
            return NotFound("audit_not_found", "The requested audit is not available.");
        }

        if (await context.AuthorizeProjectAsync(
                projectId.Value,
                ProjectCapability.Read,
                cancellationToken) is { } denied)
        {
            return denied;
        }

        var report = await audits.GetAsync(projectId.Value, auditId, cancellationToken);
        return report is null
            ? NotFound("audit_not_found", "The requested audit is not available.")
            : Results.Ok(AuditReportResponse.From(report));
    }

    private static async Task<IResult> CreateTasksAsync(
        Guid auditId,
        AuditFindingIdsRequest request,
        HttpContext context,
        IAuditService audits,
        CancellationToken cancellationToken)
    {
        var projectId = await audits.FindProjectAsync(auditId, cancellationToken);
        if (projectId is null)
        {
            return NotFound("audit_not_found", "The requested audit is not available.");
        }

        if (await context.AuthorizeProjectAsync(
                projectId.Value,
                ProjectCapability.ManageProject,
                cancellationToken) is { } denied)
        {
            return denied;
        }

        var ids = request.FindingIds?
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToArray() ?? [];
        if (ids.Length == 0)
        {
            return Results.BadRequest(new AuditErrorResponse(
                "validation",
                "Select at least one finding."));
        }

        var result = await audits.CreateTasksAsync(
            projectId.Value,
            auditId,
            ids,
            cancellationToken);
        if (result.Forbidden)
        {
            return Results.Json(
                new AuditErrorResponse("forbidden", result.Error ?? "Your account cannot create these tasks."),
                statusCode: StatusCodes.Status403Forbidden);
        }

        if (result.NotFound)
        {
            return NotFound("audit_not_found", result.Error ?? "The requested audit is not available.");
        }

        var body = result.Result;
        return Results.Ok(new AuditTaskCreateResponse(
            result.Succeeded,
            body?.Created ?? 0,
            body?.Existing ?? 0,
            body?.Skipped ?? 0,
            body?.RoleUnresolved ?? 0,
            body?.Failed ?? 0,
            body?.Items.Select(AuditRemediationItemResponse.From).ToArray() ?? [],
            result.Error));
    }

    private static async Task<IResult> DismissAsync(
        Guid auditId,
        AuditDismissRequest request,
        HttpContext context,
        IAuditService audits,
        CancellationToken cancellationToken)
    {
        var projectId = await audits.FindProjectAsync(auditId, cancellationToken);
        if (projectId is null)
        {
            return NotFound("audit_not_found", "The requested audit is not available.");
        }

        if (await context.AuthorizeProjectAsync(
                projectId.Value,
                ProjectCapability.ManageProject,
                cancellationToken) is { } denied)
        {
            return denied;
        }

        var ids = request.FindingIds?
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToArray() ?? [];
        if (ids.Length == 0)
        {
            return Results.BadRequest(new AuditErrorResponse(
                "validation",
                "Select at least one finding."));
        }

        var result = await audits.DismissAsync(
            projectId.Value,
            auditId,
            ids,
            request.Reason,
            cancellationToken);
        if (result.Forbidden)
        {
            return Results.Json(
                new AuditErrorResponse("forbidden", result.Error ?? "Your account cannot dismiss these findings."),
                statusCode: StatusCodes.Status403Forbidden);
        }

        if (result.NotFound)
        {
            return NotFound("audit_not_found", result.Error ?? "The requested audit is not available.");
        }

        return Results.Ok(new AuditDismissResponse(
            result.Succeeded,
            result.Result?.Dismissed ?? 0,
            result.Result?.Skipped ?? [],
            result.Error));
    }

    private static IResult ToStartError(AuditStartResult result) => result.ErrorCode switch
    {
        "forbidden" => Results.Json(
            new AuditErrorResponse("forbidden", result.Error ?? "Forbidden."),
            statusCode: StatusCodes.Status403Forbidden),
        "project_not_found" => NotFound("project_not_found", result.Error ?? "The requested project is not available."),
        "orchestrator_missing" or "archived" => Results.Conflict(
            new AuditErrorResponse(result.ErrorCode, result.Error ?? "The audit cannot start.")),
        "create_failed" => Results.Problem(
            result.Error,
            statusCode: StatusCodes.Status500InternalServerError),
        _ => Results.BadRequest(new AuditErrorResponse(
            result.ErrorCode ?? "validation",
            result.Error ?? "The audit was not created."))
    };

    private static IResult NotFound(string error, string message) =>
        Results.NotFound(new AuditErrorResponse(error, message));

    private static bool TryParseScope(string? value, out AuditScope scope)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            scope = AuditScope.Code;
            return true;
        }

        return Enum.TryParse(value, ignoreCase: true, out scope) && Enum.IsDefined(scope);
    }

    private static bool TryParseMode(string? value, out AuditMode mode)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            mode = AuditMode.ReportOnly;
            return true;
        }

        return Enum.TryParse(value, ignoreCase: true, out mode) && Enum.IsDefined(mode);
    }

    private static bool TryParseThreshold(string? value, out AuditSeverity severity)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            severity = AuditSeverity.High;
            return true;
        }

        return Enum.TryParse(value, ignoreCase: true, out severity) && Enum.IsDefined(severity);
    }
}

/// <summary>Stable JSON error body for the audit API.</summary>
public sealed record AuditErrorResponse(string Error, string Message);
