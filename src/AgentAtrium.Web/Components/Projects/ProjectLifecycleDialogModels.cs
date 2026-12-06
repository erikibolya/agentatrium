using AgentAtrium.Web.Models;

namespace AgentAtrium.Web.Components.Projects;

/// <summary>Which confirmation the shared lifecycle dialog is showing.</summary>
public enum ProjectLifecycleDialogAction
{
    Archive,
    Delete,
    Restore
}

/// <summary>The successful outcome of one confirmed lifecycle action.</summary>
public sealed record ProjectLifecycleDialogOutcome(
    ProjectLifecycleDialogAction Action,
    ProjectLifecycleError Error,
    string? Message,
    Guid? ReplacementProjectId);
