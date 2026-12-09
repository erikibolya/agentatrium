using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using AgentAtrium.Web.Localization;

namespace AgentAtrium.Web.Services;

/// <summary>One file uploaded from the intake composer.</summary>
public sealed record IntakeAttachment(string FileName, string ContentType, byte[] Bytes);

/// <summary>The persisted goal created from one chat message.</summary>
public sealed record IntakeResult(bool Succeeded, Guid? TaskId, string? Error)
{
    public static IntakeResult Created(Guid taskId) => new(true, taskId, null);
    public static IntakeResult Failed(string error) => new(false, null, error);
}

/// <summary>
/// The chat-style task intake. One message becomes one goal assigned directly to the project's
/// Orchestrator; attachments are written beside the project checkout (worker-local when the
/// project has a worker) and listed as relative paths in the goal description.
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
    WorkerCommandService commands,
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
            return IntakeResult.Failed(UiText.Messages.ProjectGone);
        }

        var text = message?.Trim() ?? string.Empty;
        if (text.Length is 0 or > MaxMessageLength)
        {
            return IntakeResult.Failed(
                string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Messages.IntakeMessageInvalid, MaxMessageLength));
        }

        if (budgetUsd is < 0m)
        {
            return IntakeResult.Failed(
                UiText.Messages.BudgetNotNegative);
        }

        if (attachments.Count > MaxAttachments)
        {
            return IntakeResult.Failed(string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Intake.MaxAttachments, MaxAttachments));
        }

        var totalBytes = attachments.Sum(attachment => (long)attachment.Bytes.Length);
        if (totalBytes > MaxTotalAttachmentBytes ||
            attachments.Any(attachment => attachment.Bytes.Length > MaxAttachmentBytes))
        {
            return IntakeResult.Failed(UiText.Messages.IntakeAttachmentTotal);
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var project = await db.Projects.AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == projectId, cancellationToken);
        if (project is null)
        {
            return IntakeResult.Failed(UiText.Messages.ProjectGone);
        }

        // A normal message becomes an Orchestrator goal, so its role must exist before any
        // attachment is written. A visual change opens a design study instead and never needs an
        // Orchestrator; requiring one here would block design intake.
        Guid? orchestratorRoleId = null;
        if (!visualChange)
        {
            orchestratorRoleId = await db.Agents.AsNoTracking()
                .Where(agent => agent.ProjectId == projectId &&
                    agent.Role.Name == "Orchestrator")
                .OrderBy(agent => agent.DeskIndex)
                .ThenBy(agent => agent.Id)
                .Select(agent => (Guid?)agent.RoleId)
                .FirstOrDefaultAsync(cancellationToken);

            if (orchestratorRoleId is null)
            {
                return IntakeResult.Failed(
                    UiText.Messages.NoOrchestrator);
            }
        }

        var goalId = Guid.CreateVersion7();
        var relativePaths = new List<string>(attachments.Count);

        try
        {
            for (var index = 0; index < attachments.Count; index++)
            {
                var attachment = attachments[index];
                var safeName = SafeFileName(attachment.FileName, index);
                var relative = $".atrium/intake/{goalId:N}/{safeName}";
                var serverPath = Path.Combine(
                    project.RepoPath,
                    relative.Replace('/', Path.DirectorySeparatorChar));

                if (project.DefaultWorkerId is { } workerId)
                {
                    await commands.EnqueueAndWaitAsync(
                        workerId,
                        WorkerCommandKinds.FileWrite,
                        new WorkerFileWriteRequest(
                            serverPath,
                            Convert.ToBase64String(attachment.Bytes),
                            Overwrite: true),
                        WorkerCommandTimeouts.FileWrite,
                        cancellationToken);
                }
                else
                {
                    var root = Path.GetFullPath(project.RepoPath);
                    var full = Path.GetFullPath(serverPath);
                    if (!full.StartsWith(root, StringComparison.Ordinal))
                    {
                        return IntakeResult.Failed(UiText.Messages.AttachmentPathEscaped);
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                    await File.WriteAllBytesAsync(full, attachment.Bytes, cancellationToken);
                }

                relativePaths.Add(relative);
            }
        }
        catch (WorkerUnavailableException ex)
        {
            return IntakeResult.Failed(string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Messages.WorkerOffline, ex.Message));
        }
        catch (WorkerCommandFailedException ex)
        {
            return IntakeResult.Failed(string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Messages.WorkerStoreFailed, ex.Message));
        }
        catch (WorkerCommandTimeoutException ex)
        {
            return IntakeResult.Failed(string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Messages.WorkerTimedOut, ex.Message));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return IntakeResult.Failed(string.Format(System.Globalization.CultureInfo.CurrentCulture, UiText.Messages.AttachmentStoreFailed, ex.Message));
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
        var now = time.GetUtcNow();
        var goal = new TaskItem
        {
            Id = goalId,
            ProjectId = projectId,
            RoleId = orchestratorRoleId!.Value,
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
}
