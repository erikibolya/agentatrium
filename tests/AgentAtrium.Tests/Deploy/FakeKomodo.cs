using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Tests.Deploy;

/// <summary>
/// Loopback Komodo Core API fake for the single-deployer guard. It models the two calls
/// <c>deploy/komodo/komodo-schedule.sh</c> makes: reading the Global Auto Update procedure and
/// writing <c>schedule_enabled=false</c>. A test can reject the write to prove the gate refuses to
/// deploy while a second deployer may be scheduled.
/// </summary>
internal sealed class FakeKomodo : IAsyncDisposable
{
    public const string ProcedureId = "global-auto-update";

    private readonly WebApplication _app;
    private readonly List<string> _calls = [];
    private volatile bool _scheduleEnabled;
    private volatile bool _rejectWrites;

    private FakeKomodo(WebApplication app, bool scheduleEnabled)
    {
        _app = app;
        _scheduleEnabled = scheduleEnabled;
    }

    public string BaseUrl { get; private set; } = string.Empty;
    public bool ScheduleEnabled => _scheduleEnabled;
    public string? LastApiKey { get; private set; }
    public string? LastApiSecret { get; private set; }
    public string? LastUpdateBody { get; private set; }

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

    public static Task<FakeKomodo> StartAsync(bool scheduleEnabled = true)
        => StartCoreAsync(scheduleEnabled);

    public void EnableSchedule() => _scheduleEnabled = true;

    public void RejectWrites() => _rejectWrites = true;

    private static async Task<FakeKomodo> StartCoreAsync(bool scheduleEnabled)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Development"
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        var app = builder.Build();
        var fake = new FakeKomodo(app, scheduleEnabled);

        app.MapPost("/read/GetProcedure", async (HttpRequest request) =>
        {
            fake.Record("POST /read/GetProcedure");
            await using var stream = new MemoryStream();
            await request.Body.CopyToAsync(stream);
            var body = System.Text.Encoding.UTF8.GetString(stream.ToArray());
            if (!body.Contains("\"procedure\"", StringComparison.Ordinal))
            {
                return Results.Json(new { error = "missing procedure" }, statusCode: 400);
            }

            return Results.Text(fake.ProcedureJson(), "application/json");
        });

        app.MapPost("/write/UpdateProcedure", async (HttpRequest request) =>
        {
            fake.Record("POST /write/UpdateProcedure");
            fake.LastApiKey = request.Headers["X-Api-Key"].ToString();
            fake.LastApiSecret = request.Headers["X-Api-Secret"].ToString();

            await using var stream = new MemoryStream();
            await request.Body.CopyToAsync(stream);
            var body = System.Text.Encoding.UTF8.GetString(stream.ToArray());
            fake.LastUpdateBody = body;

            if (fake._rejectWrites)
            {
                return Results.Json(
                    new { error = "user is not permitted to update this procedure" },
                    statusCode: 403);
            }

            var json = JsonNode.Parse(body)!.AsObject();
            var id = json["id"]?.GetValue<string>();
            var scheduleEnabled = json["config"]?["schedule_enabled"]?.GetValue<bool>();
            if (id != ProcedureId || scheduleEnabled is not false)
            {
                return Results.Json(new { error = "invalid update" }, statusCode: 400);
            }

            fake._scheduleEnabled = false;
            return Results.Text(fake.ProcedureJson(), "application/json");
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

    private string ProcedureJson()
        => "{\"id\":\"" + ProcedureId
           + "\",\"name\":\"Global Auto Update\",\"config\":{\"schedule\":\"Every 15 minutes\","
           + "\"schedule_enabled\":" + (_scheduleEnabled ? "true" : "false") + "}}";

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
