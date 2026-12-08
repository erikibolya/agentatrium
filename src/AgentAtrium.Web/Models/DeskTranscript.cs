using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Web.Localization;

namespace AgentAtrium.Web.Models;

/// <summary>
/// The honest read state of one agent's desk transcript. A state is always derived from a
/// persisted run and OpenCode's actual answer; no state carries invented messages.
/// </summary>
public enum DeskTranscriptState
{
    /// <summary>The persisted run and OpenCode session were both found and read.</summary>
    Ready,

    /// <summary>The agent has no active persisted run.</summary>
    NoRun,

    /// <summary>The active run has no session id, or OpenCode no longer knows that session.</summary>
    NoSession,

    /// <summary>OpenCode could not be reached while reading the transcript.</summary>
    Unavailable,

    /// <summary>OpenCode answered with a malformed or unexpected transcript.</summary>
    Error
}

/// <summary>One normalized transcript message shown on the desk monitor.</summary>
public sealed record DeskTranscriptMessage(
    string Id,
    OpenCodeTranscriptRole Role,
    string? Text,
    DateTimeOffset? CreatedAt,
    IReadOnlyList<DeskTranscriptPart> Parts,
    string? Outcome = null);

/// <summary>
/// One normalized message part. Tool status is the status the server reported. Image parts are
/// available only when a real URL or path was present; otherwise <see cref="Detail"/> explains
/// that the image is unavailable instead of rendering a fabricated placeholder.
/// </summary>
public sealed record DeskTranscriptPart(
    OpenCodeTranscriptPartKind Kind,
    string? Text = null,
    string? Name = null,
    string? Status = null,
    string? Url = null,
    string? Path = null,
    bool IsAvailable = true,
    string? Detail = null);

/// <summary>
/// The desk read model for one agent: the newest active persisted run, its OpenCode session and
/// the normalized transcript. Run metadata is present even when the session itself is missing.
/// </summary>
public sealed record DeskTranscript(
    Guid AgentId,
    DeskTranscriptState State,
    Guid? RunId = null,
    int? Attempt = null,
    RunStatus? RunStatus = null,
    string? TaskTitle = null,
    string? SessionId = null,
    DateTimeOffset? StartedAt = null,
    DateTimeOffset? EndedAt = null,
    IReadOnlyList<DeskTranscriptMessage>? Messages = null,
    string? Message = null,
    DateTimeOffset? LoadedAt = null)
{
    public IReadOnlyList<DeskTranscriptMessage> Entries => Messages ?? [];

    public bool HasSession => !string.IsNullOrWhiteSpace(SessionId);

    public bool IsLive => State == DeskTranscriptState.Ready;

    public static DeskTranscript NoRun(Guid agentId, string message) =>
        new(agentId, DeskTranscriptState.NoRun, Message: message);

    public static DeskTranscript NoSession(
        Guid agentId,
        Guid runId,
        int attempt,
        RunStatus runStatus,
        string? taskTitle,
        DateTimeOffset startedAt,
        DateTimeOffset? endedAt,
        string? sessionId,
        string message) => new(
        agentId,
        DeskTranscriptState.NoSession,
        runId,
        attempt,
        runStatus,
        taskTitle,
        sessionId,
        startedAt,
        endedAt,
        Message: message);
}

/// <summary>
/// A safe image source label for the view. Only a real http(s) URL or an inline data image is
/// renderable as an image element; a filesystem path is shown as a path, not as broken markup.
/// </summary>
public static class DeskTranscriptDisplay
{
    public const string Missing = "—";

    public static bool IsRenderableImageUrl(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
         value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
         value.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase));

    public static string Timestamp(DateTimeOffset? value) => value is null
        ? Missing
        : value.Value.ToLocalTime().ToString("HH:mm:ss");

    public static string RoleLabel(OpenCodeTranscriptRole role) => role switch
    {
        OpenCodeTranscriptRole.User => UiText.Desk.TranscriptUser,
        OpenCodeTranscriptRole.Assistant => UiText.Desk.TranscriptAgent,
        OpenCodeTranscriptRole.System => UiText.Desk.TranscriptSystem,
        OpenCodeTranscriptRole.Tool => UiText.Desk.TranscriptTool,
        _ => UiText.Desk.TranscriptMessage
    };

    public static string RoleChip(OpenCodeTranscriptRole role) => role switch
    {
        OpenCodeTranscriptRole.User => "border-sky-300/30 bg-sky-300/10 text-sky-200",
        OpenCodeTranscriptRole.Assistant => "border-lime-300/30 bg-lime-300/10 text-lime-200",
        OpenCodeTranscriptRole.System => "border-white/10 bg-white/[0.04] text-slate-400",
        OpenCodeTranscriptRole.Tool => "border-violet-300/30 bg-violet-300/10 text-violet-200",
        _ => "border-white/10 bg-white/[0.04] text-slate-400"
    };

    public static string PartLabel(OpenCodeTranscriptPartKind kind) => kind switch
    {
        OpenCodeTranscriptPartKind.Reasoning => UiText.Desk.PartThinking,
        OpenCodeTranscriptPartKind.Tool => UiText.Desk.PartToolCall,
        OpenCodeTranscriptPartKind.Image => UiText.Desk.PartGeneratedImage,
        OpenCodeTranscriptPartKind.Error => UiText.Status.Error,
        _ => UiText.Desk.TranscriptMessage
    };

    public static string ToolTone(string? status) => status?.ToLowerInvariant() switch
    {
        "completed" or "success" or "succeeded" => "border-emerald-300/30 bg-emerald-300/10 text-emerald-200",
        "running" or "pending" or "started" => "border-amber-300/30 bg-amber-300/10 text-amber-200",
        "error" or "failed" or "cancelled" or "interrupted" => "border-red-300/30 bg-red-300/10 text-red-200",
        _ => "border-white/10 bg-white/[0.04] text-slate-400"
    };

    public static string ToolStatus(string? status) =>
        string.IsNullOrWhiteSpace(status) ? UiText.Desk.ToolStatusUnknown : status;
}
