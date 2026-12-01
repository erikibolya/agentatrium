using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Models;

namespace AgentAtrium.Web.Components.Office;

/// <summary>
/// Labels and Tailwind tone classes shared by the office sidebar. The canvas keeps its own pixel
/// palette in <c>office-pixel.ts</c>; these classes are only for the HTML chrome around it.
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
        AgentState.Working => "bg-lime-300",
        AgentState.Thinking => "bg-violet-300",
        AgentState.WaitingForApproval => "bg-amber-300",
        AgentState.Error => "bg-red-300",
        AgentState.Done => "bg-emerald-300",
        AgentState.Offline => "bg-slate-600",
        _ => "bg-slate-500"
    };

    public static string StateChip(AgentState state) => state switch
    {
        AgentState.Working => "border-lime-300/30 bg-lime-300/10 text-lime-200",
        AgentState.Thinking => "border-violet-300/30 bg-violet-300/10 text-violet-200",
        AgentState.WaitingForApproval => "border-amber-300/30 bg-amber-300/10 text-amber-200",
        AgentState.Error => "border-red-300/30 bg-red-300/10 text-red-200",
        AgentState.Done => "border-emerald-300/30 bg-emerald-300/10 text-emerald-200",
        AgentState.Offline => "border-white/10 bg-white/[0.03] text-slate-500",
        _ => "border-white/10 bg-white/[0.03] text-slate-300"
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
        WorkItemStatus.Ready => "bg-sky-300",
        WorkItemStatus.Running => "bg-lime-300",
        WorkItemStatus.Review => "bg-violet-300",
        WorkItemStatus.Blocked => "bg-red-300",
        WorkItemStatus.Done => "bg-emerald-300",
        WorkItemStatus.Cancelled => "bg-slate-600",
        _ => "bg-slate-500"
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
        "verified" => "border-emerald-300/30 bg-emerald-300/10 text-emerald-200",
        "failed" => "border-red-300/30 bg-red-300/10 text-red-200",
        _ => "border-white/10 bg-white/5 text-slate-400"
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
        "live" => "bg-lime-300",
        "paused" => "bg-amber-300",
        "offline" => "bg-red-300",
        _ => "bg-slate-500"
    };

    public static string LiveChip(string? state) => state switch
    {
        "live" => "border-lime-300/25 bg-lime-300/[0.06] text-lime-200",
        "paused" => "border-amber-300/30 bg-amber-300/10 text-amber-200",
        "offline" => "border-red-300/30 bg-red-300/10 text-red-200",
        _ => "border-white/10 bg-white/[0.03] text-slate-400"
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
