using System.Globalization;
using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Localization;

namespace AgentAtrium.Web.Models;

/// <summary>
/// Human-readable timing for a board task card. The assigned stamp is the persisted
/// <see cref="TaskCard.CreatedAt"/> and the work time is derived from the persisted latest run
/// (<see cref="TaskRunEvidence.StartedAt"/>, <see cref="TaskRunEvidence.EndedAt"/> and
/// <see cref="TaskRunEvidence.Status"/>), never from a client-side stopwatch.
/// The caller passes the clock so a render is deterministic in tests.
/// </summary>
public static class TaskTiming
{
    public static string NotStartedLabel => UiText.Task.NotStarted;

    public const string StartingState = "starting";
    public const string RunningState = "running";
    public const string WaitingState = "waiting";
    public const string EndedState = "ended";
    public const string NoneState = "none";

    /// <summary>"Assigned 6 Dec 18:42" in the board's local time zone.</summary>
    public static string AssignedLabel(DateTimeOffset createdAt, TimeZoneInfo zone) =>
        string.Format(
            CultureInfo.CurrentCulture,
            UiText.Task.Assigned,
            ToLocal(createdAt, zone).ToString("d MMM HH:mm", CultureInfo.InvariantCulture));

    /// <summary>The accessible title carries the year the compact label omits.</summary>
    public static string AssignedTitle(DateTimeOffset createdAt, TimeZoneInfo zone) =>
        string.Format(
            CultureInfo.CurrentCulture,
            UiText.Task.Assigned,
            ToLocal(createdAt, zone).ToString("d MMM yyyy HH:mm", CultureInfo.InvariantCulture));

    /// <summary>
    /// True for a persisted run that has started but not ended. The live ticker follows these runs;
    /// a <see cref="RunStatus.WaitingForApproval"/> or <see cref="RunStatus.Starting"/> run is open
    /// even though it is not actively working.
    /// </summary>
    public static bool IsOpenRun(TaskRunEvidence? run) => run switch
    {
        null => false,
        { Status: RunStatus.Starting or RunStatus.Running or RunStatus.WaitingForApproval } => true,
        _ => false
    };

    /// <summary>
    /// One of <c>starting</c>, <c>running</c>, <c>waiting</c>, <c>ended</c> or <c>none</c>, so
    /// tests and styling can tell the timer states apart without parsing the label. Every
    /// <see cref="RunStatus"/> is handled: only a missing run is <c>none</c>.
    /// </summary>
    public static string WorkState(TaskRunEvidence? run)
    {
        if (run is null)
        {
            return NoneState;
        }

        return run.Status switch
        {
            RunStatus.Starting => StartingState,
            RunStatus.Running => RunningState,
            RunStatus.WaitingForApproval => WaitingState,
            RunStatus.Succeeded or RunStatus.Failed or RunStatus.TimedOut or RunStatus.Cancelled => EndedState,
            // A status added later is still a persisted, started run; never fall back to "none".
            _ => EndedState
        };
    }

    /// <summary>
    /// "Working 12m" while the run is running, "Started 25m ago" while it is starting or paused
    /// for approval, "Worked 1h 12m" once it ended and "Not started" only when there is no run.
    /// </summary>
    public static string WorkLabel(TaskRunEvidence? run, DateTimeOffset now) => run switch
    {
        null => NotStartedLabel,
        { Status: RunStatus.Running } =>
            string.Format(CultureInfo.CurrentCulture, UiText.Task.WorkingFor, Duration(now - run.StartedAt)),
        { Status: RunStatus.Starting or RunStatus.WaitingForApproval } =>
            string.Format(CultureInfo.CurrentCulture, UiText.Task.StartedAgo, Duration(now - run.StartedAt)),
        { EndedAt: { } ended } =>
            string.Format(CultureInfo.CurrentCulture, UiText.Task.Worked, Duration(ended - run.StartedAt)),
        _ => UiText.Task.EndedLabel
    };

    /// <summary>A sentence for the tooltip and aria-label, anchored to the persisted timestamps.</summary>
    public static string WorkTitle(TaskRunEvidence? run, DateTimeOffset now, TimeZoneInfo zone) => run switch
    {
        null => UiText.Task.NotStartedHint,
        { Status: RunStatus.Running } => string.Format(
            CultureInfo.CurrentCulture,
            UiText.Task.WorkingSince,
            Duration(now - run.StartedAt),
            ToLocal(run.StartedAt, zone).ToString("HH:mm", CultureInfo.InvariantCulture),
            run.Attempt),
        { Status: RunStatus.Starting } => string.Format(
            CultureInfo.CurrentCulture,
            UiText.Task.StartingAt,
            ToLocal(run.StartedAt, zone).ToString("HH:mm", CultureInfo.InvariantCulture),
            Duration(now - run.StartedAt),
            run.Attempt),
        { Status: RunStatus.WaitingForApproval } => string.Format(
            CultureInfo.CurrentCulture,
            UiText.Task.WaitingAt,
            ToLocal(run.StartedAt, zone).ToString("HH:mm", CultureInfo.InvariantCulture),
            Duration(now - run.StartedAt),
            run.Attempt),
        { EndedAt: { } ended } => string.Format(
            CultureInfo.CurrentCulture,
            UiText.Task.WorkedFrom,
            Duration(ended - run.StartedAt),
            ToLocal(run.StartedAt, zone).ToString("HH:mm", CultureInfo.InvariantCulture),
            ToLocal(ended, zone).ToString("HH:mm", CultureInfo.InvariantCulture),
            run.Attempt),
        _ => string.Format(CultureInfo.CurrentCulture, UiText.Task.EndedNoTime, run.Attempt)
    };

    /// <summary>
    /// Minutes and hours, seconds only under one minute. A running clock that moved backwards
    /// (clock skew) clamps to zero instead of rendering a negative duration.
    /// </summary>
    public static string Duration(TimeSpan span)
    {
        if (span < TimeSpan.Zero)
        {
            span = TimeSpan.Zero;
        }

        if (span.TotalSeconds < 60)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalSeconds}s");
        }

        if (span.TotalMinutes < 60)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalMinutes}m");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalHours}h {span.Minutes:00}m");
    }

    private static DateTimeOffset ToLocal(DateTimeOffset value, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(value, zone);
}
