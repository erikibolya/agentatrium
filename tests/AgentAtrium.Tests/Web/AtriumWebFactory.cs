using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// A real ASP.NET Core host over the test database. It keeps the migration/seed and admin
/// bootstrap hosted services, and removes the supervisor, OpenCode projection and autonomy worker
/// so a test never starts work against an external process.
/// </summary>
internal sealed class AtriumWebFactory : WebApplicationFactory<Program>
{
    private static readonly HashSet<Type> KeptHostedServices =
    [
        typeof(DatabaseInitializer),
        typeof(AdminBootstrapService)
    ];

    private readonly string _connectionString;
    private readonly IReadOnlyDictionary<string, string?> _settings;
    private readonly Action<IServiceCollection>? _configureServices;

    public AtriumWebFactory(
        string connectionString,
        IReadOnlyDictionary<string, string?>? settings = null,
        Action<IServiceCollection>? configureServices = null)
    {
        _connectionString = connectionString;
        _settings = settings ?? new Dictionary<string, string?>();
        _configureServices = configureServices;
    }

    public HttpClient CreateNoRedirectClient() =>
        CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("ConnectionStrings:Atrium", _connectionString);
        builder.UseSetting("AgentAtrium:Seed:IncludeDemoData", "false");
        builder.UseSetting("AgentAtrium:Security:RequireSecureCookie", "false");

        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            var values = new Dictionary<string, string?>
            {
                ["ConnectionStrings:Atrium"] = _connectionString,
                ["AgentAtrium:Seed:IncludeDemoData"] = "false",
                ["AgentAtrium:Security:RequireSecureCookie"] = "false"
            };

            foreach (var (key, value) in _settings)
            {
                values[key] = value;
            }

            configuration.AddInMemoryCollection(values);
        });

        builder.ConfigureTestServices(services =>
        {
            foreach (var descriptor in services
                         .Where(descriptor => descriptor.ServiceType == typeof(IHostedService))
                         .ToList())
            {
                if (descriptor.ImplementationType is { } type && KeptHostedServices.Contains(type))
                {
                    continue;
                }

                services.Remove(descriptor);
            }

            _configureServices?.Invoke(services);
        });
    }
}
