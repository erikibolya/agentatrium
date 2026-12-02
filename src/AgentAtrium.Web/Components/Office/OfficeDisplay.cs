using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Models;

namespace AgentAtrium.Web.Components.Office;

/// <summary>
/// Labels and Tailwind tone classes shared by the office sidebar. The canvas keeps its own pixel
/// palette in <c>office-pixel.ts</c>; these classes are only for the HTML chrome around it.
/// Cyan is the brand and selection accent, lime means working/healthy, pink covers review and
/// thinking, amber needs a human and red is a failure.
/// </summary>
public static class OfficeDisplay
{
    public const string Missing = "—";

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

    public static string StateDot(AgentState state) => state switch
    {
        AgentState.Working => "bg-[#a3e635]",
        AgentState.Thinking => "bg-[#f472b6]",
        AgentState.WaitingForApproval => "bg-[#fbbf24]",
        AgentState.Error => "bg-[#f87171]",
        AgentState.Done => "bg-[#34d399]",
        AgentState.Offline => "bg-[#475569]",
        _ => "bg-[#94a3b8]"
    };

    public static string StateChip(AgentState state) => state switch
    {
        AgentState.Working => "border-[#a3e635]/30 bg-[#a3e635]/10 text-[#d9f99d]",
        AgentState.Thinking => "border-[#f472b6]/30 bg-[#f472b6]/10 text-[#fbcfe8]",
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
