using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Tests.Deploy;

/// <summary>
/// Loopback Kestrel host that reproduces the real maintenance endpoint semantics the Holly gate
/// depends on:
/// <list type="bullet">
/// <item><c>Idle</c> (no drain row yet) reports <c>instanceId: null</c>.</item>
/// <item><c>instanceId</c> is the id of the process that created the drain row. It never changes on
/// a restart, because the app never rewrites the drain row's creator.</item>
/// <item>A restarted process recovers the drain and reports <c>state=Resumed</c> with
/// <c>resumedBy=startup</c> and <c>claimsBlocked=false</c>. Only startup recovery writes
/// <c>startup</c>; an explicit resume writes the caller's actor.</item>
/// </list>
/// The fake therefore cannot prove a restart by a changed <c>instanceId</c> (the real API does not
/// offer one today); the restart proof is the startup-recovery marker.
/// </summary>
internal sealed class FakeMaintenanceApp : IAsyncDisposable
{
    public const string OldInstanceId = "00000000-0000-0000-0000-000000000001";
    public const string StartupResumedBy = "startup";

    private readonly WebApplication _app;
    private readonly List<string> _calls = [];
    private readonly bool _restartResumes;
    private readonly string _postRestartState;
    private bool _drainCreated;
    private string _drainState;
    private string _rowState = "Idle";
    private string? _resumedBy;
    private bool _restarted;
    private bool _aborted;
    private long _statusBlackoutsRemaining;

    private FakeMaintenanceApp(
        WebApplication app,
        string drainState,
        string? existingRowState,
        bool restartResumes,
        string postRestartState)
    {
        _app = app;
        _drainState = drainState;
        _restartResumes = restartResumes;
        _postRestartState = postRestartState;

        if (existingRowState is not null)
        {
            _drainCreated = true;
            _rowState = existingRowState;
            if (string.Equals(existingRowState, "Resumed", StringComparison.Ordinal))
            {
                _resumedBy = StartupResumedBy;
            }
        }
    }

    /// <summary>The state a new <c>POST /api/maintenance/drain</c> returns.</summary>
    public string DrainState
    {
        get => _drainState;
        set => _drainState = value;
    }

    public string BaseUrl { get; private set; } = string.Empty;

    /// <summary>Whether the fake schema readiness probe reports a current migration set.</summary>
    public bool Ready { get; set; } = true;

    private bool StatusBlackedOut => Interlocked.Read(ref _statusBlackoutsRemaining) > 0;

    public IReadOnlyList<string> Calls
    {
        get
        {
            lock (_calls)
            {
                return _calls.ToArray();
            }
        }
    }

    public IReadOnlyDictionary<string, string> Environment(TimeSpan timeout) => new Dictionary<string, string>
    {
        ["ATRIUM_MAINTENANCE_URL"] = BaseUrl,
        ["ATRIUM_MAINTENANCE_ENABLED"] = "true",
        ["ATRIUM_MAINTENANCE_DRAINED"] = "0",
        ["ATRIUM_MAINTENANCE_ACTOR"] = "deploy-gate-test",
        ["ATRIUM_MAINTENANCE_KEY"] = "deploy-gate-test-key",
        ["ATRIUM_MAINTENANCE_TIMEOUT_SECONDS"] = Math.Max(1, (int)timeout.TotalSeconds).ToString(),
        ["ATRIUM_MAINTENANCE_RESUME_TIMEOUT_SECONDS"] = Math.Max(1, (int)timeout.TotalSeconds).ToString(),
        ["ATRIUM_MAINTENANCE_POLL_SECONDS"] = "1"
    };

    /// <summary>A fresh app with no drain row yet; status is <c>Idle</c> with no instance id.</summary>
    public static Task<FakeMaintenanceApp> StartFreshAsync(string drainState)
        => StartCoreAsync(drainState, existingRowState: null, restartResumes: true, postRestartState: "Resumed");

    /// <summary>
    /// An app whose newest drain row already exists in <paramref name="statusState"/>. A
    /// <c>Resumed</c> row carries <c>resumedBy=startup</c>, matching a previous startup recovery.
    /// </summary>
    public static Task<FakeMaintenanceApp> StartAsync(string drainState, string statusState)
        => StartCoreAsync(drainState, statusState, restartResumes: true, postRestartState: "Resumed");

    /// <summary>
    /// A fresh app that can drain. After <c>/deploy-flip</c> (a restart), it reports
    /// <c>Resumed</c>/<c>resumedBy=startup</c> when <paramref name="statusAfter"/> is
    /// <c>Resumed</c>; otherwise it reports that state without a startup recovery, modelling a new
    /// container that did not reopen the gate.
    /// </summary>
    public static Task<FakeMaintenanceApp> StartDeployScenarioAsync(
        string drainState,
        string statusBefore,
        string statusAfter)
    {
        _ = statusBefore;
        return StartCoreAsync(
            drainState,
            existingRowState: null,
            restartResumes: string.Equals(statusAfter, "Resumed", StringComparison.Ordinal),
            postRestartState: statusAfter);
    }

    private static async Task<FakeMaintenanceApp> StartCoreAsync(
        string drainState,
        string? existingRowState,
        bool restartResumes,
        string postRestartState)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Development"
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        var app = builder.Build();
        var fake = new FakeMaintenanceApp(
            app,
            drainState,
            existingRowState,
            restartResumes,
            postRestartState);

