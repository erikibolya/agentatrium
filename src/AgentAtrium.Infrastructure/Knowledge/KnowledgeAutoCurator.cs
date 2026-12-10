using System.Data;
using System.Text.RegularExpressions;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Infrastructure.Knowledge;

/// <summary>
/// The trusted Orchestrator auto-curator. It owns exactly four stable guideline documents per
/// project: one project document and one document for each canonical role. It writes the active
/// document lane directly, never calls <see cref="IKnowledgeService.ApproveAsync"/>, never approves
/// a curation-ledger proposal and never touches a key it does not own.
/// </summary>
/// <remarks>
/// Each successful publish creates a new active row and marks the previous active row
/// <see cref="KnowledgeStatus.Superseded"/> with both supersede links, so the history and the actor
/// evidence stay in the same document lane. Body size, bullet count, bullet length and document
/// count are bounded; a secret-bearing, malformed or oversized candidate is skipped and logged.
/// The publish transaction locks the project row first, so two supervisor instances cannot create
/// two active rows with the same key.
/// </remarks>
public sealed partial class KnowledgeAutoCurator(
    IDbContextFactory<AtriumDbContext> factory,
    TimeProvider time,
    IOptions<KnowledgeAutoCurationOptions> options,
    IOptions<KnowledgeOptions> knowledgeOptions,
    ILogger<KnowledgeAutoCurator> logger) : IKnowledgeAutoCurator
{
    private static readonly string[] OwnedKeys =
    [
        KnowledgeAutoCuratorKeys.ProjectGuidelines,
        KnowledgeAutoCuratorKeys.ProgrammerGuidelines,
        KnowledgeAutoCuratorKeys.ReviewerGuidelines,
        KnowledgeAutoCuratorKeys.OrchestratorGuidelines
    ];

    private readonly KnowledgeAutoCurationOptions _options = options.Value;
    private readonly KnowledgeOptions _knowledgeOptions = knowledgeOptions.Value;

    public async Task<KnowledgeAutoCurationResult> CurateAsync(
        KnowledgeAutoCurationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!_options.Enabled ||
            request.ProjectId == Guid.Empty ||
            string.IsNullOrWhiteSpace(request.TaskTitle))
        {
            return KnowledgeAutoCurationResult.None;
        }

        try
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            var projectExists = await db.Projects
                .AsNoTracking()
                .AnyAsync(project => project.Id == request.ProjectId, cancellationToken);
            if (!projectExists)
            {
                logger.LogWarning(
                    "Knowledge auto-curation skipped because project {ProjectId} does not exist.",
                    request.ProjectId);
                return KnowledgeAutoCurationResult.None;
            }

            var roles = await db.Roles
                .AsNoTracking()
                .ToListAsync(cancellationToken);
            var canonicalRoles = KnowledgeAutoCuratorKeys.CanonicalRoleNames
                .Select(name => roles.FirstOrDefault(role =>
                    string.Equals(role.Name, name, StringComparison.OrdinalIgnoreCase)))
                .Where(role => role is not null)
                .Cast<Role>()
                .ToArray();

            var current = await db.KnowledgeDocuments
                .AsNoTracking()
                .Where(document => document.ProjectId == request.ProjectId &&
                                   document.Status == KnowledgeStatus.Active &&
                                   OwnedKeys.Contains(document.Key))
                .OrderByDescending(document => document.UpdatedAt)
                .ThenByDescending(document => document.Id)
                .ToListAsync(cancellationToken);
            var currentByKey = current
                .GroupBy(document => document.Key, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

            var proposal = BuildProposal(request, canonicalRoles, currentByKey);
            if (proposal.Guidelines.Count == 0)
            {
                return KnowledgeAutoCurationResult.None;
            }

            var result = await PublishAsync(request.ProjectId, proposal, cancellationToken);
            if (result.PublishedCount > 0)
            {
                logger.LogInformation(
                    "Orchestrator auto-curation published {Published} guideline document(s) for project {ProjectId} from {Trigger} evidence (task {TaskId}, run {RunId}).",
                    result.PublishedCount,
                    request.ProjectId,
                    request.Trigger,
                    request.TaskId,
                    request.RunId);
            }

            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // The supervisor treats knowledge as evidence, never a prerequisite. A failed
            // curation step is logged and the task/run/review decision is unchanged.
            logger.LogWarning(
                exception,
                "Orchestrator auto-curation failed for project {ProjectId}, task {TaskId}, run {RunId}; the run and review decision are unchanged.",
                request.ProjectId,
                request.TaskId,
                request.RunId);
            return KnowledgeAutoCurationResult.None;
        }
    }

    public async Task<KnowledgeAutoCurationResult> PublishAsync(
        Guid projectId,
        KnowledgeAutoCurationProposal proposal,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(proposal);

        if (!_options.Enabled || projectId == Guid.Empty || proposal.Guidelines.Count == 0)
        {
            return KnowledgeAutoCurationResult.None;
        }

        var publishedIds = new List<Guid>();
        var skippedKeys = new List<string>();
        var unchanged = 0;
        var published = 0;
        var maximum = Math.Max(1, _options.MaxDocumentsPerPass);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);

        // The project row is the serialization point for this project's auto-curation. A second
        // supervisor instance waits here, then sees the first active row and idempotently reuses
        // it instead of creating a duplicate.
        var lockedProjects = await db.Projects
            .FromSqlInterpolated($"""SELECT * FROM "Projects" WHERE "Id" = {projectId} FOR UPDATE""")
            .ToListAsync(cancellationToken);
        if (lockedProjects.Count == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return new KnowledgeAutoCurationResult(0, 0, proposal.Guidelines.Count, [], []);
        }

        var roles = await db.Roles
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var processed = 0;

        foreach (var guideline in proposal.Guidelines)
        {
            if (processed >= maximum)
            {
                skippedKeys.Add(guideline.Key ?? string.Empty);
                continue;
            }

            processed++;
            var key = guideline.Key?.Trim() ?? string.Empty;
            if (!KnowledgeAutoCuratorKeys.IsOwned(key) || !seenKeys.Add(key))
            {
                skippedKeys.Add(key);
                continue;
            }

            if (!TryValidateShape(guideline, key, roles, out var role, out var reason))
            {
                skippedKeys.Add(key);
                logger.LogInformation(
                    "Auto-curated guideline '{Key}' for project {ProjectId} was skipped: {Reason}",
                    key,
                    projectId,
                    reason);
                continue;
            }

            var bullets = NormalizeBullets(guideline.Bullets);
            if (bullets.Count == 0)
            {
                skippedKeys.Add(key);
                continue;
            }

            if (bullets.Count > Math.Max(1, _options.MaxBullets))
            {
                skippedKeys.Add(key);
                logger.LogInformation(
                    "Auto-curated guideline '{Key}' for project {ProjectId} was skipped because it has {Count} bullets (maximum {Max}).",
                    key,
                    projectId,
                    bullets.Count,
                    _options.MaxBullets);
                continue;
            }

            var title = KnowledgeText.Clean(guideline.Title).Trim();
            if (title.Length == 0 || title.Length > 300)
            {
                skippedKeys.Add(key);
                continue;
            }

            var body = BuildBody(bullets);
            var bodyBytes = KnowledgeText.Utf8Length(body);
            if (bodyBytes == 0 || bodyBytes > Math.Max(1, _options.MaxBodyBytes))
            {
                skippedKeys.Add(key);
                logger.LogInformation(
                    "Auto-curated guideline '{Key}' for project {ProjectId} was skipped because its body is {Bytes} bytes (maximum {Max}).",
                    key,
                    projectId,
                    bodyBytes,
                    _options.MaxBodyBytes);
                continue;
            }

            // Scan the title and every bullet separately as well as the joined body. A bullet is
            // stored with a "- " prefix, and the credential rules anchor some patterns to the line
            // start; scanning only the joined body would let a prefixed rule slip through.
            var secret = KnowledgeSecretScanner.FindFinding(title)
                         ?? bullets.Select(KnowledgeSecretScanner.FindFinding).FirstOrDefault(finding => finding is not null)
                         ?? KnowledgeSecretScanner.FindFinding(body);
            if (secret is not null)
            {
                skippedKeys.Add(key);
                logger.LogWarning(
                    "Auto-curated guideline '{Key}' for project {ProjectId} was skipped because it looked like it contained a {Secret}; nothing was written.",
                    key,
                    projectId,
                    secret);
                continue;
            }

            var latest = await db.KnowledgeDocuments
                .AsNoTracking()
                .Where(document => document.ProjectId == projectId &&
                                   document.Scope == guideline.Scope &&
                                   document.RoleId == (guideline.Scope == KnowledgeScope.Role ? guideline.RoleId : null) &&
                                   document.Key == key)
                .OrderByDescending(document => document.CreatedAt)
                .ThenByDescending(document => document.Id)
                .FirstOrDefaultAsync(cancellationToken);
            if (latest?.Status == KnowledgeStatus.Archived)
            {
                // A human disabled this guideline. The stable key is the disable fence: the
                // curator must not silently recreate what a human switched off. A later human
                // activation of the same key makes it eligible again.
                skippedKeys.Add(key);
                logger.LogInformation(
                    "Auto-curated guideline '{Key}' for project {ProjectId} was skipped because a human disabled it.",
                    key,
                    projectId);
                continue;
            }

            var activeRows = await db.KnowledgeDocuments
                .Where(document => document.ProjectId == projectId &&
                                   document.Scope == guideline.Scope &&
                                   document.RoleId == (guideline.Scope == KnowledgeScope.Role ? guideline.RoleId : null) &&
                                   document.Key == key &&
                                   document.Status == KnowledgeStatus.Active)
                .OrderByDescending(document => document.UpdatedAt)
                .ThenByDescending(document => document.Id)
                .ToListAsync(cancellationToken);

            var current = activeRows.FirstOrDefault();
            if (current is not null &&
                string.Equals(current.Title, title, StringComparison.Ordinal) &&
                string.Equals(current.Body, body, StringComparison.Ordinal))
            {
                unchanged++;
                continue;
            }

            var now = time.GetUtcNow();
            var document = new KnowledgeDocument
            {
                ProjectId = projectId,
                Scope = guideline.Scope,
                RoleId = guideline.Scope == KnowledgeScope.Role ? role!.Id : null,
                Key = key,
                Title = title,
                Body = body,
                Status = KnowledgeStatus.Active,
                CreatedBy = KnowledgeActors.Orchestrator,
                ApprovedBy = KnowledgeActors.Orchestrator,
                SupersedesDocumentId = current?.Id,
                CreatedAt = now,
                UpdatedAt = now,
                ActivatedAt = now,
                ReviewAfter = now.AddDays(Math.Max(1, _knowledgeOptions.ReviewIntervalDays)),
                EmbeddingStatus = "NotRequested"
            };

            db.KnowledgeDocuments.Add(document);
            foreach (var previous in activeRows)
            {
                previous.Status = KnowledgeStatus.Superseded;
                previous.SupersededByDocumentId = document.Id;
                previous.UpdatedAt = now;
            }

            published++;
            publishedIds.Add(document.Id);
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new KnowledgeAutoCurationResult(
            published,
            unchanged,
            skippedKeys.Count,
            publishedIds,
            skippedKeys);
    }

    private KnowledgeAutoCurationProposal BuildProposal(
        KnowledgeAutoCurationRequest request,
        IReadOnlyList<Role> canonicalRoles,
        IReadOnlyDictionary<string, KnowledgeDocument> currentByKey)
    {
        var proposal = new List<KnowledgeAutoCurationGuideline>();
        var projectBullets = BuildProjectBullets(request, CurrentBullets(currentByKey, KnowledgeAutoCuratorKeys.ProjectGuidelines));
        if (projectBullets.Count > 0)
        {
            proposal.Add(new KnowledgeAutoCurationGuideline
            {
                Key = KnowledgeAutoCuratorKeys.ProjectGuidelines,
                Scope = KnowledgeScope.Project,
                RoleId = null,
                Title = KnowledgeAutoCuratorKeys.TitleFor(KnowledgeAutoCuratorKeys.ProjectGuidelines),
                Bullets = projectBullets
            });
        }

        foreach (var role in canonicalRoles)
        {
            var key = KnowledgeAutoCuratorKeys.RoleKey(role.Name);
            if (key is null)
            {
                continue;
            }

            var bullets = BuildRoleBullets(request, role, key, CurrentBullets(currentByKey, key));
            if (bullets.Count > 0)
            {
                proposal.Add(new KnowledgeAutoCurationGuideline
                {
                    Key = key,
                    Scope = KnowledgeScope.Role,
                    RoleId = role.Id,
                    Title = KnowledgeAutoCuratorKeys.TitleFor(key),
                    Bullets = bullets
                });
            }
        }

        // A role that is not one of the canonical three is still valid task context, but the
        // trusted path deliberately does not grow a per-role document for it.
        return new KnowledgeAutoCurationProposal { Guidelines = proposal };
    }

    private List<string> BuildProjectBullets(
        KnowledgeAutoCurationRequest request,
        IReadOnlyList<string> current)
    {
        var task = NormalizeEvidence(request.TaskTitle, 140);
        var bullets = new List<string>();
        var feedback = NormalizeEvidence(request.ReviewerFeedback, 280);
        var summary = NormalizeEvidence(request.RunSummary, 280);

        switch (request.Trigger)
        {
            case KnowledgeAutoCurationTrigger.ReviewRejected:
                if (feedback.Length > 0)
                {
                    Add(bullets, $"Review rejected \"{task}\": {feedback}");
                }
                else if (request.Findings.Count > 0)
                {
                    Add(bullets, $"Review rejected \"{task}\"; read the recorded findings before resubmitting.");
                }

                foreach (var finding in request.Findings.Take(Math.Max(0, _options.MaxFindings)))
                {
                    var message = NormalizeEvidence(finding.Message, 220);
                    if (message.Length == 0)
                    {
                        continue;
                    }

                    var severity = NormalizeEvidence(finding.Severity, 24);
                    var location = NormalizeEvidence(finding.Location, 120);
                    Add(bullets, $"Review finding ({severity}) at {location}: {message}");
                }

                break;

            case KnowledgeAutoCurationTrigger.TaskCompleted:
            {
                var evidence = FirstNonEmpty(feedback, summary);
                Add(bullets, evidence.Length > 0
                    ? $"Completed \"{task}\": {evidence}"
                    : $"Completed \"{task}\" after review.");
                break;
            }

            case KnowledgeAutoCurationTrigger.GoalCompleted:
            {
                var evidence = FirstNonEmpty(feedback, summary);
                Add(bullets, evidence.Length > 0
                    ? $"Goal completed \"{task}\": {evidence}"
                    : $"Goal completed \"{task}\".");
                break;
            }
        }

        return Merge(current, bullets);
    }

    private List<string> BuildRoleBullets(
        KnowledgeAutoCurationRequest request,
        Role role,
        string key,
        IReadOnlyList<string> current)
    {
        var task = NormalizeEvidence(request.TaskTitle, 140);
        var feedback = NormalizeEvidence(request.ReviewerFeedback, 280);
        var summary = NormalizeEvidence(request.RunSummary, 260);
        var acceptance = NormalizeEvidence(request.AcceptanceCriteria, 240);
        var isTaskRole = request.RoleId == role.Id;
        var bullets = new List<string>();

        if (string.Equals(key, KnowledgeAutoCuratorKeys.ProgrammerGuidelines, StringComparison.Ordinal))
        {
            if (!isTaskRole)
            {
                // The programmer guideline only learns from a programmer task. A reviewer or
                // orchestrator run must not write a programmer lesson about itself.
                return Merge(current, bullets);
            }

            if (request.Trigger == KnowledgeAutoCurationTrigger.ReviewRejected)
            {
                Add(bullets, feedback.Length > 0
                    ? $"Address the reviewer feedback from \"{task}\" before resubmitting: {feedback}"
                    : $"Address every reviewer finding from \"{task}\" before resubmitting.");

                foreach (var finding in request.Findings.Take(Math.Min(3, Math.Max(0, _options.MaxFindings))))
                {
                    var message = NormalizeEvidence(finding.Message, 180);
                    if (message.Length == 0)
                    {
                        continue;
                    }

                    Add(bullets, $"Fix {NormalizeEvidence(finding.Severity, 20)} finding at {NormalizeEvidence(finding.Location, 100)}: {message}");
                }
            }
            else if (request.Trigger == KnowledgeAutoCurationTrigger.TaskCompleted && acceptance.Length > 0)
            {
                Add(bullets, $"Meet the acceptance criteria for \"{task}\": {acceptance}");
            }
        }
        else if (string.Equals(key, KnowledgeAutoCuratorKeys.ReviewerGuidelines, StringComparison.Ordinal))
        {
            if (request.Trigger == KnowledgeAutoCurationTrigger.ReviewRejected)
            {
                Add(bullets, $"Review \"{task}\" against its acceptance criteria and cite a file:line for every blocker.");
                if (feedback.Length > 0)
                {
                    Add(bullets, $"Previous rejection feedback: {feedback}");
                }
            }
            else if (request.Trigger == KnowledgeAutoCurationTrigger.TaskCompleted)
            {
                Add(bullets, $"Keep review evidence and the acceptance criteria current when a task completes (\"{task}\").");
            }
        }
        else if (string.Equals(key, KnowledgeAutoCuratorKeys.OrchestratorGuidelines, StringComparison.Ordinal))
        {
            if (request.Trigger == KnowledgeAutoCurationTrigger.ReviewRejected)
            {
                Add(bullets, feedback.Length > 0
                    ? $"A rejected task needs a revised plan: {feedback}"
                    : $"A rejected task needs a revised plan before it is delegated again (\"{task}\").");
            }
            else if (request.Trigger is KnowledgeAutoCurationTrigger.TaskCompleted
                     or KnowledgeAutoCurationTrigger.GoalCompleted)
            {
                Add(bullets, summary.Length > 0
                    ? $"Completed \"{task}\": {summary}"
                    : $"Completed \"{task}\".");
            }
        }

        return Merge(current, bullets);
    }

    private static IReadOnlyList<string> CurrentBullets(
        IReadOnlyDictionary<string, KnowledgeDocument> currentByKey,
        string key)
    {
        if (!currentByKey.TryGetValue(key, out var document) ||
            string.IsNullOrWhiteSpace(document.Body))
        {
            return [];
        }

        return ParseBullets(document.Body);
    }

    private List<string> Merge(IReadOnlyList<string> current, IEnumerable<string> additions)
    {
        var merged = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var bullet in additions.Concat(current))
        {
            var normalized = NormalizeBullet(bullet);
            if (normalized.Length == 0 || !seen.Add(normalized))
            {
                continue;
            }

            merged.Add(normalized);
            if (merged.Count >= Math.Max(1, _options.MaxBullets))
            {
                break;
            }
        }

        return merged;
    }

    private static List<string> ParseBullets(string body)
    {
        var bullets = new List<string>();
        foreach (var line in body.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (trimmed.Length < 2 || trimmed[0] != '-')
            {
                continue;
            }

            var value = trimmed[1..].Trim();
            if (value.Length > 0)
            {
                bullets.Add(value);
            }
        }

        return bullets;
    }

    private List<string> NormalizeBullets(IEnumerable<string>? bullets)
    {
        var normalized = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var bullet in bullets ?? [])
        {
            var value = NormalizeBullet(bullet);
            if (value.Length == 0 || !seen.Add(value))
            {
                continue;
            }

            normalized.Add(value);
            if (normalized.Count > Math.Max(1, _options.MaxBullets))
            {
                break;
            }
        }

        return normalized;
    }

    private string NormalizeBullet(string? value)
    {
        var text = KnowledgeText.Clean(value)
            .Replace('\n', ' ')
            .Replace('\t', ' ');
        text = WhitespaceRegex().Replace(text, " ").Trim();
        text = text.TrimStart('-', '*', '#', ' ');
        if (text.Length == 0)
        {
            return string.Empty;
        }

        var maximum = Math.Max(16, _options.MaxBulletLength);
        return text.Length <= maximum ? text : text[..maximum].TrimEnd();
    }

    private static string NormalizeEvidence(string? value, int maximum)
    {
        var text = KnowledgeText.Clean(value)
            .Replace('\n', ' ')
            .Replace('\t', ' ');
        text = WhitespaceRegex().Replace(text, " ").Trim();
        if (text.Length == 0)
        {
            return string.Empty;
        }

        return text.Length <= maximum ? text : text[..maximum].TrimEnd();
    }

    private static void Add(List<string> bullets, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            bullets.Add(value.Trim());
        }
    }

    private static string FirstNonEmpty(params string[] values) =>
        values.FirstOrDefault(value => value.Length > 0) ?? string.Empty;

    private static string BuildBody(IReadOnlyList<string> bullets) =>
        string.Join('\n', bullets.Select(bullet => "- " + bullet));

    private bool TryValidateShape(
        KnowledgeAutoCurationGuideline guideline,
        string key,
        IReadOnlyList<Role> roles,
        out Role? role,
        out string reason)
    {
        role = null;
        reason = "The guideline shape is invalid.";

        if (guideline.Scope == KnowledgeScope.Project)
        {
            if (!string.Equals(key, KnowledgeAutoCuratorKeys.ProjectGuidelines, StringComparison.Ordinal))
            {
                reason = "A project-scoped auto-curated document must use the project stable key.";
                return false;
            }

            if (guideline.RoleId is not null)
            {
                reason = "Project-scoped knowledge cannot name a role.";
                return false;
            }

            reason = string.Empty;
            return true;
        }

        if (guideline.Scope != KnowledgeScope.Role)
        {
            reason = "The guideline scope is not Project or Role.";
            return false;
        }

        if (!string.Equals(key, KnowledgeAutoCuratorKeys.ProgrammerGuidelines, StringComparison.Ordinal) &&
            !string.Equals(key, KnowledgeAutoCuratorKeys.ReviewerGuidelines, StringComparison.Ordinal) &&
            !string.Equals(key, KnowledgeAutoCuratorKeys.OrchestratorGuidelines, StringComparison.Ordinal))
        {
            reason = "A role-scoped auto-curated document must use one of the canonical role keys.";
            return false;
        }

        if (guideline.RoleId is not { } roleId)
        {
            reason = "Role-scoped knowledge must name its role id.";
            return false;
        }

        role = roles.FirstOrDefault(candidate => candidate.Id == roleId);
        if (role is null)
        {
            reason = "The named role does not exist.";
            return false;
        }

        if (!string.Equals(
                KnowledgeAutoCuratorKeys.RoleKey(role.Name),
                key,
                StringComparison.Ordinal))
        {
            reason = "The role id does not match the stable role key.";
            return false;
        }

        reason = string.Empty;
        return true;
    }

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();
}
