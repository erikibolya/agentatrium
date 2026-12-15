using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Knowledge;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Knowledge;

/// <summary>One seeded project with a builder, reviewer and orchestrator role plus two builder agents.</summary>
internal sealed record KnowledgeGraph(
    Guid ProjectId,
    Guid BuilderRoleId,
    Guid ReviewerRoleId,
    Guid OrchestratorRoleId,
    Guid BuilderAgentAId,
    Guid BuilderAgentBId,
    Guid ReviewerAgentId,
    Guid OrchestratorAgentId,
    Guid TaskId,
    Guid RunId);

/// <summary>
/// A fake embedding endpoint. It counts calls so the re-embed test can prove activation and edit
/// both reached the provider, and can be switched to an error to simulate an unreachable host.
/// </summary>
internal sealed class FakeEmbeddingHandler : HttpMessageHandler
{
    public int Calls { get; private set; }
    public bool FailWithServerError { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        Calls++;
        if (FailWithServerError)
        {
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                ReasonPhrase = "embedding host down"
            };
        }

        var json = request.Content is null
            ? "{}"
            : await request.Content.ReadAsStringAsync(cancellationToken);
        using var payload = JsonDocument.Parse(json);
        var input = payload.RootElement.TryGetProperty("input", out var value)
            ? value.GetString() ?? string.Empty
            : string.Empty;

        // Deterministic test vector: the first component distinguishes text, the rest is stable.
        var vector = new[] { 1f, input.Length % 7, 0.5f };
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { data = new[] { new { embedding = vector } } })
        };
    }
}

/// <summary>
/// A scriptable in-process embedding client. It never touches the network, records every batch
/// call, and can be switched to a typed failure to exercise the fallback paths.
/// </summary>
internal sealed class FakeKnowledgeEmbeddingClient : IEmbeddingClient
{
    private readonly Func<string, IReadOnlyList<float>> _vectorFactory;

    public FakeKnowledgeEmbeddingClient(
        Func<string, IReadOnlyList<float>>? vectorFactory = null,
        int dimensions = 2)
    {
        _vectorFactory = vectorFactory ?? (_ => new[] { 1f, 0f });
        Dimensions = dimensions;
    }

    public bool Enabled { get; set; } = true;
    public string Model { get; set; } = "fake-embedding";
    public int Dimensions { get; set; }
    public EmbeddingFailureKind? Failure { get; set; }
    public Exception? ThrowOnEmbed { get; set; }
    public int Calls { get; private set; }
    public List<string> Inputs { get; } = [];

    public Task<EmbeddingResult> EmbedAsync(
        IReadOnlyList<string> texts,
        CancellationToken cancellationToken = default)
    {
        Calls++;
        Inputs.AddRange(texts);

        if (ThrowOnEmbed is not null)
        {
            throw ThrowOnEmbed;
        }

        if (!Enabled)
        {
            return Task.FromResult(EmbeddingResult.Fail(
                EmbeddingFailureKind.Disabled,
                "The fake embedding client is disabled."));
        }

        if (Failure is { } failure && failure != EmbeddingFailureKind.None)
        {
            return Task.FromResult(EmbeddingResult.Fail(failure, "The fake embedding client failed."));
        }

        var vectors = texts
            .Select(text => (IReadOnlyList<float>)_vectorFactory(text).ToArray())
            .ToArray();
        return Task.FromResult(EmbeddingResult.Ok(vectors));
    }
}

internal static class KnowledgeTestSupport
{
    public static KnowledgeService CreateService(
        IDbContextFactory<AtriumDbContext> factory,
        IEmbeddingProvider? embeddings = null,
        TimeProvider? time = null)
    {
        return new KnowledgeService(
            factory,
            time ?? TimeProvider.System,
            embeddings,
            NullLogger<KnowledgeService>.Instance,
            Options.Create(new KnowledgeOptions
            {
                ReviewIntervalDays = 30,
                MaxBodyBytes = 64 * 1024,
                CitationExcerptChars = 280
            }));
    }

    public static KnowledgeCurationService CreateCurationService(
        IDbContextFactory<AtriumDbContext> factory,
        IEmbeddingClient? embeddings = null,
        TimeProvider? time = null)
    {
        return new KnowledgeCurationService(
            factory,
            time ?? TimeProvider.System,
            embeddings,
            NullLogger<KnowledgeCurationService>.Instance);
    }

    public static HttpEmbeddingProvider CreateHttpEmbeddingProvider(
        FakeEmbeddingHandler handler,
        bool enabled = true)
    {
        var client = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://knowledge-embedding.test")
        };

