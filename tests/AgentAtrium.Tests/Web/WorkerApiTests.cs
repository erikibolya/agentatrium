using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Api;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Tests.Web;

/// <summary>Worker registry HTTP surface on a real loopback Kestrel host.</summary>
[Collection(DatabaseCollection.Name)]
public sealed class WorkerApiTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task CreateHeartbeatListAndRevoke_RoundTripThroughTheApi()
    {
        await using var host = await WorkerApiHost.StartAsync(Database);

        var createdResponse = await host.Client.PostAsJsonAsync(
            "/api/workers",
            new WorkerCreateRequest("erik-pc"));
        createdResponse.EnsureSuccessStatusCode();
        var created = await createdResponse.Content.ReadFromJsonAsync<WorkerCreateResponse>();
        Assert.NotNull(created);
        Assert.False(string.IsNullOrWhiteSpace(created!.Token));
        Assert.Equal("erik-pc", created.Worker.Name);

        var request = new HttpRequestMessage(HttpMethod.Post, "/api/worker/heartbeat")
        {
            Content = JsonContent.Create(new WorkerHeartbeatRequest(
                "ERIK-PC",
                "Windows 11",
                "0.1.0",
                [new WorkerRepositoryInfo("AgentAtrium", "AgentAtrium", @"D:\dev\AgentAtrium")]))
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", created.Token);
        var beat = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, beat.StatusCode);
        var heartbeat = await beat.Content.ReadFromJsonAsync<WorkerHeartbeatResponse>();
        Assert.NotNull(heartbeat);
        Assert.Equal(created.Worker.Id, heartbeat!.WorkerId);

        var list = await host.Client.GetFromJsonAsync<WorkerView[]>("/api/workers");
        Assert.NotNull(list);
        var worker = Assert.Single(list!);
        Assert.True(worker.Online);
        Assert.Equal("ERIK-PC", worker.MachineName);
        Assert.Equal("AgentAtrium", Assert.Single(worker.Repositories).Key);
        var raw = await host.Client.GetStringAsync("/api/workers");
        Assert.DoesNotContain(created.Token, raw, StringComparison.Ordinal);

        var revoke = await host.Client.PostAsync($"/api/workers/{worker.Id}/revoke", null);
        Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);

        var afterRevoke = new HttpRequestMessage(HttpMethod.Post, "/api/worker/heartbeat")
        {
            Content = JsonContent.Create(new WorkerHeartbeatRequest(null, null, null, []))
        };
        afterRevoke.Headers.Authorization = new AuthenticationHeaderValue("Bearer", created.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client.SendAsync(afterRevoke)).StatusCode);
    }

    [Fact]
    public async Task RevokedWorker_CannotClaimAPendingCommandAndTheCommandFails()
    {
        await using var host = await WorkerApiHost.StartAsync(Database);
        var created = await host.Client.PostAsJsonAsync(
            "/api/workers",
            new WorkerCreateRequest("erik-pc"));
        created.EnsureSuccessStatusCode();
        var worker = (await created.Content.ReadFromJsonAsync<WorkerCreateResponse>())!;

        var heartbeat = new HttpRequestMessage(HttpMethod.Post, "/api/worker/heartbeat")
        {
            Content = JsonContent.Create(new WorkerHeartbeatRequest("PC", "Windows", "0.1.0", []))
        };
        heartbeat.Headers.Authorization = new AuthenticationHeaderValue("Bearer", worker.Token);
        Assert.Equal(HttpStatusCode.OK, (await host.Client.SendAsync(heartbeat)).StatusCode);

        var commandId = Guid.CreateVersion7();
        await using (var db = Database.CreateDbContext())
        {
            var now = DateTimeOffset.UtcNow;
            db.WorkerCommands.Add(new WorkerCommand
            {
                Id = commandId,
                WorkerId = worker.Worker.Id,
                Kind = "test.echo",
                PayloadJson = "{}",
                Status = WorkerCommandStatus.Pending,
                CreatedAt = now,
                ExpiresAt = now.AddMinutes(10)
            });
            await db.SaveChangesAsync();
        }

        var revoke = await host.Client.PostAsync($"/api/workers/{worker.Worker.Id}/revoke", null);
        Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);

        var next = new HttpRequestMessage(HttpMethod.Post, "/api/worker/commands/next");
        next.Headers.Authorization = new AuthenticationHeaderValue("Bearer", worker.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client.SendAsync(next)).StatusCode);

        var me = new HttpRequestMessage(HttpMethod.Get, "/api/worker/me");
        me.Headers.Authorization = new AuthenticationHeaderValue("Bearer", worker.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client.SendAsync(me)).StatusCode);

        var complete = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/worker/commands/{commandId}/complete")
        {
            Content = JsonContent.Create(new WorkerCommandResultRequest(true, """{"ok":true}""", null))
        };
        complete.Headers.Authorization = new AuthenticationHeaderValue("Bearer", worker.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client.SendAsync(complete)).StatusCode);

        await using var after = Database.CreateDbContext();
        var row = await after.WorkerCommands.AsNoTracking().SingleAsync(command => command.Id == commandId);
        Assert.Equal(WorkerCommandStatus.Failed, row.Status);
        Assert.Equal(WorkerCommandFailureReason.WorkerRevoked, row.FailureReason);
        Assert.Contains("revoked", row.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CommandQueue_NextAndComplete_ReturnTheWorkerResult()
    {
        await using var host = await WorkerApiHost.StartAsync(Database);
        var created = await host.Client.PostAsJsonAsync(
            "/api/workers",
            new WorkerCreateRequest("erik-pc"));
        created.EnsureSuccessStatusCode();
        var worker = (await created.Content.ReadFromJsonAsync<WorkerCreateResponse>())!;

        var heartbeat = new HttpRequestMessage(HttpMethod.Post, "/api/worker/heartbeat")
        {
            Content = JsonContent.Create(new WorkerHeartbeatRequest("PC", "Windows", "0.1.0", []))
        };
        heartbeat.Headers.Authorization = new AuthenticationHeaderValue("Bearer", worker.Token);
        Assert.Equal(HttpStatusCode.OK, (await host.Client.SendAsync(heartbeat)).StatusCode);

        var commands = host.Services.GetRequiredService<WorkerCommandService>();
        var wait = commands.EnqueueAndWaitAsync(
            worker.Worker.Id,
            "opencode.diff",
            new { sessionId = "ses_test" },
            TimeSpan.FromSeconds(10));

        WorkerCommandView? command = null;
        for (var attempt = 0; attempt < 100 && command is null; attempt++)
        {
            var next = new HttpRequestMessage(HttpMethod.Post, "/api/worker/commands/next");
            next.Headers.Authorization = new AuthenticationHeaderValue("Bearer", worker.Token);
            var response = await host.Client.SendAsync(next);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                command = await response.Content.ReadFromJsonAsync<WorkerCommandView>();
            }
            else
            {
                await Task.Delay(20);
            }
        }

        Assert.NotNull(command);
        var complete = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/worker/commands/{command!.Id}/complete")
        {
            Content = JsonContent.Create(new WorkerCommandResultRequest(
                true,
                """{"files":[]}""",
                null))
        };
        complete.Headers.Authorization = new AuthenticationHeaderValue("Bearer", worker.Token);
        var completed = await host.Client.SendAsync(complete);
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        var completion = await completed.Content.ReadFromJsonAsync<WorkerCommandCompletionResult>();
        Assert.NotNull(completion);
        Assert.Equal(WorkerCommandCompletionOutcome.Applied, completion!.Outcome);
        Assert.Equal(WorkerCommandStatus.Completed, completion.Status);
        Assert.Equal("""{"files": []}""", await wait);

        // A lost response means the worker retries the same result. The server must answer with a
        // success ack, not the bare 404 that looked like a rejection before this fix.
        var duplicate = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/worker/commands/{command.Id}/complete")
        {
            Content = JsonContent.Create(new WorkerCommandResultRequest(
                true,
                """{"files":[]}""",
                null))
        };
        duplicate.Headers.Authorization = new AuthenticationHeaderValue("Bearer", worker.Token);
        var duplicateResponse = await host.Client.SendAsync(duplicate);
        Assert.Equal(HttpStatusCode.OK, duplicateResponse.StatusCode);
        var duplicateCompletion =
            await duplicateResponse.Content.ReadFromJsonAsync<WorkerCommandCompletionResult>();
        Assert.NotNull(duplicateCompletion);
        Assert.Equal(
            WorkerCommandCompletionOutcome.AlreadyCompleted,
            duplicateCompletion!.Outcome);
        Assert.Equal(WorkerCommandStatus.Completed, duplicateCompletion.Status);
    }

    [Fact]
    public async Task CommandCompletion_AcceptsAResultAboveTheKestrelDefaultBodyLimit()
    {
        await using var host = await WorkerApiHost.StartAsync(Database);
        var created = await host.Client.PostAsJsonAsync(
            "/api/workers",
            new WorkerCreateRequest("erik-pc"));
        created.EnsureSuccessStatusCode();
        var worker = (await created.Content.ReadFromJsonAsync<WorkerCreateResponse>())!;

        var heartbeat = new HttpRequestMessage(HttpMethod.Post, "/api/worker/heartbeat")
        {
            Content = JsonContent.Create(new WorkerHeartbeatRequest("PC", "Windows", "0.1.0", []))
        };
        heartbeat.Headers.Authorization = new AuthenticationHeaderValue("Bearer", worker.Token);
        Assert.Equal(HttpStatusCode.OK, (await host.Client.SendAsync(heartbeat)).StatusCode);

        // A Running row avoids the pending/claim machinery; the assertion is only about the HTTP
        // body limit and the stored result.
        var commandId = Guid.CreateVersion7();
        await using (var db = Database.CreateDbContext())
        {
            var now = DateTimeOffset.UtcNow;
            db.WorkerCommands.Add(new WorkerCommand
            {
                Id = commandId,
                WorkerId = worker.Worker.Id,
                Kind = "test.echo",
                PayloadJson = "{}",
                Status = WorkerCommandStatus.Running,
                CreatedAt = now,
                StartedAt = now,
                LeaseUntil = now.AddMinutes(10)
            });
            await db.SaveChangesAsync();
        }

        // Valid JSON just above the 30,000,000-byte Kestrel default. This is the transport a
        // maximum 25 MiB evidence capture needs; the old default answered 413 and lost it.
        var resultJson = "{\"data\":\"" + new string('x', 30_500_000) + "\"}";
        var complete = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/worker/commands/{commandId}/complete")
        {
            Content = JsonContent.Create(new WorkerCommandResultRequest(true, resultJson, null))
        };
        complete.Headers.Authorization = new AuthenticationHeaderValue("Bearer", worker.Token);

        var response = await host.Client.SendAsync(complete);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var completion = await response.Content.ReadFromJsonAsync<WorkerCommandCompletionResult>();
        Assert.NotNull(completion);
        Assert.Equal(WorkerCommandCompletionOutcome.Applied, completion!.Outcome);
        Assert.Equal(WorkerCommandStatus.Completed, completion.Status);

        await using var after = Database.CreateDbContext();
        var row = await after.WorkerCommands.AsNoTracking().SingleAsync(command => command.Id == commandId);
        Assert.Equal(WorkerCommandStatus.Completed, row.Status);
        Assert.NotNull(row.ResultJson);
        Assert.True(row.ResultJson!.Length > 30_000_000);
    }

    [Fact]
    public async Task CommandQueue_NextDoesNotClaimAnExpiredPendingCommand()
    {
        await using var host = await WorkerApiHost.StartAsync(Database);
        var created = await host.Client.PostAsJsonAsync(
            "/api/workers",
            new WorkerCreateRequest("erik-pc"));
        created.EnsureSuccessStatusCode();
        var worker = (await created.Content.ReadFromJsonAsync<WorkerCreateResponse>())!;

        var heartbeat = new HttpRequestMessage(HttpMethod.Post, "/api/worker/heartbeat")
        {
            Content = JsonContent.Create(new WorkerHeartbeatRequest("PC", "Windows", "0.1.0", []))
        };
        heartbeat.Headers.Authorization = new AuthenticationHeaderValue("Bearer", worker.Token);
        Assert.Equal(HttpStatusCode.OK, (await host.Client.SendAsync(heartbeat)).StatusCode);

        var commandId = Guid.CreateVersion7();
        await using (var db = Database.CreateDbContext())
        {
            var now = DateTimeOffset.UtcNow;
            db.WorkerCommands.Add(new WorkerCommand
            {
                Id = commandId,
                WorkerId = worker.Worker.Id,
                Kind = "test.echo",
                PayloadJson = "{}",
                Status = WorkerCommandStatus.Pending,
                CreatedAt = now.AddMinutes(-2),
                ExpiresAt = now.AddMinutes(-1)
            });
            await db.SaveChangesAsync();
        }

        var next = new HttpRequestMessage(HttpMethod.Post, "/api/worker/commands/next");
        next.Headers.Authorization = new AuthenticationHeaderValue("Bearer", worker.Token);
        var response = await host.Client.SendAsync(next);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        await using var after = Database.CreateDbContext();
        var row = await after.WorkerCommands.AsNoTracking().SingleAsync(command => command.Id == commandId);
        Assert.Equal(WorkerCommandStatus.Failed, row.Status);
        Assert.Equal(WorkerCommandFailureReason.WorkerCommandExpired, row.FailureReason);
        Assert.Null(row.StartedAt);
        Assert.Null(row.LeaseUntil);
    }

    [Fact]
    public async Task CommandQueue_NextHonorsTheWorkersAvailableLanes()
    {
        await using var host = await WorkerApiHost.StartAsync(Database);
        var created = await host.Client.PostAsJsonAsync(
            "/api/workers",
            new WorkerCreateRequest("erik-pc"));
        created.EnsureSuccessStatusCode();
        var worker = (await created.Content.ReadFromJsonAsync<WorkerCreateResponse>())!;

        var heartbeat = new HttpRequestMessage(HttpMethod.Post, "/api/worker/heartbeat")
        {
            Content = JsonContent.Create(new WorkerHeartbeatRequest("PC", "Windows", "0.1.0", []))
        };
        heartbeat.Headers.Authorization = new AuthenticationHeaderValue("Bearer", worker.Token);
        Assert.Equal(HttpStatusCode.OK, (await host.Client.SendAsync(heartbeat)).StatusCode);

        var now = DateTimeOffset.UtcNow;
        var openCodeId = Guid.CreateVersion7();
        var gitId = Guid.CreateVersion7();
        await using (var db = Database.CreateDbContext())
        {
            db.WorkerCommands.AddRange(
                new WorkerCommand
                {
                    Id = openCodeId,
                    WorkerId = worker.Worker.Id,
                    Kind = WorkerCommandKinds.OpenCodeCreateSession,
                    PayloadJson = """{"directory":"/work"}""",
                    Status = WorkerCommandStatus.Pending,
                    CreatedAt = now.AddSeconds(-2),
                    ExpiresAt = now.AddMinutes(10)
                },
                new WorkerCommand
                {
                    Id = gitId,
                    WorkerId = worker.Worker.Id,
                    Kind = WorkerCommandKinds.GitResolveHandle,
                    PayloadJson = "{}",
                    Status = WorkerCommandStatus.Pending,
                    CreatedAt = now.AddSeconds(-1),
                    ExpiresAt = now.AddMinutes(5)
                });
            await db.SaveChangesAsync();
        }

        // The OpenCode lane is full at the worker, so the claim request advertises only Git. The
        // older OpenCode row stays Pending instead of blocking the Git command.
        var gitClaim = new HttpRequestMessage(HttpMethod.Post, "/api/worker/commands/next")
        {
            Content = JsonContent.Create(new WorkerCommandClaimRequest(["Git"]))
        };
        gitClaim.Headers.Authorization = new AuthenticationHeaderValue("Bearer", worker.Token);
        var gitResponse = await host.Client.SendAsync(gitClaim);
        Assert.Equal(HttpStatusCode.OK, gitResponse.StatusCode);
        var gitCommand = await gitResponse.Content.ReadFromJsonAsync<WorkerCommandView>();
        Assert.NotNull(gitCommand);
        Assert.Equal(gitId, gitCommand!.Id);

        var openCodeClaim = new HttpRequestMessage(HttpMethod.Post, "/api/worker/commands/next")
        {
            Content = JsonContent.Create(new WorkerCommandClaimRequest(["OpenCode"]))
        };
        openCodeClaim.Headers.Authorization = new AuthenticationHeaderValue("Bearer", worker.Token);
        var openCodeResponse = await host.Client.SendAsync(openCodeClaim);
        Assert.Equal(HttpStatusCode.OK, openCodeResponse.StatusCode);
        var openCodeCommand = await openCodeResponse.Content.ReadFromJsonAsync<WorkerCommandView>();
        Assert.NotNull(openCodeCommand);
        Assert.Equal(openCodeId, openCodeCommand!.Id);

        // No body keeps the older worker's unconditional claim; with both rows claimed there is
        // nothing left, and an explicit empty lane set also claims nothing.
        var empty = new HttpRequestMessage(HttpMethod.Post, "/api/worker/commands/next")
        {
            Content = JsonContent.Create(new WorkerCommandClaimRequest([]))
        };
        empty.Headers.Authorization = new AuthenticationHeaderValue("Bearer", worker.Token);
        Assert.Equal(HttpStatusCode.NoContent, (await host.Client.SendAsync(empty)).StatusCode);
    }

    [Fact]
    public async Task UpdateEndpoint_QueuesWhenIdleAndRefusesWhileARunIsActive()
    {
        await using var host = await WorkerApiHost.StartAsync(Database);
        var createdResponse = await host.Client.PostAsJsonAsync(
            "/api/workers",
            new WorkerCreateRequest("erik-pc"));
        createdResponse.EnsureSuccessStatusCode();
        var created = (await createdResponse.Content.ReadFromJsonAsync<WorkerCreateResponse>())!;

        var heartbeatRequest = new HttpRequestMessage(HttpMethod.Post, "/api/worker/heartbeat")
        {
            Content = JsonContent.Create(new WorkerHeartbeatRequest(
                "PC",
                "Windows",
                "1.0.0",
                [],
                BuildCommit: "old9999",
                Capabilities: [WorkerCapabilities.Worker, WorkerCapabilities.WorkerUpdate]))
        };
        heartbeatRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", created.Token);
        Assert.Equal(HttpStatusCode.OK, (await host.Client.SendAsync(heartbeatRequest)).StatusCode);

        AgentAtrium.Tests.Database.TaskGraph graph;
        await using (var db = Database.CreateDbContext())
        {
            graph = await AgentAtrium.Tests.Database.TestData.SeedTaskGraphAsync(db);
            graph.Project.DefaultWorkerId = created.Worker.Id;
            graph.Project.RepoPath = @"D:\dev\AgentAtrium";
            await db.SaveChangesAsync();
        }

        var update = await host.Client.PostAsync($"/api/workers/{created.Worker.Id}/update", null);
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        var decision = await update.Content.ReadFromJsonAsync<WorkerUpdateDecision>();
        Assert.NotNull(decision);
        Assert.True(decision!.Accepted, decision.Message);
        Assert.Equal("new1234", decision.ExpectedCommit);

        var commands = host.Services.GetRequiredService<WorkerCommandService>();
        var claimed = await commands.NextAsync(created.Worker.Id);
        Assert.NotNull(claimed);
        Assert.Equal(WorkerCommandKinds.WorkerUpdate, claimed!.Kind);
        Assert.Equal(
            WorkerCommandCompletionOutcome.Applied,
            (await commands.CompleteAsync(
                created.Worker.Id,
                claimed.Id,
                new WorkerCommandResultRequest(true, """{"status":"scheduled","commit":"new1234"}""", null)))?.Outcome);

        var afterRestart = new HttpRequestMessage(HttpMethod.Post, "/api/worker/heartbeat")
        {
            Content = JsonContent.Create(new WorkerHeartbeatRequest(
                "PC",
                "Windows",
                "1.0.0",
                [],
                BuildCommit: "new1234",
                Capabilities: [WorkerCapabilities.Worker, WorkerCapabilities.WorkerUpdate]))
        };
        afterRestart.Headers.Authorization = new AuthenticationHeaderValue("Bearer", created.Token);
        Assert.Equal(HttpStatusCode.OK, (await host.Client.SendAsync(afterRestart)).StatusCode);

        var list = await host.Client.GetFromJsonAsync<WorkerView[]>("/api/workers");
        var worker = Assert.Single(list!);
        Assert.Equal(nameof(WorkerBuildState.Current), worker.BuildState);
        Assert.False(worker.IsStaleWorker);

        // A run now makes the worker busy; the endpoint must refuse instead of restarting it.
        await using (var db = Database.CreateDbContext())
        {
            db.Runs.Add(new AgentAtrium.Core.Domain.Run
            {
                TaskId = graph.Task.Id,
                AgentInstanceId = graph.Agent.Id,
                WorkerId = created.Worker.Id,
                Status = AgentAtrium.Core.Domain.RunStatus.Running,
                Attempt = 1,
                StartedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var busy = await host.Client.PostAsync($"/api/workers/{created.Worker.Id}/update", null);
        Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
        var refused = await busy.Content.ReadFromJsonAsync<WorkerUpdateDecision>();
        Assert.NotNull(refused);
        Assert.False(refused!.Accepted);
        Assert.Equal(nameof(WorkerUpdateRefusal.RunsActive), refused.Refusal);
    }

    [Fact]
    public async Task HeartbeatWithoutAValidToken_IsUnauthorized()
    {
        await using var host = await WorkerApiHost.StartAsync(Database);

        var response = await host.Client.PostAsJsonAsync(
            "/api/worker/heartbeat",
            new WorkerHeartbeatRequest(null, null, null, []));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            (await host.Client.GetAsync("/api/worker/me")).StatusCode);
    }

    private sealed class WorkerApiHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _client;

        private WorkerApiHost(WebApplication app, HttpClient client)
        {
            _app = app;
            _client = client;
        }

        public HttpClient Client => _client;

        public IServiceProvider Services => _app.Services;

        public static async Task<WorkerApiHost> StartAsync(DatabaseHarness database)
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            builder.Services.AddRouting();
            builder.Services.AddSingleton<IDbContextFactory<AtriumDbContext>>(database.CreateFactory());
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddScoped<WorkerRegistryService>();
            builder.Services.AddSingleton<PlatformMaintenanceAuditStore>();
            builder.Services.AddSingleton<WorkerCommandService>();
            builder.Services.AddSingleton<IPlatformBuildIdentity>(new FixedBuildIdentity("new1234"));
            builder.Services.AddScoped<WorkerUpdateService>();

            var app = builder.Build();
            app.UseWorkerCompletionBodyLimit();
            app.MapWorkerApi();
            await app.StartAsync();

            var address = app.Services
                .GetRequiredService<IServer>()
                .Features
                .Get<IServerAddressesFeature>()!
                .Addresses
                .Single();
            return new WorkerApiHost(app, new HttpClient { BaseAddress = new Uri(address) });
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
