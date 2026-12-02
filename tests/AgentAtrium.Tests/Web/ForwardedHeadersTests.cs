using System.Net;
using AgentAtrium.Web.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Tests.Web;

public sealed class ForwardedHeadersTests
{
    [Fact]
    public async Task ProductionHttpsConfiguration_DirectHttpRedirectsTo443_AndForwardedHttpsPasses()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Configuration["ForwardedHeaders:KnownNetworks"] = AtriumForwardedHeaders.DefaultTraefikNetwork;

        // Use the same production registration as Program.cs; do not inject a private test port.
        builder.Services.AddAtriumHttpsRedirection();

        var app = builder.Build();
        app.UseAtriumForwardedHeaders();
        app.UseWhen(
            context => !context.Request.Headers.Upgrade.Any(
                value => string.Equals(value, "websocket", StringComparison.OrdinalIgnoreCase)),
            branch => branch.UseHttpsRedirection());
        app.UseWebSockets();
        app.MapGet("/probe", (HttpRequest request) => Results.Text(request.Scheme));
        app.Map("/ws", async context =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await socket.CloseAsync(
                System.Net.WebSockets.WebSocketCloseStatus.NormalClosure,
                "done",
                CancellationToken.None);
        });

        await app.StartAsync();
        try
        {
            var address = app.Services
                .GetRequiredService<IServer>()
                .Features
                .Get<IServerAddressesFeature>()
                ?.Addresses
                .FirstOrDefault()
                ?? throw new InvalidOperationException("The test host did not report a bound address.");
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                BaseAddress = new Uri(address.TrimEnd('/') + "/")
            };

            using var direct = await client.GetAsync("probe");
            Assert.Equal(HttpStatusCode.TemporaryRedirect, direct.StatusCode);
            Assert.Equal("https", direct.Headers.Location?.Scheme);
            Assert.Equal(443, direct.Headers.Location?.Port);

            using var forwardedRequest = new HttpRequestMessage(HttpMethod.Get, "probe");
            forwardedRequest.Headers.Add("X-Forwarded-Proto", "https");
            using var forwarded = await client.SendAsync(forwardedRequest);

            Assert.Equal(HttpStatusCode.OK, forwarded.StatusCode);
            Assert.Equal("https", await forwarded.Content.ReadAsStringAsync());

            // A Blazor circuit uses a WebSocket upgrade. The HTTPS redirect must not intercept the
            // upgrade and turn it into a 307. The upgrade itself is the trust signal; the
            // forwarded-proto header is deliberately absent here.
            var wsAddress = new Uri(address.Replace("http://", "ws://", StringComparison.Ordinal).TrimEnd('/') + "/ws");
            using var socket = new System.Net.WebSockets.ClientWebSocket();
            // A 307 here would throw; a successful upgrade is the regression fence.
            await socket.ConnectAsync(wsAddress, CancellationToken.None);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }
}
