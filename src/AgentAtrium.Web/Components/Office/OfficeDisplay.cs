using System.Globalization;
using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Localization;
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
    public static string ApprovalLabel => UiText.Office.ApprovalLabel;
    public static string ApprovalSubtitle => UiText.Office.ApprovalSubtitle;

    /// <summary>The lime selection accent shared by the canvas and the office chrome.</summary>
    public const string SelectionColor = "#b8f36b";

    public static string StateLabel(AgentState state) => UiText.Status.AgentLabel(state);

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
        AgentState.Working => UiText.Office.RingWorking,
        AgentState.Thinking => UiText.Office.RingThinking,
        AgentState.WaitingForApproval => UiText.Office.RingWaiting,
        AgentState.Error => UiText.Office.RingError,
        AgentState.Done => UiText.Office.RingDone,
        AgentState.Offline => UiText.Office.RingOffline,
        _ => UiText.Office.RingIdle
    };

    public static string SelectionRingDescription => UiText.Office.SelectionRingDescription;

    public static IReadOnlyList<OfficeRingLegend> RingLegends =>
    [
        new(AgentState.Offline, StateLabel(AgentState.Offline), "-", StateRingColor(AgentState.Offline), StateRingDescription(AgentState.Offline)),
        new(AgentState.Idle, StateLabel(AgentState.Idle), "z", StateRingColor(AgentState.Idle), StateRingDescription(AgentState.Idle)),
        new(AgentState.Thinking, StateLabel(AgentState.Thinking), "?", StateRingColor(AgentState.Thinking), StateRingDescription(AgentState.Thinking)),
        new(AgentState.Working, StateLabel(AgentState.Working), ">", StateRingColor(AgentState.Working), StateRingDescription(AgentState.Working)),
        new(AgentState.WaitingForApproval, StateLabel(AgentState.WaitingForApproval), "!", StateRingColor(AgentState.WaitingForApproval), StateRingDescription(AgentState.WaitingForApproval)),
        new(AgentState.Error, StateLabel(AgentState.Error), "x", StateRingColor(AgentState.Error), StateRingDescription(AgentState.Error)),
        new(AgentState.Done, StateLabel(AgentState.Done), "+", StateRingColor(AgentState.Done), StateRingDescription(AgentState.Done))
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
                ? string.Format(CultureInfo.CurrentCulture, UiText.Office.ApprovalPausedZero, time)
                : string.Format(CultureInfo.CurrentCulture, UiText.Office.ApprovalPausedCount, count, time),
            "offline" => count == 0
                ? string.Format(CultureInfo.CurrentCulture, UiText.Office.ApprovalOfflineZero, time)
                : string.Format(CultureInfo.CurrentCulture, UiText.Office.ApprovalOfflineCount, count, time),
            "live" => count switch
            {
                0 => UiText.Office.ApprovalNoTasks,
                1 => UiText.Office.ApprovalOne,
                _ => string.Format(CultureInfo.CurrentCulture, UiText.Office.ApprovalCount, count)
            },
            _ => UiText.Office.ApprovalNoRead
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

    public static string TaskStatusLabel(WorkItemStatus status) => UiText.Status.TaskLabel(status);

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
        "verified" => UiText.Status.Verified,
        "failed" => UiText.Status.VerifyFailed,
        _ => UiText.Status.NoVerify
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
        "live" => UiText.Status.Live,
        "paused" => UiText.Status.Paused,
        "offline" => UiText.Office.CanvasOffline,
        _ => UiText.Office.NoSnapshot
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

    /// <summary>The team heading count from the snapshot; the catalog owns the plural forms.</summary>
    public static string TeamCount(int busy, int total) => UiText.Office.TeamCount(busy, total);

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
