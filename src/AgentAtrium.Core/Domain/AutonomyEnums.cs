namespace AgentAtrium.Core.Domain;

/// <summary>How an autonomy schedule produces occurrences.</summary>
public enum AutonomyRecurrence
{
    /// <summary>Exactly one occurrence at <see cref="AutonomySchedule.StartAt"/>.</summary>
    OneOff,

    /// <summary>One occurrence per local day at the start's local time of day.</summary>
    Daily,

    /// <summary>One occurrence per selected local weekday at the start's local time of day.</summary>
    Weekly,

    /// <summary>One occurrence every <see cref="AutonomySchedule.IntervalMinutes"/> elapsed minutes.</summary>
    Interval
}

/// <summary>The days a weekly autonomy schedule runs on. The default is no day.</summary>
[Flags]
public enum AutonomyWeekday
{
    None = 0,
    Sunday = 1 << 0,
    Monday = 1 << 1,
    Tuesday = 1 << 2,
    Wednesday = 1 << 3,
    Thursday = 1 << 4,
    Friday = 1 << 5,
    Saturday = 1 << 6,
    EveryDay = Sunday | Monday | Tuesday | Wednesday | Thursday | Friday | Saturday
}

/// <summary>The lifecycle of one autonomy session.</summary>
public enum AutonomySessionStatus
{
    /// <summary>An occurrence exists but has not started yet.</summary>
    Planned,
    Running,

    /// <summary>A proposal is waiting for a human or policy decision.</summary>
    WaitingForDecision,
    Completed,
    Failed,
    Cancelled,

    /// <summary>The occurrence was intentionally not run (for example the schedule was disabled).</summary>
    Skipped
}

/// <summary>The lifecycle of the proposal one autonomy session produces.</summary>
public enum AutonomyProposalStatus
{
    Draft,
    Submitted,
    Accepted,
    Rejected,
    Withdrawn
}

/// <summary>Why an autonomy session wrote a report.</summary>
public enum AutonomyReportKind
{
    Progress,
    Outcome,
    Anomaly
}

/// <summary>The decision taken on an autonomy proposal.</summary>
public enum AutonomyDecisionKind
{
    Approve,
    Reject,
    RequestChanges,
    Cancel
}
