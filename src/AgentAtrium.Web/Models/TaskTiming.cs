using System.Globalization;
using AgentAtrium.Core.Domain;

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
    public const string NotStarted = "Not started";

    public const string RunningState = "running";
    public const string EndedState = "ended";
    public const string NoneState = "none";

    /// <summary>"Assigned 6 Dec 18:42" in the board's local time zone.</summary>
    public static string AssignedLabel(DateTimeOffset createdAt, TimeZoneInfo zone) =>
        $"Assigned {ToLocal(createdAt, zone).ToString("d MMM HH:mm", CultureInfo.InvariantCulture)}";

    /// <summary>The accessible title carries the year the compact label omits.</summary>
    public static string AssignedTitle(DateTimeOffset createdAt, TimeZoneInfo zone) =>
        $"Assigned {ToLocal(createdAt, zone).ToString("d MMM yyyy HH:mm", CultureInfo.InvariantCulture)}";

    /// <summary>
    /// One of <c>running</c>, <c>ended</c> or <c>none</c>, so tests and styling can tell the
    /// timer states apart without parsing the label.
    /// </summary>
    public static string WorkState(TaskRunEvidence? run) => run switch
    {
        null => NoneState,
        { Status: RunStatus.Running } => RunningState,
        { EndedAt: not null } => EndedState,
        _ => NoneState
    };

    /// <summary>
    /// "Working 12m" for a running run, "Worked 1h 12m" for a finished one and "Not started"
    /// when there is no run (or no persisted end for a run that is no longer running).
    /// </summary>
    public static string WorkLabel(TaskRunEvidence? run, DateTimeOffset now) => run switch
    {
        null => NotStarted,
        { Status: RunStatus.Running } => $"Working {Duration(now - run.StartedAt)}",
        { EndedAt: { } ended } => $"Worked {Duration(ended - run.StartedAt)}",
        _ => NotStarted
    };

    /// <summary>A sentence for the tooltip and aria-label, anchored to the persisted timestamps.</summary>
    public static string WorkTitle(TaskRunEvidence? run, DateTimeOffset now, TimeZoneInfo zone) => run switch
    {
        null => "Not started — no run yet",
        { Status: RunStatus.Running } =>
            $"Working {Duration(now - run.StartedAt)} since {ToLocal(run.StartedAt, zone).ToString("HH:mm", CultureInfo.InvariantCulture)} (run #{run.Attempt})",
        { EndedAt: { } ended } =>
            $"Worked {Duration(ended - run.StartedAt)} from {ToLocal(run.StartedAt, zone).ToString("HH:mm", CultureInfo.InvariantCulture)} to {ToLocal(ended, zone).ToString("HH:mm", CultureInfo.InvariantCulture)} (run #{run.Attempt})",
        _ => "Not started — no finished run time recorded"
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
