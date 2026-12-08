using AgentAtrium.Web.Services;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AgentAtrium.Web.Mcp;

/// <summary>
/// Registers the read-only MCP endpoint. The tool catalog is closed: only the attributed
/// <see cref="AtriumMcpTools"/> methods exist, and every service it resolves is a read service.
/// </summary>
public static class AtriumMcpServiceCollectionExtensions
{
    public static IServiceCollection AddAtriumMcp(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services
            .AddOptions<AtriumMcpOptions>()
            .Bind(configuration.GetSection(AtriumMcpOptions.SectionName))
            .Validate(
                options =>
                {
                    try
                    {
                        AtriumMcpOptions.Validate(options);
                        return true;
                    }
                    catch (InvalidOperationException)
                    {
                        return false;
                    }
                },
                $"Atrium:Mcp is invalid. The path must start with '/' and a configured token must be at least {AtriumMcpOptions.MinimumTokenLength} characters.")
            .ValidateOnStart();

        services.AddScoped<TaskQueryService>();
        services.AddScoped<AgentQueryService>();
        services.AddScoped<QueueQueryService>();
        services.AddScoped<LoopQueryService>();

        // The metrics tool reads the same IMetricsService the /metrics page uses. The application
        // registers it already; TryAdd keeps this endpoint self-sufficient without a second
        // registration (and without a second metrics implementation).
        services.TryAddScoped<IMetricsService, MetricsService>();

        var serverName = configuration[$"{AtriumMcpOptions.SectionName}:ServerName"]
            ?? "agentatrium-read-only";
        var serverVersion = configuration[$"{AtriumMcpOptions.SectionName}:ServerVersion"]
            ?? "1.0.0";

        services.AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation
                {
                    Name = serverName,
                    Version = serverVersion
                };
                options.ServerInstructions =
                    "AgentAtrium read-only MCP server. Every tool reads persisted Atrium state; there is no "
                    + "create, update, delete, approve, start, pause, resume, stop, retry, merge or loop-control "
                    + "tool. The supervisor remains the only writer. Paginated tools accept limit (1-200, default "
                    + "50) and offset. Errors are returned as typed MCP tool errors.";
            })
            .WithHttpTransport(transport => transport.SessionMode = HttpServerSessionMode.Stateless)
            .WithTools<AtriumMcpTools>()
            .WithResources<AtriumMcpResources>();

        return services;
    }

    /// <summary>Maps the Streamable HTTP endpoint. A disabled endpoint is not mapped at all.</summary>
    public static IEndpointRouteBuilder MapAtriumMcp(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var options = endpoints.ServiceProvider.GetRequiredService<IOptions<AtriumMcpOptions>>().Value;
        if (options.Enabled)
        {
            // The transport has its own bearer-token/loopback guard (UseAtriumMcpAuthentication),
            // which runs before the cookie gate. The endpoint itself is anonymous so the global
            // cookie fallback policy does not challenge an already-authorised machine caller; a
            // caller without the token never reaches here.
            endpoints.MapMcp(options.NormalizedPath).AllowAnonymous();
        }

        return endpoints;
    }
}
