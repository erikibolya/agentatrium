using System.Text.RegularExpressions;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Infrastructure.Knowledge;

/// <summary>
/// Deterministic post-run extraction. It turns a successful run summary, reviewer findings, an
/// incident-class task and documentation changes into Proposed knowledge entries, each linked to
/// the task and run that produced it. A repeated pass over the same run is a no-op, all proposals
/// stay <see cref="KnowledgeStatus.Proposed"/>, and a failure to propose never fails the run.
/// </summary>
public sealed class KnowledgeProposalExtractor(
    IDbContextFactory<AtriumDbContext> factory,
    IOptions<KnowledgeExtractionOptions> options,
    TimeProvider time,
    ILogger<KnowledgeProposalExtractor> logger) : IKnowledgeProposalExtractor
{
    internal const string ActorName = "agent:extractor";

    private const int MinimumSummaryLength = 20;
    private const int FindingSubjectCap = 120;

    private static readonly Regex IncidentWords = new(
        @"\b(incident|hotfix|outage|regression|postmortem|rollback)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex DocumentationChange = new(
        @"\.md\b|(?:^|[\s/])docs?/",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Multiline);

    private readonly KnowledgeCurationService _curation = new(factory, time);

    public async Task<KnowledgeExtractionResult> ExtractAsync(
        KnowledgeExtractionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!options.Value.Enabled)
        {
            return KnowledgeExtractionResult.None;
        }

        if (request.ProjectId == Guid.Empty ||
            request.TaskId == Guid.Empty ||
            request.RunId == Guid.Empty ||
            string.IsNullOrWhiteSpace(request.TaskTitle))
        {
            return KnowledgeExtractionResult.None;
        }

        var candidates = BuildCandidates(request);
        if (candidates.Count == 0)
        {
            return KnowledgeExtractionResult.None;
        }

        var maximum = Math.Clamp(options.Value.MaxProposalsPerRun, 1, 32);
        var scope = request.RoleId is { } roleId ? KnowledgeScope.Role : KnowledgeScope.Project;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ids = new List<Guid>();
        var skipped = 0;

        foreach (var candidate in candidates)
        {
            if (ids.Count >= maximum)
            {
                skipped++;
                continue;
            }

            var title = Cap(candidate.Title.Trim(), KnowledgeLimits.MaxTitleLength);
            if (title.Length == 0)
            {
                skipped++;
                continue;
            }

            var normalizedTitle = KnowledgeContent.NormalizeTitle(title);
            if (!seen.Add(normalizedTitle))
            {
                // A reviewer can repeat the same finding; it is one proposal, not two.
                skipped++;
                continue;
            }

            if (await AlreadyProposedAsync(request, normalizedTitle, cancellationToken))
            {
                skipped++;
                continue;
            }

            try
            {
                var result = await _curation.ProposeAsync(
                    new KnowledgeProposeRequest
                    {
                        ProjectId = request.ProjectId,
                        Scope = scope,
                        RoleId = scope == KnowledgeScope.Role ? request.RoleId : null,
                        Title = title,
                        Body = Cap(candidate.Body.Trim(), KnowledgeLimits.MaxBodyLength),
                        Tags = candidate.Tags,
                        SourceKind = KnowledgeSourceKind.Run,
                        SourceTaskId = request.TaskId,
                        SourceRunId = request.RunId,
                        Actor = KnowledgeActor.System(ActorName)
                    },
                    cancellationToken);

                ids.Add(result.Entry.Id);
            }
            catch (KnowledgeException exception)
            {
                // A secret-bearing or otherwise invalid candidate is skipped, never forced through
                // and never allowed to fail the successful run that triggered the extraction.
                skipped++;
                logger.LogInformation(
                    exception,
                    "Post-run knowledge candidate '{Title}' for run {RunId} was refused; it stays out of the inbox.",
                    title,
                    request.RunId);
            }
        }

        if (ids.Count > 0)
        {
            logger.LogInformation(
                "Post-run extraction proposed {Count} knowledge entr{Plural} for task {TaskId} run {RunId} ({Scope}).",
                ids.Count,
                ids.Count == 1 ? "y" : "ies",
                request.TaskId,
                request.RunId,
                scope);
        }

        return new KnowledgeExtractionResult(ids.Count, skipped, ids);
    }

    private async Task<bool> AlreadyProposedAsync(
        KnowledgeExtractionRequest request,
        string normalizedTitle,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        // A row produced by an earlier pass over this exact run is never proposed again, whatever
        // its later status. An approved or rejected row is still history of the same source.
        return await db.KnowledgeEntries
            .AsNoTracking()
            .AnyAsync(
                entry => entry.ProjectId == request.ProjectId &&
                         entry.SourceTaskId == request.TaskId &&
                         entry.SourceRunId == request.RunId &&
                         entry.NormalizedTitle == normalizedTitle,
                cancellationToken);
    }

    private static List<Candidate> BuildCandidates(KnowledgeExtractionRequest request)
    {
        var candidates = new List<Candidate>();
        var taskTitle = request.TaskTitle.Trim();
        var summary = request.RunSummary?.Trim();
        var hasSummary = !string.IsNullOrWhiteSpace(summary) && summary!.Length >= MinimumSummaryLength;
        var incident = IncidentWords.IsMatch(taskTitle) ||
                       (hasSummary && IncidentWords.IsMatch(summary!));
        var documentation = DocumentationChange.IsMatch(request.DiffStat ?? string.Empty);

        if (hasSummary)
        {
            IReadOnlyList<string> lessonTags = incident ? ["run", "incident"] : ["run", "lesson"];
            candidates.Add(new Candidate(
                $"Run lesson: {taskTitle}",
                $"""
                ## What the run established
                {summary}

                ## Source
                - Task: {request.TaskId}
                - Run: {request.RunId}

                This is a Proposed lesson from a successful run. A human must review it before any agent uses it.
                """,
                lessonTags));
        }

        if (incident)
        {
            candidates.Add(new Candidate(
                $"Incident fix: {taskTitle}",
                $"""
                ## Incident-class change
                The task was classified as an incident, hotfix, outage, regression, rollback or postmortem.

                ## Recorded resolution
                {FirstNonEmpty(summary, request.ReviewerFeedback, taskTitle)}

                ## Source
                - Task: {request.TaskId}
                - Run: {request.RunId}

                This is a Proposed operational note. It is not active knowledge.
                """,
                ["incident", "operations"]));
        }

        if (documentation)
        {
            candidates.Add(new Candidate(
                $"Documentation practice: {taskTitle}",
                $"""
                ## Documentation changed
                The run touched documentation files.

                ## Diff evidence
                {Cap((request.DiffStat ?? string.Empty).Trim(), 6_000)}

                ## Source
                - Task: {request.TaskId}
                - Run: {request.RunId}

                This is a Proposed documentation practice. It is not active knowledge.
                """,
                ["docs"]));
        }

        foreach (var finding in request.Findings)
        {
            var message = finding.Message?.Trim() ?? string.Empty;
            if (message.Length == 0)
            {
                continue;
            }

            var subject = string.IsNullOrWhiteSpace(finding.File)
                ? Cap(message, FindingSubjectCap)
                : finding.Location.Trim();
            var severity = string.IsNullOrWhiteSpace(finding.Severity)
                ? "Minor"
                : finding.Severity.Trim();

            candidates.Add(new Candidate(
                $"Review finding: {subject}",
                $"""
                ## Reviewer finding
                - Severity: {severity}
                - Location: {(string.IsNullOrWhiteSpace(finding.File) ? "unspecified" : finding.Location)}

                {message}

                ## Source
                - Task: {request.TaskId}
                - Run: {request.RunId}

                This is a Proposed finding from a reviewer verdict. The reviewer is evidence, not a decision.
                """,
                ["review", severity.ToLowerInvariant()]));
        }

        return candidates;
    }

    private static string FirstNonEmpty(params string?[] values) =>
        values.Select(value => value?.Trim())
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
        ?? "A successful run resolved an incident-class change.";

    private static string Cap(string value, int maximum) =>
        value.Length <= maximum ? value : value[..maximum];

    private sealed record Candidate(string Title, string Body, IReadOnlyList<string> Tags);
}
