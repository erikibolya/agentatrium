using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using AgentAtrium.Web.Localization;

namespace AgentAtrium.Web.Services;

/// <summary>One file uploaded from the intake composer.</summary>
public sealed record IntakeAttachment(string FileName, string ContentType, byte[] Bytes);

/// <summary>The typed reason an intake message did not become a goal.</summary>
public enum IntakeFailure
{
    None = 0,
    AccessDenied,
    InvalidInput,
    ProjectMissing,
    OrchestratorMissing,
    AttachmentPathEscaped,
    WorkerUnavailable,
    WorkerCommandFailed,
    WorkerCommandTimedOut,
    AttachmentStoreFailed
}

/// <summary>The persisted goal created from one chat message.</summary>
public sealed record IntakeResult(
    bool Succeeded,
    Guid? TaskId,
    string? Error,
    IntakeFailure Failure = IntakeFailure.None)
{
    public static IntakeResult Created(Guid taskId) => new(true, taskId, null);
    public static IntakeResult Failed(string error) => new(false, null, error);
    public static IntakeResult Failed(IntakeFailure failure, string error) => new(false, null, error, failure);
}

/// <summary>
/// The chat-style task intake. One message becomes one goal assigned directly to the project's
/// Orchestrator; attachments are written into the checkout of every orchestrator that can claim
/// the goal (worker-local when the orchestrator resolves to a worker) and listed as relative
/// paths in the goal description.
/// </summary>
public interface ITaskIntakeService
{
    Task<IntakeResult> CreateAsync(
        Guid projectId,
        string message,
        IReadOnlyList<IntakeAttachment> attachments,
        decimal? budgetUsd = null,
        bool visualChange = false,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class TaskIntakeService(
    IDbContextFactory<AtriumDbContext> factory,
    IWorkerCommandBridge commands,
    TimeProvider time,
    IProjectAccess? access = null,
    IDesignService? designs = null) : ITaskIntakeService
{
    public const int MaxMessageLength = 8000;
    public const int MaxAttachments = 5;
    public const long MaxAttachmentBytes = 5 * 1024 * 1024;
    public const long MaxTotalAttachmentBytes = 10 * 1024 * 1024;

    public async Task<IntakeResult> CreateAsync(
        Guid projectId,
        string message,
        IReadOnlyList<IntakeAttachment> attachments,
        decimal? budgetUsd = null,
        bool visualChange = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(attachments);

        if (!await access.AllowsAsync(projectId, ProjectCapability.SubmitTask, cancellationToken))
        {
            return IntakeResult.Failed(IntakeFailure.AccessDenied, UiText.Messages.ProjectGone);
        }

        var text = message?.Trim() ?? string.Empty;
        if (text.Length is 0 or > MaxMessageLength)
        {
            return IntakeResult.Failed(
                IntakeFailure.InvalidInput,
                string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Messages.IntakeMessageInvalid, MaxMessageLength));
        }

        if (budgetUsd is < 0m)
        {
            return IntakeResult.Failed(
                IntakeFailure.InvalidInput,
                UiText.Messages.BudgetNotNegative);
        }

        if (attachments.Count > MaxAttachments)
        {
            return IntakeResult.Failed(
                IntakeFailure.InvalidInput,
                string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Intake.MaxAttachments, MaxAttachments));
        }

        var totalBytes = attachments.Sum(attachment => (long)attachment.Bytes.Length);
        if (totalBytes > MaxTotalAttachmentBytes ||
            attachments.Any(attachment => attachment.Bytes.Length > MaxAttachmentBytes))
        {
            return IntakeResult.Failed(IntakeFailure.InvalidInput, UiText.Messages.IntakeAttachmentTotal);
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var project = await db.Projects.AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == projectId, cancellationToken);
        if (project is null)
        {
            return IntakeResult.Failed(IntakeFailure.ProjectMissing, UiText.Messages.ProjectGone);
        }

        var now = time.GetUtcNow();

        // A normal message becomes an Orchestrator goal, so a claimable Orchestrator must exist
        // before any attachment is written. The executor resolves that agent's checkout as
        // AgentInstance.WorkerId ?? Project.DefaultWorkerId, so intake has to use the same rule;
        // the project default alone can be a different machine when the orchestrator has its own
        // worker. The eligibility predicates mirror the queue claim: expired temporary agents and
        // stopped boosts cannot claim, and a task-set boost never contains the id of a goal that
        // does not exist yet.
        //
        // A visual change opens a design study instead and never needs an Orchestrator; requiring
        // one here would block design intake.
        var orchestrators = new List<OrchestratorTarget>();
        if (!visualChange)
        {
            orchestrators = await db.Agents.AsNoTracking()
                .Where(agent => agent.ProjectId == projectId &&
                    agent.Role.Name == "Orchestrator" &&
                    (agent.TemporaryUntil == null || agent.TemporaryUntil > now) &&
                    (agent.TemporaryBoostId == null ||
                     (agent.TemporaryBoost != null &&
                      agent.TemporaryBoost.Status == TemporaryBoostStatus.Active &&
                      (agent.TemporaryBoost.ExpiresAt == null || agent.TemporaryBoost.ExpiresAt > now) &&
                      (agent.TemporaryBoost.Mode == TemporaryBoostMode.Duration ||
                       agent.TemporaryBoost.Mode == TemporaryBoostMode.Auto))))
                .OrderBy(agent => agent.DeskIndex)
                .ThenBy(agent => agent.Id)
                .Select(agent => new OrchestratorTarget(agent.RoleId, agent.WorkerId))
                .ToListAsync(cancellationToken);

            if (orchestrators.Count == 0)
            {
                return IntakeResult.Failed(
                    IntakeFailure.OrchestratorMissing,
                    UiText.Messages.NoOrchestrator);
            }
        }

        var goalId = Guid.CreateVersion7();
        var files = new List<IntakeFile>(attachments.Count);
        for (var index = 0; index < attachments.Count; index++)
        {
            var attachment = attachments[index];
            var relative = $".atrium/intake/{goalId:N}/{SafeFileName(attachment.FileName, index)}";
            files.Add(new IntakeFile(
                relative,
                Path.Combine(project.RepoPath, relative.Replace('/', Path.DirectorySeparatorChar)),
                attachment.Bytes));
        }

        var relativePaths = files.Select(file => file.RelativePath).ToList();

        // The goal has no agent yet and may be claimed by any idle orchestrator on the roster.
        // Write the files into every distinct checkout those agents resolve to, so the
        // repository-relative paths in the description are valid whichever one claims it.
        // A visual change has no Orchestrator yet; its design study reads the project default
        // checkout. A normal goal may be claimed by any idle orchestrator, so write the files
        // into every distinct checkout those agents resolve to.
        var targetWorkerIds = visualChange
            ? new List<Guid?> { project.DefaultWorkerId }
            : orchestrators
                .Select(agent => agent.WorkerId ?? project.DefaultWorkerId)
                .Distinct()
                .ToList();

        if (files.Count > 0 && targetWorkerIds.Contains(null))
        {
            var root = Path.GetFullPath(project.RepoPath);
            foreach (var file in files)
            {
                if (!Path.GetFullPath(file.ServerPath).StartsWith(root, StringComparison.Ordinal))
                {
                    return IntakeResult.Failed(
                        IntakeFailure.AttachmentPathEscaped,
                        UiText.Messages.AttachmentPathEscaped);
                }
            }
        }

        foreach (var targetWorkerId in targetWorkerIds)
        {
            // A per-agent worker is the orchestrator's own checkout; the project default is the
            // fallback. Tell the human which one is offline instead of blaming "the project".
            var orchestratorWorker = targetWorkerId is not null &&
                targetWorkerId != project.DefaultWorkerId;

            try
            {
                await StoreAttachmentsAsync(targetWorkerId, files, cancellationToken);
            }
            catch (WorkerUnavailableException ex)
            {
                return IntakeResult.Failed(
                    IntakeFailure.WorkerUnavailable,
                    string.Format(
                        System.Globalization.CultureInfo.CurrentCulture,
                        orchestratorWorker ? UiText.Messages.OrchestratorWorkerOffline : UiText.Messages.WorkerOffline,
                        ex.Message));
            }
            catch (WorkerCommandFailedException ex)
            {
                return IntakeResult.Failed(
                    IntakeFailure.WorkerCommandFailed,
                    string.Format(
                        System.Globalization.CultureInfo.CurrentCulture,
                        orchestratorWorker ? UiText.Messages.OrchestratorWorkerStoreFailed : UiText.Messages.WorkerStoreFailed,
                        ex.Message));
            }
            catch (WorkerCommandTimeoutException ex)
            {
                return IntakeResult.Failed(
                    IntakeFailure.WorkerCommandTimedOut,
                    string.Format(
                        System.Globalization.CultureInfo.CurrentCulture,
                        orchestratorWorker ? UiText.Messages.OrchestratorWorkerTimedOut : UiText.Messages.WorkerTimedOut,
                        ex.Message));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return IntakeResult.Failed(
                    IntakeFailure.AttachmentStoreFailed,
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Messages.AttachmentStoreFailed, ex.Message));
            }
        }