        // Models the window during a container restart when the old process has stopped accepting
        // connections and the new one is not listening yet. Kestrel aborts the connection, so curl
        // reports a transport failure (HTTP 000) exactly like an unreachable app. The window is
        // counted in status polls, not wall-clock time: a fixed duration can expire before a loaded
        // runner's first poll, which made the deploy-gate test flaky instead of deterministic.
        app.Use(async (context, next) =>
        {
            if (context.Request.Path == "/api/maintenance/status" && fake.StatusBlackedOut)
            {
                fake.Record("GET /api/maintenance/status (blackout)");
                Interlocked.Decrement(ref fake._statusBlackoutsRemaining);
                context.Abort();
                return;
            }

            await next();
        });

        app.MapPost("/api/maintenance/drain", (HttpContext http) =>
        {
            fake.Record("POST /api/maintenance/drain");
            // The real API returns 401 without the deployment key; record what the script sent so a
            // regression that stops sending it is visible here too.
            fake.Record("key:" + http.Request.Headers["X-Atrium-Maintenance-Key"].ToString());

            // A new drain is a new row. The creator is the currently running process, which is the
            // old process for a deploy; a restart never rewrites it.
            fake._drainCreated = true;
            fake._rowState = fake._drainState;
            fake._resumedBy = null;
            fake._restarted = false;
            fake._aborted = false;

            var ready = string.Equals(fake._drainState, "Ready", StringComparison.Ordinal);
            return Results.Json(
                new
                {
                    state = fake._drainState,
                    instanceId = OldInstanceId,
                    resumedBy = (string?)null,
                    claimsBlocked = !ready,
                    activeRunCount = ready ? 0 : 1,
                    reviewerSessionCount = 0,
                    message = ready
                        ? "No active run or reviewer session remains."
                        : "Drain timed out with one active run."
                },
                statusCode: ready ? StatusCodes.Status200OK : StatusCodes.Status409Conflict);
        });

        app.MapGet("/api/maintenance/status", () =>
        {
            fake.Record("GET /api/maintenance/status");
            return Results.Json(fake.StatusBody());
        });

        app.MapGet("/api/health/ready", () =>
        {
            fake.Record("GET /api/health/ready");
            return fake.Ready
                ? Results.Json(new { status = "ok", database = "ok", migrations = 46, pending = 0 })
                : Results.Json(
                    new { status = "migrations-pending", database = "ok", migrations = 45, pending = 1 },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
        });

        app.MapPost("/api/maintenance/abort", () =>
        {
            fake.Record("POST /api/maintenance/abort");
            fake._aborted = true;
            fake._restarted = false;
            return Results.Json(fake.StatusBody(abortedActor: "deploy-gate-test"));
        });

        app.MapPost("/api/maintenance/resume", () =>
        {
            fake.Record("POST /api/maintenance/resume");
            fake._aborted = false;
            fake._restarted = false;
            fake._drainCreated = true;
            fake._rowState = "Resumed";
            // An explicit resume is not the startup-recovery marker the gate requires.
            fake._resumedBy = "deploy-gate-test";
            return Results.Json(fake.StatusBody());
        });

        app.MapPost("/deploy-flip", () =>
        {
            fake.Record("POST /deploy-flip");
            fake._restarted = true;
            return Results.Accepted();
        });

        app.MapPost("/komodo", () =>
        {
            fake.Record("POST /komodo");
            fake._restarted = true;
            return Results.StatusCode(StatusCodes.Status202Accepted);
        });

        app.MapPost("/blackout", (HttpRequest request) =>
        {
            fake.Record("POST /blackout");
            var raw = request.Query["polls"].ToString();
            if (int.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture, out var polls)
                && polls > 0)
            {
                Interlocked.Exchange(ref fake._statusBlackoutsRemaining, polls);
            }

            return Results.Ok();
        });

        await app.StartAsync();
        var address = app.Services
            .GetRequiredService<IServer>()
            .Features
            .Get<IServerAddressesFeature>()!
            .Addresses
            .Single();
        fake.BaseUrl = new Uri(address).GetLeftPart(UriPartial.Authority);
        return fake;
    }

    private object StatusBody(string? abortedActor = null)
    {
        if (!_drainCreated)
        {
            // The real status endpoint reports Idle with no drain row and no instance id.
            return new
            {
                state = "Idle",
                instanceId = (string?)null,
                resumedBy = (string?)null,
                claimsBlocked = false,
                activeRunCount = 0,
                reviewerSessionCount = 0,
                message = "No deployment drain is active."
            };
        }

        string state;
        string? resumedBy;
        if (_aborted)
        {
            state = "Aborted";
            resumedBy = abortedActor;
        }
        else if (_restarted && _restartResumes)
        {
            state = "Resumed";
            resumedBy = StartupResumedBy;
        }
        else if (_restarted)
        {
            // A restart that did not recover the drain: still the drained state, no startup marker.
            state = _postRestartState;
            resumedBy = null;
        }
        else
        {
            state = _rowState;
            resumedBy = _resumedBy;
        }

        var claimsBlocked = state is not ("Resumed" or "Idle" or "Aborted");
        return new
        {
            state,
            // The drain row's creator. It does not change on a restart.
            instanceId = OldInstanceId,
            resumedBy,
            claimsBlocked,
            activeRunCount = 0,
            reviewerSessionCount = 0,
            message = "status"
        };
    }

    private void Record(string call)
    {
        lock (_calls)
        {
            _calls.Add(call);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
