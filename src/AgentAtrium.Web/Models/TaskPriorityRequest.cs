namespace AgentAtrium.Web.Models;

/// <summary>
/// A priority change requested by a board control. The page performs the service call so one
/// refresh, one status message and one selected task are shared by every row and the sidebar.
/// </summary>
public sealed record TaskPriorityRequest(Guid TaskId, int Priority);
