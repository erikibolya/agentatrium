using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Models;

namespace AgentAtrium.Web.Components.Office;

/// <summary>
/// Labels and Tailwind tone classes shared by the office sidebar. The canvas keeps its own pixel
/// palette in <c>office-pixel.ts</c>; these classes are only for the HTML chrome around it.
/// Cyan is the brand and selection accent, lime means working/healthy, violet is thinking, pink is
/// the board's review chrome, amber needs a human and red is a failure.
/// </summary>
public static class OfficeDisplay
{
    public const string Missing = "—";

    public const string ApprovalId = "approval";
    public const string ApprovalLabel = "APPROVAL";
    public const string ApprovalSubtitle = "HUMAN REVIEW GATE";

    /// <summary>The lime selection accent shared by the canvas and the office chrome.</summary>
    public const string SelectionColor = "#b8f36b";

    public static string StateLabel(AgentState state) => state switch
    {
        AgentState.Working => "Working",
        AgentState.Thinking => "Thinking",
        AgentState.WaitingForApproval => "Needs you",
        AgentState.Error => "Error",
        AgentState.Done => "Done",
        AgentState.Offline => "Offline",
        _ => "Idle"
    };

    /// <summary>The extra non-colour cue beside the chip label; never a replacement for it.</summary>
    public static string StateGlyph(AgentState state) => state switch
    {
        AgentState.Working => ">",
        AgentState.Thinking => "?",
        AgentState.WaitingForApproval => "!",
        AgentState.Error => "x",
        AgentState.Done => "+",
        AgentState.Offline => "-",
        _ => "z"
    };

    /// <summary>The documented floor ring colour for the persisted state.</summary>
    public static string StateRingColor(AgentState state) => state switch
    {
        AgentState.Working => "#b8f36b",
        AgentState.Thinking => "#a78bfa",
        AgentState.WaitingForApproval => "#fbbf24",
        AgentState.Error => "#f87171",
        AgentState.Done => "#34d399",
        AgentState.Offline => "#64748b",
        _ => "#94a3b8"
    };

    /// <summary>The ring shape, width and motion. The chip label remains the authority.</summary>
    public static string StateRingDescription(AgentState state) => state switch
    {
        AgentState.Working => "solid 2 px ring at 90% · steady",
        AgentState.Thinking => "solid 2 px ring at 85% · three staggered dots",
        AgentState.WaitingForApproval => "solid 2 px ring + 1 px inner line · 2 s pulse",
        AgentState.Error => "double ring: 1 px outer at 50% + 2 px inner · one 300 ms flash",
        AgentState.Done => "solid 2 px ring · one 400 ms check, then steady",
        AgentState.Offline => "dashed 4/4 ring at 2 px, 55% · steady",
        _ => "solid 2 px ring at 40% · steady"
    };

    public const string SelectionRingDescription =
        "lime desk ring 3 px + character ring 2 px + marker · 1.257 s pulse, solid under reduced motion";

    public static readonly IReadOnlyList<OfficeRingLegend> RingLegends =
    [
        new(AgentState.Offline, "Offline", "-", StateRingColor(AgentState.Offline), StateRingDescription(AgentState.Offline)),
        new(AgentState.Idle, "Idle", "z", StateRingColor(AgentState.Idle), StateRingDescription(AgentState.Idle)),
        new(AgentState.Thinking, "Thinking", "?", StateRingColor(AgentState.Thinking), StateRingDescription(AgentState.Thinking)),
        new(AgentState.Working, "Working", ">", StateRingColor(AgentState.Working), StateRingDescription(AgentState.Working)),
        new(AgentState.WaitingForApproval, "Needs you", "!", StateRingColor(AgentState.WaitingForApproval), StateRingDescription(AgentState.WaitingForApproval)),
        new(AgentState.Error, "Error", "x", StateRingColor(AgentState.Error), StateRingDescription(AgentState.Error)),
        new(AgentState.Done, "Done", "+", StateRingColor(AgentState.Done), StateRingDescription(AgentState.Done))
    ];

