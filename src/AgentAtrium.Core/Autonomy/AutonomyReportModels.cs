namespace AgentAtrium.Core.Autonomy;

/// <summary>
/// The durable autonomy report schema. It is deliberately boring: every field that can be absent
/// carries the explicit <see cref="Missing"/> marker instead of a guessed value, so a report can
/// never turn "the data was not recorded" into a fabricated fact.
/// </summary>
public static class AutonomyReportSchema
{
    public const string Version = "autonomy-report/v1";

    /// <summary>The marker used for a value the session did not record.</summary>
    public const string Missing = "missing";

    public const string EvidencePresent = "present";
    public const string EvidenceMissing = "missing";

    public const string RiskLow = "low";
    public const string RiskMedium = "medium";
    public const string RiskHigh = "high";
    public const string RiskUnknown = "unknown";

    public const string DecisionApprove = "approve";
    public const string DecisionReview = "review";
    public const string DecisionReject = "reject";
    public const string DecisionHold = "hold";
}

/// <summary>Why a report version was generated.</summary>
public enum AutonomyReportTrigger
{
    /// <summary>The session reached the end of its scheduled window.</summary>
    WindowEnd,

    /// <summary>A caller asked for a report before the window ended.</summary>
    OnDemand
}

/// <summary>The half-open window one report covers.</summary>
public sealed record AutonomyReportWindow(
    string Start,
    string End);

/// <summary>The schedule and cadence that produced the session.</summary>
public sealed record AutonomyReportSchedule(
    string ScheduleId,
    string Name,
    string Recurrence,
    string Cadence,
    string TimeZone,
    string StartAt,
    string EndAt,
    string OccurrenceKey,
    string ScheduledFor);

/// <summary>One reviewer finding, copied from the persisted review payload.</summary>
public sealed record AutonomyReportFinding(
    string TaskId,
    string RunId,
    string File,
    string Line,
    string Severity,
    string Message);

/// <summary>The reviewer's verdict and findings for one run or for the whole session.</summary>
public sealed record AutonomyReportReview(
    string Verdict,
    string Summary,
    IReadOnlyList<AutonomyReportFinding> Findings);

/// <summary>One completed or blocked task with the evidence of its latest run.</summary>
public sealed record AutonomyReportTask(
    string TaskId,
    string RunId,
    string Title,
    string Status,
    string Branch,
    string Commit,
    string VerifyCommand,
    string VerifyExitCode,
    string VerifyDurationMs,
    string StopReason,
    string StopDetail,
    AutonomyReportReview Review);

/// <summary>One screenshot in the durable evidence store.</summary>
public sealed record AutonomyReportEvidenceItem(
    string TaskId,
    string RunId,
    string File,
    string Title,
    string Caption,
    string Path);

/// <summary>The visual evidence captured for the session's task runs.</summary>
public sealed record AutonomyReportEvidence(
    string Status,
    IReadOnlyList<AutonomyReportEvidenceItem> Manifest,
    IReadOnlyList<string> ScreenshotPaths);

/// <summary>One verify command run and its recorded result.</summary>
public sealed record AutonomyReportTest(
    string TaskId,
    string RunId,
    string Command,
    string ExitCode,
    string DurationMs,
    string Status);

/// <summary>The <c>autonomy-report/v1</c> payload. Generated time is not an input to its hash.</summary>
public sealed record AutonomyReportPayload
{
    public string Schema { get; init; } = AutonomyReportSchema.Version;
    public Guid SessionId { get; init; }
    public AutonomyReportWindow Window { get; init; } =
        new(AutonomyReportSchema.Missing, AutonomyReportSchema.Missing);
    public AutonomyReportSchedule Schedule { get; init; } = EmptySchedule();
    public int ProposalCount { get; init; }
    public IReadOnlyList<AutonomyReportTask> CompletedTasks { get; init; } = [];
    public IReadOnlyList<AutonomyReportTask> BlockedTasks { get; init; } = [];
    public AutonomyReportReview Review { get; init; } = EmptyReview();
    public AutonomyReportEvidence Evidence { get; init; } = EmptyEvidence();
    public IReadOnlyList<AutonomyReportTest> Tests { get; init; } = [];
    public string Risk { get; init; } = AutonomyReportSchema.RiskUnknown;
    public string RecommendedDecision { get; init; } = AutonomyReportSchema.DecisionHold;
    public DateTimeOffset GeneratedAt { get; init; }

    public static AutonomyReportSchedule EmptySchedule() => new(
        AutonomyReportSchema.Missing,
        AutonomyReportSchema.Missing,
        AutonomyReportSchema.Missing,
        AutonomyReportSchema.Missing,
        AutonomyReportSchema.Missing,
        AutonomyReportSchema.Missing,
        AutonomyReportSchema.Missing,
        AutonomyReportSchema.Missing,
        AutonomyReportSchema.Missing);

    public static AutonomyReportReview EmptyReview() =>
        new(AutonomyReportSchema.Missing, AutonomyReportSchema.Missing, []);

    public static AutonomyReportEvidence EmptyEvidence() =>
        new(AutonomyReportSchema.EvidenceMissing, [], []);
}

/// <summary>A persisted report version returned by the service and HTTP surface.</summary>
public sealed record AutonomyReportView(
    Guid Id,
    Guid SessionId,
    int Version,
    string ContentHash,
    string Trigger,
    AutonomyReportPayload Report);

/// <summary>Failure modes the API maps to status codes without inventing a report.</summary>
public enum AutonomyReportError
{
    None,
    SessionNotFound,

    /// <summary>The window has not ended and no on-demand report exists yet.</summary>
    NotReady,

    /// <summary>Another writer won the version race.</summary>
    Conflict,

    /// <summary>
    /// A stored row does not contain a usable <c>autonomy-report/v1</c> payload for its session.
    /// It is rejected instead of being returned as an empty report.
    /// </summary>
    InvalidPayload,

    Unexpected
}

/// <summary>The result of a report read or generation. A failure never carries a report.</summary>
public sealed record AutonomyReportResult(
    AutonomyReportView? Report,
    AutonomyReportError Error,
    string? Message)
{
    public bool Succeeded => Report is not null && Error == AutonomyReportError.None;

    public static AutonomyReportResult Success(AutonomyReportView report) =>
        new(report, AutonomyReportError.None, null);

    public static AutonomyReportResult Failure(AutonomyReportError error, string message) =>
        new(null, error, message);
}

/// <summary>The durable autonomy report read/write surface.</summary>
public interface IAutonomyReportService
{
    /// <summary>
    /// Reads the newest report. If none exists and the session window has ended, the report is
    /// generated idempotently; before window end the caller gets <see cref="AutonomyReportError.NotReady"/>.
    /// </summary>
    Task<AutonomyReportResult> GetAsync(Guid sessionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Generates the report at the end of the session window. Repeating it with unchanged inputs
    /// returns the same version and hash.
    /// </summary>
    Task<AutonomyReportResult> GenerateAtWindowEndAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds sessions whose window has ended and that have no <c>window_end</c> report yet, then
    /// generates one for each. The hosted sweep calls this so a session nobody reads still gets its
    /// end-of-window report. An earlier on-demand version does not suppress the window-end version.
    /// Repeating the sweep creates no new version because the session now has a window-end report;
    /// later changes are only captured by an explicit regeneration.
    /// </summary>
    /// <returns>The number of reports newly generated.</returns>
    Task<int> GenerateDueWindowEndReportsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a report on demand, before or after the window end. An explicit regeneration always
    /// appends a new version; unchanged inputs keep the same content hash.
    /// </summary>
    Task<AutonomyReportResult> RegenerateAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default);
}
