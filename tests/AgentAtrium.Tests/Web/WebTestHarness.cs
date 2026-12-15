using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.JSInterop;
using Microsoft.JSInterop.Infrastructure;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Bounded wait for asynchronous component state. Polls a condition with a hard deadline so a
/// broken refresh fails the test instead of hanging it; there is no unbounded sleep.
/// </summary>
internal static class BoundedWait
{
    public static async Task UntilAsync(
        Func<bool> condition,
        string description,
        int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;

        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException($"Timed out waiting for {description}.");
            }

            await Task.Delay(10);
        }
    }

    public static async Task UntilAsync(
        Func<Task<bool>> condition,
        string description,
        int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;

        while (!await condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException($"Timed out waiting for {description}.");
            }

            await Task.Delay(10);
        }
    }
}

internal sealed class TestWebHostEnvironment : IWebHostEnvironment
{
    public string ApplicationName { get; set; } = "AgentAtrium.Tests";
    public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    public string WebRootPath { get; set; } = string.Empty;
    public string EnvironmentName { get; set; } = "Development";
    public string ContentRootPath { get; set; } = string.Empty;
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}

internal sealed record JsCall(string Identifier, object?[]? Args);

/// <summary>
/// Records every JS interop call so a test can assert the office canvas contract (import, init,
/// update) without a browser. Only <c>import</c> is served, and it returns <see cref="Module"/>.
/// </summary>
internal sealed class FakeJSRuntime : IJSRuntime
{
    public FakeJSModule Module { get; } = new();

    /// <summary>Runtime-level calls such as <c>import</c>; module calls live on <see cref="Module"/>.</summary>
    public List<JsCall> RuntimeCalls { get; } = [];

    public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
        InvokeAsync<TValue>(identifier, CancellationToken.None, args);

    public ValueTask<TValue> InvokeAsync<TValue>(
        string identifier,
        CancellationToken cancellationToken,
        object?[]? args)
    {
        RuntimeCalls.Add(new JsCall(identifier, args));
        if (typeof(TValue) == typeof(IJSVoidResult))
        {
            return ValueTask.FromResult((TValue)(object)new FakeJsVoidResult());
        }

        return ValueTask.FromResult((TValue)(object)Module);
    }

    private sealed class FakeJsVoidResult : IJSVoidResult
    {
    }
}

internal sealed class FakeJSModule : IJSObjectReference
{
    private readonly object _gate = new();
    private readonly List<JsCall> _calls = [];

    /// <summary>Identifier that should throw <see cref="JSDisconnectedException"/>.</summary>
    public string? ThrowOnIdentifier { get; set; }

    /// <summary>Identifier that should block until <see cref="Gate"/> is released.</summary>
    public string? GateIdentifier { get; set; }

    /// <summary>Optional per-identifier return values for module calls other than import.</summary>
    public Dictionary<string, object?> Results { get; } = [];

    public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource GateEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool Disposed { get; private set; }

    public IReadOnlyList<JsCall> Calls
    {
        get
        {
            lock (_gate)
            {
                return _calls.ToArray();
            }
        }
    }

    public IReadOnlyList<JsCall> CallsFor(string identifier) =>
        Calls.Where(call => call.Identifier == identifier).ToArray();

    public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
        Record<TValue>(identifier, args);

    public ValueTask<TValue> InvokeAsync<TValue>(
        string identifier,
        CancellationToken cancellationToken,
        object?[]? args) =>
        Record<TValue>(identifier, args);

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }

    private async ValueTask<TValue> Record<TValue>(string identifier, object?[]? args)
    {
        lock (_gate)
        {
            _calls.Add(new JsCall(identifier, args));
        }

        if (GateIdentifier == identifier)
        {
            GateEntered.TrySetResult();
            await Gate.Task;
        }

        if (ThrowOnIdentifier == identifier)
        {
            throw new JSDisconnectedException("The circuit is gone.");
        }

        if (Results.TryGetValue(identifier, out var result))
        {
            return (TValue)result!;
        }

        return default(TValue)!;
    }
}

