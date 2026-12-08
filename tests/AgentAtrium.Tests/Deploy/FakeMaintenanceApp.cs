using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Tests.Deploy;

/// <summary>
/// Loopback Kestrel host that answers the maintenance contract. It models the app process
/// identity so the Holly gate can prove a restart: the instance id changes only when the deploy
/// endpoint is called, and the status state is different before and after that call.
/// </summary>
internal sealed class FakeMaintenanceApp : IAsyncDisposable
{
    public const string OldInstanceId = "00000000-0000-0000-0000-000000000001";
    public const string NewInstanceId = "00000000-0000-0000-0000-000000000002";

    private readonly WebApplication _app;
    private readonly List<string> _calls = [];
    private bool _deployed;
    private bool _aborted;
    private long _statusBlackoutUntilUtcTicks;

    private FakeMaintenanceApp(
        WebApplication app,
        string drainState,
        string statusBefore,
        string statusAfter)
    {
        _app = app;
        DrainState = drainState;
        StatusBefore = statusBefore;
        StatusAfter = statusAfter;
    }

    public string DrainState { get; }
    public string StatusBefore { get; }
    public string StatusAfter { get; }
    public string BaseUrl { get; private set; } = string.Empty;

    private bool StatusBlackedOut =>
        Interlocked.Read(ref _statusBlackoutUntilUtcTicks) > DateTime.UtcNow.Ticks;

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
        ["ATRIUM_MAINTENANCE_TIMEOUT_SECONDS"] = Math.Max(1, (int)timeout.TotalSeconds).ToString(),
        ["ATRIUM_MAINTENANCE_RESUME_TIMEOUT_SECONDS"] = Math.Max(1, (int)timeout.TotalSeconds).ToString(),
        ["ATRIUM_MAINTENANCE_POLL_SECONDS"] = "1"
    };

    public static Task<FakeMaintenanceApp> StartAsync(string drainState, string statusState)
        => StartCoreAsync(drainState, statusState, statusState);

    public static Task<FakeMaintenanceApp> StartDeployScenarioAsync(
        string drainState,
        string statusBefore,
        string statusAfter)
        => StartCoreAsync(drainState, statusBefore, statusAfter);

    private static async Task<FakeMaintenanceApp> StartCoreAsync(
        string drainState,
        string statusBefore,
        string statusAfter)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Development"
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        var app = builder.Build();
        var fake = new FakeMaintenanceApp(app, drainState, statusBefore, statusAfter);

        // Models the window during a container restart when the old process has stopped accepting
        // connections and the new one is not listening yet. Kestrel aborts the connection, so curl
        // reports a transport failure (HTTP 000) exactly like an unreachable app.
        app.Use(async (context, next) =>
        {
            if (context.Request.Path == "/api/maintenance/status" && fake.StatusBlackedOut)
            {
                context.Abort();
                return;
            }

            await next();
        });

        app.MapPost("/api/maintenance/drain", () =>
        {
            fake.Record("POST /api/maintenance/drain");
            var ready = string.Equals(fake.DrainState, "Ready", StringComparison.Ordinal);
            return Results.Json(
                new
                {
                    state = fake.DrainState,
                    instanceId = OldInstanceId,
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
            var state = fake._deployed ? fake.StatusAfter : fake.StatusBefore;
            if (fake._aborted)
            {
                state = "Aborted";
            }

            var claimsBlocked = state is not ("Resumed" or "Idle" or "Aborted");
            return Results.Json(new
            {
                state,
                instanceId = fake._deployed ? NewInstanceId : OldInstanceId,
                claimsBlocked,
                activeRunCount = 0,
                reviewerSessionCount = 0,
                message = "status"
            });
        });

        app.MapPost("/api/maintenance/abort", () =>
        {
            fake.Record("POST /api/maintenance/abort");
            fake._aborted = true;
            return Results.Json(new
            {
                state = "Aborted",
                instanceId = fake._deployed ? NewInstanceId : OldInstanceId,
                claimsBlocked = false,
                activeRunCount = 1,
                reviewerSessionCount = 0,
                message = "Deploy aborted; loops resumed."
            });
        });

        app.MapPost("/api/maintenance/resume", () =>
        {
            fake.Record("POST /api/maintenance/resume");
            fake._deployed = true;
            return Results.Json(new
            {
                state = "Resumed",
                instanceId = NewInstanceId,
                claimsBlocked = false,
                activeRunCount = 0,
                reviewerSessionCount = 0,
                message = "Deploy resumed the loops."
            });
        });

        app.MapPost("/deploy-flip", () =>
        {
            fake.Record("POST /deploy-flip");
            fake._deployed = true;
            return Results.Accepted();
        });

        app.MapPost("/komodo", () =>
        {
            fake.Record("POST /komodo");
            fake._deployed = true;
            return Results.StatusCode(StatusCodes.Status202Accepted);
        });

        app.MapPost("/blackout", (HttpRequest request) =>
        {
            fake.Record("POST /blackout");
            var raw = request.Query["seconds"].ToString();
            if (double.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
                && seconds > 0)
            {
                Interlocked.Exchange(
                    ref fake._statusBlackoutUntilUtcTicks,
                    DateTime.UtcNow.AddSeconds(seconds).Ticks);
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