        return new HttpEmbeddingProvider(
            client,
            Options.Create(new KnowledgeEmbeddingOptions
            {
                Enabled = enabled,
                Endpoint = "/embeddings",
                Model = "test-embedding",
                // The fake handler returns a short vector; this legacy store test is about the
                // content hash and the fallback, not about dimension enforcement.
                Dimensions = 0,
                TimeoutSeconds = 5
            }));
    }

    public static async Task<KnowledgeGraph> SeedGraphAsync(AtriumDbContext db)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;

        var builderRole = new Role
        {
            Name = $"builder-{suffix}",
            AgentName = "builder",
            Model = "fake/fake-model",
            SystemPrompt = "You build.",
            PermissionsJson = "{}"
        };
        var reviewerRole = new Role
        {
            Name = $"reviewer-{suffix}",
            AgentName = "reviewer",
            Model = "fake/fake-model",
            SystemPrompt = "You review.",
            PermissionsJson = "{}"
        };
        var orchestratorRole = new Role
        {
            Name = $"orchestrator-{suffix}",
            AgentName = "orchestrator",
            Model = "fake/fake-model",
            SystemPrompt = "You plan.",
            PermissionsJson = "{}"
        };

        var project = new Project
        {
            Name = $"knowledge-project-{suffix}",
            RepoPath = Path.Combine(Path.GetTempPath(), "atrium-knowledge", suffix),
            DefaultBranch = "dev",
            CreatedAt = now
        };

        var builderA = new AgentInstance
        {
            Project = project,
            Role = builderRole,
            DisplayName = "Builder A",
            Initials = "BA",
            Color = "#111111",
            DeskIndex = 0
        };
        var builderB = new AgentInstance
        {
            Project = project,
            Role = builderRole,
            DisplayName = "Builder B",
            Initials = "BB",
            Color = "#222222",
            DeskIndex = 1
        };
        var reviewer = new AgentInstance
        {
            Project = project,
            Role = reviewerRole,
            DisplayName = "Reviewer",
            Initials = "RV",
            Color = "#333333",
            DeskIndex = 2
        };
        var orchestrator = new AgentInstance
        {
            Project = project,
            Role = orchestratorRole,
            DisplayName = "Orchestrator",
            Initials = "OR",
            Color = "#444444",
            DeskIndex = 3
        };

        var task = new TaskItem
        {
            Project = project,
            RoleId = builderRole.Id,
            Title = "Knowledge-backed task " + suffix,
            Description = "Use the stored knowledge.",
            AcceptanceCriteria = "The knowledge store is exercised.",
            Status = WorkItemStatus.Review,
            Attempts = 1,
            AgentAttempts = 1,
            MaxAttempts = 3,
            CreatedAt = now,
            AvailableAt = now,
            StartedAt = now
        };
        var run = new Run
        {
            Task = task,
            Agent = builderA,
            Status = RunStatus.Succeeded,
            Attempt = 1,
            StartedAt = now,
            EndedAt = now,
            Summary = "The task ran."
        };

        db.AddRange(project, builderRole, reviewerRole, orchestratorRole, builderA, builderB, reviewer, orchestrator, task, run);
        await db.SaveChangesAsync();

        return new KnowledgeGraph(
            project.Id,
            builderRole.Id,
            reviewerRole.Id,
            orchestratorRole.Id,
            builderA.Id,
            builderB.Id,
            reviewer.Id,
            orchestrator.Id,
            task.Id,
            run.Id);
    }

    public static async Task<Guid> ProposeAndApproveAsync(
        KnowledgeService service,
        Guid projectId,
        KnowledgeScope scope,
        Guid? roleId,
        string title,
        string body,
        string? key = null,
        Guid? supersedes = null,
        IReadOnlyList<string>? tags = null,
        bool pinned = false)
    {
        var proposal = await service.ProposeAsync(
            projectId,
            new KnowledgeProposalInput(
                title,
                body,
                scope,
                KnowledgeActors.Human,
                roleId,
                supersedes,
                key,
                tags,
                pinned));
        if (!proposal.Succeeded)
        {
            throw new InvalidOperationException(proposal.Message);
        }

        var approved = await service.ApproveAsync(projectId, proposal.DocumentId!.Value, KnowledgeActors.Human);
        if (!approved.Succeeded)
        {
            throw new InvalidOperationException(approved.Message);
        }

        return approved.DocumentId!.Value;
    }

    public static string Sha256(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    public static string Repeat(char character, int count) => new(character, count);
}