/// <summary>
/// A review service for rendering-only tests. The pages read review evidence from
/// <c>RunDetail</c>; the panel only calls this service when a human clicks a decision.
/// </summary>
internal sealed class StubReviewService : AgentAtrium.Web.Services.IReviewService
{
    public Task<AgentAtrium.Web.Models.ReviewView?> GetAsync(
        Guid runId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<AgentAtrium.Web.Models.ReviewView?>(null);

    public Task<AgentAtrium.Web.Models.ReviewDecisionResult> DecideAsync(
        Guid runId,
        AgentAtrium.Core.Reviews.ReviewDecisionKind decision,
        string actor,
        string? feedback = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(AgentAtrium.Web.Models.ReviewDecisionResult.Failure(
            AgentAtrium.Web.Models.ReviewDecisionError.InvalidState,
            "The review service is not exercised by this rendering test."));
}

/// <summary>An empty project directory for hosts that only render the board's project switcher.</summary>
internal sealed class EmptyProjectDirectory : AgentAtrium.Web.Services.IProjectDirectory
{
    public Task<IReadOnlyList<AgentAtrium.Web.Services.ProjectOption>> ListAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<AgentAtrium.Web.Services.ProjectOption>>([]);
}

/// <summary>
/// A lifecycle service for pages that render their dialogs but do not exercise a lifecycle
/// action. Every method is a typed refusal, so an accidental click can never touch the database.
/// </summary>
internal sealed class UnavailableLifecycleService : AgentAtrium.Web.Services.IProjectLifecycleService
{
    private const string Message = "The lifecycle service is not exercised by this rendering test.";

    public Task<AgentAtrium.Web.Models.ProjectArchiveResult> ArchiveAsync(
        Guid projectId,
        string actor,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(AgentAtrium.Web.Models.ProjectArchiveResult.Failure(
            AgentAtrium.Web.Models.ProjectLifecycleError.Conflict,
            Message));

    public Task<AgentAtrium.Web.Models.ProjectRestoreResult> RestoreAsync(
        Guid projectId,
        string actor,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(AgentAtrium.Web.Models.ProjectRestoreResult.Failure(
            AgentAtrium.Web.Models.ProjectLifecycleError.Conflict,
            Message));

    public Task<AgentAtrium.Web.Models.ProjectDeleteResult> DeleteAsync(
        Guid projectId,
        string actor,
        string confirmation,
        Guid? replacementProjectId = null,
        AgentAtrium.Web.Models.ProjectCleanupOptions? cleanupOptions = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(AgentAtrium.Web.Models.ProjectDeleteResult.Failure(
            AgentAtrium.Web.Models.ProjectLifecycleError.Conflict,
            Message));
}

/// <summary>A task service that never touches Postgres; rendering tests that only read the board.</summary>
internal sealed class StubTaskService : AgentAtrium.Web.Services.ITaskService
{
    public Task<AgentAtrium.Web.Services.TaskFormOptions> GetFormAsync(
        Guid projectId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new AgentAtrium.Web.Services.TaskFormOptions([]));

    public Task<AgentAtrium.Web.Services.TaskCreateResult> CreateAsync(
        Guid projectId,
        AgentAtrium.Web.Services.TaskCreateInput input,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(AgentAtrium.Web.Services.TaskCreateResult.Failed(
            "The task service is not exercised by this rendering test."));

    public Task<AgentAtrium.Web.Services.TaskReadResult?> GetAsync(
        Guid projectId,
        Guid taskId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<AgentAtrium.Web.Services.TaskReadResult?>(null);

    public Task<AgentAtrium.Web.Services.TaskPriorityResult> UpdatePriorityAsync(
        Guid projectId,
        Guid taskId,
        int priority,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new AgentAtrium.Web.Services.TaskPriorityResult(
            AgentAtrium.Web.Services.TaskPriorityOutcome.NotFound,
            null,
            "The task service is not exercised by this rendering test."));
}

/// <summary>A navigation manager that satisfies the project switcher without a browser.</summary>
internal sealed class StubNavigationManager : NavigationManager
{
    public StubNavigationManager(string? uri = null) =>
        Initialize("http://localhost/", uri ?? "http://localhost/");

    public List<string> Navigations { get; } = [];

    public List<bool> ForceLoads { get; } = [];

    protected override void NavigateToCore(string uri, bool forceLoad)
    {
        Navigations.Add(uri);
        ForceLoads.Add(forceLoad);
    }
}

/// <summary>An intake service that never persists; rendering tests that only open the modal.</summary>
internal sealed class StubTaskIntakeService : AgentAtrium.Web.Services.ITaskIntakeService
{
    public Task<AgentAtrium.Web.Services.IntakeResult> CreateAsync(
        Guid projectId,
        string message,
        IReadOnlyList<AgentAtrium.Web.Services.IntakeAttachment> attachments,
        decimal? budgetUsd = null,
        bool visualChange = false,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(AgentAtrium.Web.Services.IntakeResult.Failed(
            "The intake service is not exercised by this rendering test."));
}

/// <summary>
/// A read-only autonomy service for board tests that only render the surrounding page. It reports
/// no session, so the banner stays absent and the dialog's button remains reachable.
/// </summary>
internal sealed class StubAutonomySessionService : AgentAtrium.Web.Services.IAutonomySessionService
{
    public event Action? Changed
    {
        add { }
        remove { }
    }

    public Task<AgentAtrium.Web.Models.AutonomyBoardView?> GetBoardAsync(
        Guid projectId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<AgentAtrium.Web.Models.AutonomyBoardView?>(null);

    public Task<AgentAtrium.Web.Models.AutonomyActionResult> StartAsync(
        AgentAtrium.Web.Models.AutonomyStartInput input,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(AgentAtrium.Web.Models.AutonomyActionResult.Failure(
            "The autonomy service is not exercised by this rendering test.",
            [new AgentAtrium.Web.Models.AutonomyFieldError("project", "Not configured.")]));

    public Task<AgentAtrium.Web.Models.AutonomyActionResult> StopAsync(
        Guid projectId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(AgentAtrium.Web.Models.AutonomyActionResult.Failure(
            "The autonomy service is not exercised by this rendering test.",
            [new AgentAtrium.Web.Models.AutonomyFieldError("project", "Not configured.")]));

    public Task<AgentAtrium.Web.Models.AutonomySessionDetail?> GetSessionAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<AgentAtrium.Web.Models.AutonomySessionDetail?>(null);
}

/// <summary>A retry service that never touches the queue; rendering tests that never click Resolve.</summary>
internal sealed class StubTaskRetryService : AgentAtrium.Web.Services.ITaskRetryService
{
    public Task<AgentAtrium.Web.Services.TaskRetryResult> RetryBlockedAsync(
        Guid taskId,
        string? guidance = null,
        string actor = AgentAtrium.Web.Services.TaskRetryActors.Human,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(AgentAtrium.Web.Services.TaskRetryResult.Failed(
            taskId,
            "The retry service is not exercised by this rendering test."));

    public Task<AgentAtrium.Web.Services.TaskRetryResult> CancelBlockedAsync(
        Guid taskId,
        string actor = AgentAtrium.Web.Services.TaskRetryActors.Human,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(AgentAtrium.Web.Services.TaskRetryResult.Failed(
            taskId,
            "The cancel service is not exercised by this rendering test."));
}

/// <summary>
/// A remediation chat that never touches OpenCode. Board tests that only render the retry dialog
/// still need the service to resolve, and a test that does open the chat replaces this value.
/// </summary>
internal sealed class StubRemediationChatService : AgentAtrium.Web.Services.IRemediationChatService
{
    public Task<AgentAtrium.Web.Models.RemediationChatLookup> GetOrCreateAsync(
        Guid taskId,
        Guid projectId,
        AgentAtrium.Web.Services.FailureViewer viewer,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(AgentAtrium.Web.Models.RemediationChatLookup.NotFound());

    public Task<AgentAtrium.Web.Models.RemediationChatResult> StartNewAsync(
        Guid taskId,
        Guid projectId,
        AgentAtrium.Web.Services.FailureViewer viewer,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(AgentAtrium.Web.Models.RemediationChatResult.Failed(
            "The remediation chat service is not exercised by this rendering test."));

    public Task<AgentAtrium.Web.Models.RemediationChatResult> SendAsync(
        Guid chatId,
        Guid projectId,
        AgentAtrium.Web.Services.FailureViewer viewer,
        string message,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(AgentAtrium.Web.Models.RemediationChatResult.Failed(
            "The remediation chat service is not exercised by this rendering test."));

    public Task<AgentAtrium.Web.Models.RemediationChatResult> StopAsync(
        Guid chatId,
        Guid projectId,
        AgentAtrium.Web.Services.FailureViewer viewer,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(AgentAtrium.Web.Models.RemediationChatResult.Failed(
            "The remediation chat service is not exercised by this rendering test."));
}
