using AgentAtrium.Core.Domain;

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