        var title = BuildTitle(text);
        var description = relativePaths.Count == 0
            ? text
            : text + "\n\n" + UiText.Messages.IntakeAttachmentHeading + "\n" +
                string.Join("\n", relativePaths.Select(path => "- " + path));

        // A visual request opens a design study with a Backlog design task. The admin still has to
        // approve the brief before the Designer can run; the intake never claims or runs it.
        if (visualChange)
        {
            if (designs is null)
            {
                return IntakeResult.Failed(UiText.Design.LoadFailed);
            }

            var study = await designs.CreateAsync(
                projectId,
                new DesignCreateInput
                {
                    Title = title,
                    Brief = description,
                    Priority = 2,
                    BudgetUsd = budgetUsd
                },
                cancellationToken: cancellationToken);

            return study.Succeeded && study.Study is { } created
                ? IntakeResult.Created(created.TaskId)
                : IntakeResult.Failed(study.Message ?? UiText.Design.SaveFailed);
        }

        // The board's active project and the signed-in account are the only source of the goal's
        // project and creator; a request body can neither choose nor override either.
        var creatorId = access is null ? null : await access.GetAccountIdAsync(cancellationToken);
        var goal = new TaskItem
        {
            Id = goalId,
            ProjectId = projectId,
            RoleId = orchestrators[0].RoleId,
            Title = title,
            Description = description,
            AcceptanceCriteria = UiText.Board.GoalAcceptanceCriteria,
            Status = WorkItemStatus.Ready,
            Priority = 2,
            Attempts = 0,
            MaxAttempts = 3,
            BudgetUsd = budgetUsd,
            OwnerAccountId = creatorId,
            CreatedByAccountId = creatorId,
            CreatedAt = now,
            AvailableAt = now
        };

