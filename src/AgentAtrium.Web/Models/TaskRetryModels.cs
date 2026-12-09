namespace AgentAtrium.Web.Models;

/// <summary>
/// A human retry request from the needs-attention panel. <see cref="Guidance"/> is optional: null
/// or blank keeps the previous retry behavior, while a note is persisted with the task and injected
/// into the next run prompt as advice only.
/// </summary>
public sealed record RetryTaskRequest(TaskCard Task, string? Guidance);
