using System.Net;
using System.Text.Json;
using AgentAtrium.Tests.Database;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The deploy gate needs a readiness answer that is about the database and schema, not just the
/// process being up. These cases exercise the anonymous HTTP path the gate uses.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class HealthReadinessTests(PostgresFixture fixture) : IAsyncLifetime
{
    private AtriumWebFactory _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _factory = new AtriumWebFactory(fixture.ConnectionString);
        _client = _factory.CreateNoRedirectClient();
        await fixture.ResetAsync();
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Ready_ReportsCurrentSchemaWithoutAuthentication()
    {
        var response = await _client.GetAsync("/api/health/ready");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("ok", json.RootElement.GetProperty("status").GetString());
        Assert.Equal("ok", json.RootElement.GetProperty("database").GetString());
        Assert.True(json.RootElement.GetProperty("migrations").GetInt32() > 0);
        Assert.Equal(0, json.RootElement.GetProperty("pending").GetInt32());
    }

    [Fact]
    public async Task Liveness_StaysStaticAndReadyIsASeparateProbe()
    {
        var live = await _client.GetAsync("/api/health");
        var ready = await _client.GetAsync("/api/health/ready");

        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);

        using var liveJson = JsonDocument.Parse(await live.Content.ReadAsStringAsync());
        using var readyJson = JsonDocument.Parse(await ready.Content.ReadAsStringAsync());
        Assert.Equal("agentatrium", liveJson.RootElement.GetProperty("service").GetString());
        Assert.False(liveJson.RootElement.TryGetProperty("migrations", out _));
        Assert.True(readyJson.RootElement.TryGetProperty("migrations", out _));
    }
}