        db.TaskItems.Add(goal);
        await db.SaveChangesAsync(cancellationToken);
        return IntakeResult.Created(goal.Id);
    }

    private async Task StoreAttachmentsAsync(
        Guid? targetWorkerId,
        IReadOnlyList<IntakeFile> files,
        CancellationToken cancellationToken)
    {
        foreach (var file in files)
        {
            if (targetWorkerId is { } workerId)
            {
                await commands.EnqueueAndWaitAsync(
                    workerId,
                    WorkerCommandKinds.FileWrite,
                    new WorkerFileWriteRequest(
                        file.ServerPath,
                        Convert.ToBase64String(file.Bytes),
                        Overwrite: true),
                    WorkerCommandTimeouts.FileWrite,
                    cancellationToken);
                continue;
            }

            var full = Path.GetFullPath(file.ServerPath);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllBytesAsync(full, file.Bytes, cancellationToken);
        }
    }

    private sealed record OrchestratorTarget(Guid RoleId, Guid? WorkerId);

    private static string BuildTitle(string message)
    {
        var firstLine = message
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault()?
            .Trim() ?? "New request";
        var title = string.Join(' ', firstLine.Split(
            (char[]?)null,
            StringSplitOptions.RemoveEmptyEntries));
        return title.Length <= 160 ? title : title[..157] + "…";
    }

    private static string SafeFileName(string? fileName, int index)
    {
        var name = Path.GetFileName(fileName ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            return $"attachment-{index + 1}";
        }

        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(name.Select(character =>
            invalid.Contains(character) || character is '/' or '\\' ? '_' : character).ToArray());
        return safe.Length <= 120 ? safe : safe[..120];
    }

    private sealed record IntakeFile(string RelativePath, string ServerPath, byte[] Bytes);
}
