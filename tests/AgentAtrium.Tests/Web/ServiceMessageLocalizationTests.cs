using System.Globalization;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Localization;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Service-origin copy is rendered by the desk, the board health card, the lifecycle dialog and the
/// other surfaces. These tests prove the services resolve the catalog for the selected culture
/// instead of hardcoding English, so a Czech page has no English service message left.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class ServiceMessageLocalizationTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task DeskTranscript_MessagesFollowTheSelectedLanguage()
    {
        TaskGraph graph;
        await using (var db = Database.CreateDbContext())
        {
            graph = await TestData.SeedTaskGraphAsync(db);
        }

        var service = new DeskTranscriptService(Database.CreateFactory(), new OfflineOpenCodeClient());

        using (CultureScope.Use("en"))
        {
            var english = await service.GetAsync(graph.Agent.Id);
            Assert.Equal(DeskTranscriptState.NoRun, english.State);
            Assert.Equal(UiText.Desk.TranscriptNoRun, english.Message);
            Assert.Contains("No active persisted run", english.Message, StringComparison.Ordinal);
        }

        using (CultureScope.Use("cs"))
        {
            var czech = await service.GetAsync(graph.Agent.Id);
            Assert.Equal(DeskTranscriptState.NoRun, czech.State);
            Assert.Equal(UiText.Desk.TranscriptNoRun, czech.Message);
            Assert.Contains("neexistuje žádný aktivní uložený běh", czech.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("No active persisted run", czech.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ProjectValidationMessagesFollowTheSelectedLanguage()
    {
        var service = new ProjectService(Database.CreateFactory(), TimeProvider.System);
        var invalid = new ProjectCreateInput
        {
            Name = string.Empty,
            RepoPath = "/repos/blank-name",
            DefaultBranch = "dev"
        };

        using (CultureScope.Use("en"))
        {
            var english = await service.CreateAsync(invalid);
            Assert.False(english.Succeeded);
            Assert.Contains("Project name is required", english.Error, StringComparison.Ordinal);
        }

        using (CultureScope.Use("cs"))
        {
            var czech = await service.CreateAsync(invalid);
            Assert.False(czech.Succeeded);
            Assert.Contains("Název projektu je povinný", czech.Error, StringComparison.Ordinal);
            Assert.DoesNotContain("Project name is required", czech.Error, StringComparison.Ordinal);
        }
    }

    private sealed class OfflineOpenCodeClient : IOpenCodeClient
    {
        public Task<OpenCodeHealth> GetHealthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new OpenCodeHealth(false, null, "offline"));

        public Task<IReadOnlyList<OpenCodeSessionInfo>> GetActiveSessionsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OpenCodeSessionInfo>>([]);

        public Task<OpenCodeSessionTranscript> GetSessionTranscriptAsync(
            string sessionId,
            int maxMessages = OpenCodeTranscriptLimits.DefaultMaxMessages,
            CancellationToken cancellationToken = default) =>
            Task.FromException<OpenCodeSessionTranscript>(new OpenCodeSessionNotFoundException(sessionId));
    }

    /// <summary>Applies one UI culture for the duration of the call and restores the previous one.</summary>
    private sealed class CultureScope : IDisposable
    {
        private readonly CultureInfo _previousCulture;
        private readonly CultureInfo _previousUiCulture;

        private CultureScope(CultureInfo culture)
        {
            _previousCulture = CultureInfo.CurrentCulture;
            _previousUiCulture = CultureInfo.CurrentUICulture;
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = culture;
        }

        public static CultureScope Use(string culture) => new(CultureInfo.GetCultureInfo(culture));

        public void Dispose()
        {
            CultureInfo.CurrentCulture = _previousCulture;
            CultureInfo.CurrentUICulture = _previousUiCulture;
        }
    }
}