    /// <summary>
    /// The only source of the approval-desk copy is the persisted <c>Review</c> task count and the
    /// page's read state. Zero is an honest empty state, never <c>0 in review</c>.
    /// </summary>
    public static string ApprovalCopy(int count, string? liveState, DateTimeOffset? snapshotAt)
    {
        if (count < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count), count, "A review count cannot be negative.");
        }

        var time = Timestamp(snapshotAt);

        return liveState switch
        {
            "paused" => count == 0
                ? $"Paused — no tasks in review from the last good snapshot at {time}."
                : $"Paused — {count} in review from the last good snapshot at {time}.",
            "offline" => count == 0
                ? $"Desk offline — last read had no tasks in review at {time}."
                : $"Desk offline — last read {count} in review at {time}.",
            "live" => count switch
            {
                0 => "No tasks in review.",
                1 => "1 in review",
                _ => $"{count} in review"
            },
            _ => "Review gate — no read yet."
        };
    }

    public static string ApprovalTone(int count, string? liveState) => liveState switch
    {
        "paused" => "border-[#fbbf24]/30 bg-[#fbbf24]/10 text-[#fde68a]",
        "offline" => "border-[#f87171]/30 bg-[#f87171]/10 text-[#fecaca]",
        "live" when count > 0 => "border-[#fbbf24]/30 bg-[#fbbf24]/10 text-[#fde68a]",
        "live" => "border-[#334155] bg-[#1e293b] text-[#e2e8f0]",
        _ => "border-[#334155] bg-[#1e293b] text-[#94a3b8]"
    };

    public static string ApprovalDot(int count, string? liveState) => liveState switch
    {
        "paused" => "bg-[#fbbf24]",
        "offline" => "bg-[#f87171]",
        "live" when count > 0 => "bg-[#fbbf24]",
        "live" => "bg-[#94a3b8]",
        _ => "bg-[#64748b]"
    };

    public static string StateDot(AgentState state) => state switch
    {
        AgentState.Working => "bg-[#a3e635]",
        AgentState.Thinking => "bg-[#a78bfa]",
        AgentState.WaitingForApproval => "bg-[#fbbf24]",
        AgentState.Error => "bg-[#f87171]",
        AgentState.Done => "bg-[#34d399]",
        AgentState.Offline => "bg-[#475569]",
        _ => "bg-[#94a3b8]"
    };

    public static string StateChip(AgentState state) => state switch
    {
        AgentState.Working => "border-[#a3e635]/30 bg-[#a3e635]/10 text-[#d9f99d]",
        AgentState.Thinking => "border-[#a78bfa]/30 bg-[#a78bfa]/10 text-[#c4b5fd]",
        AgentState.WaitingForApproval => "border-[#fbbf24]/30 bg-[#fbbf24]/10 text-[#fde68a]",
        AgentState.Error => "border-[#f87171]/30 bg-[#f87171]/10 text-[#fecaca]",
        AgentState.Done => "border-[#34d399]/30 bg-[#34d399]/10 text-[#a7f3d0]",
        AgentState.Offline => "border-[#334155] bg-[#1e293b] text-[#94a3b8]",
        _ => "border-[#334155] bg-[#1e293b] text-[#e2e8f0]"
    };

    public static string TaskStatusLabel(WorkItemStatus status) => status switch
    {
        WorkItemStatus.Backlog => "Backlog",
        WorkItemStatus.Ready => "Ready",
        WorkItemStatus.Running => "Running",
        WorkItemStatus.Review => "Review",
        WorkItemStatus.Blocked => "Blocked",
        WorkItemStatus.Done => "Done",
        WorkItemStatus.Cancelled => "Cancelled",
        _ => status.ToString()
    };

    public static string TaskStatusDot(WorkItemStatus status) => status switch
    {
        WorkItemStatus.Ready => "bg-[#38bdf8]",
        WorkItemStatus.Running => "bg-[#a3e635]",
        WorkItemStatus.Review => "bg-[#f472b6]",
        WorkItemStatus.Blocked => "bg-[#f87171]",
        WorkItemStatus.Done => "bg-[#34d399]",
        WorkItemStatus.Cancelled => "bg-[#475569]",
        _ => "bg-[#94a3b8]"
    };

    // The verify badge reports the persisted verify exit code of the newest run. A missing exit
    // code is "no verify", never an assumed pass.
    public static string VerifyState(TaskRunEvidence? run) => run?.VerifyExitCode switch
    {
        null => "none",
        0 => "verified",
        _ => "failed"
    };

    public static string VerifyLabel(TaskRunEvidence? run) => VerifyState(run) switch
    {
        "verified" => "verified",
        "failed" => "verify failed",
        _ => "no verify"
    };

    public static string VerifyTone(TaskRunEvidence? run) => VerifyState(run) switch
    {
        "verified" => "border-[#34d399]/30 bg-[#34d399]/10 text-[#a7f3d0]",
        "failed" => "border-[#f87171]/30 bg-[#f87171]/10 text-[#fecaca]",
        _ => "border-[#334155] bg-[#1e293b] text-[#94a3b8]"
    };

    public static string ShortCommit(string? sha) =>
        string.IsNullOrWhiteSpace(sha) ? Missing : sha[..Math.Min(7, sha.Length)];

    public static string LiveLabel(string? state) => state switch
    {
        "live" => "Live",
        "paused" => "Paused",
        "offline" => "Canvas offline",
        _ => "No snapshot"
    };

    public static string LiveDot(string? state) => state switch
    {
        "live" => "bg-[#a3e635]",
        "paused" => "bg-[#fbbf24]",
        "offline" => "bg-[#f87171]",
        _ => "bg-[#64748b]"
    };

    public static string LiveChip(string? state) => state switch
    {
        "live" => "border-[#a3e635]/25 bg-[#a3e635]/10 text-[#d9f99d]",
        "paused" => "border-[#fbbf24]/30 bg-[#fbbf24]/10 text-[#fde68a]",
        "offline" => "border-[#f87171]/30 bg-[#f87171]/10 text-[#fecaca]",
        _ => "border-[#334155] bg-[#1e293b] text-[#94a3b8]"
    };

    public static string Timestamp(DateTimeOffset? value) => value is null
        ? Missing
        : value.Value.ToLocalTime().ToString("HH:mm:ss");

    public static string ShortPath(string path, int maxLength = 34)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return Missing;
        }

        return path.Length <= maxLength ? path : $"…{path[^maxLength..]}";
    }
}

/// <summary>One row of the visible ring legend in the office chrome.</summary>
public sealed record OfficeRingLegend(
    AgentState State,
    string Label,
    string Glyph,
    string Color,
    string Description);
