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
        app.UseHttpsRedirection();
        app.MapGet("/probe", (HttpRequest request) => Results.Text(request.Scheme));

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
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }
}
