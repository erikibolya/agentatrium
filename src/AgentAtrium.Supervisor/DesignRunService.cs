using System.Diagnostics;
using AgentAtrium.Core.Design;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Processes;
using AgentAtrium.Core.Runs;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Design;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Supervisor;

/// <summary>One completed design run that must be rendered instead of verified.</summary>
public sealed record DesignRunContext(
    Project Project,
    TaskItem Task,
    WorktreeHandle Handle,
    Run Run,
    string CommitSha);

/// <summary>The render outcome the executor turns into a run outcome.</summary>
public sealed record DesignRunOutcome(bool Succeeded, string? Feedback, bool Infrastructure = false)
{
    public static DesignRunOutcome Ok() => new(true, null);

    public static DesignRunOutcome Failed(string feedback) => new(false, feedback);

    public static DesignRunOutcome InfrastructureFailure(string feedback) => new(false, feedback, true);
}

/// <summary>
/// Runs the design phase of one design task: prove the allowed paths, validate the manifest, run
/// the adapter, store the variants with hashes and move the study to Review. It never runs the
/// project verify command, never starts the code reviewer and never merges.
/// </summary>
public interface IDesignRunService
{
    Task<DesignRunOutcome> RunAsync(
        DesignRunContext context,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class DesignRunService(
    IDbContextFactory<AtriumDbContext> factory,
    DesignAdapterRegistry adapters,
    IDesignArtifactStore artifacts,
    ICommandRunner commands,
    IRunEventSink events,
    IOptions<DesignStudioOptions> options,
    TimeProvider time,
    ILogger<DesignRunService> logger) : IDesignRunService
{
    public const string VariantsReadyEventType = "design.variants_ready";
    public const string RenderFailedEventType = "design.render_failed";

    private const int MaxFeedbackBytes = 4 * 1024;
    private static readonly TimeSpan ChangedPathsTimeout = TimeSpan.FromSeconds(60);

    private readonly DesignStudioOptions _options = options.Value;

    public async Task<DesignRunOutcome> RunAsync(
        DesignRunContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!_options.Enabled)
        {
            return await FailAsync(
                context,
                null,
                "Design Studio is disabled (DesignStudio:Enabled=false); a design task cannot render.",
                DesignStudyStatus.BriefApproved,
                cancellationToken);
        }

        DesignStudy? study;
        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            study = await db.DesignStudies
                .Include(row => row.Task)
                .Include(row => row.Variants)
                .SingleOrDefaultAsync(
                    row => row.TaskId == context.Task.Id && row.ProjectId == context.Project.Id,
                    cancellationToken);
        }

        if (study is null)
        {
            return await FailAsync(
                context,
                null,
                "The design task has no design study row; the run was not rendered.",
                null,
                cancellationToken);
        }

        if (study.Status is DesignStudyStatus.Approved
            or DesignStudyStatus.Rejected
            or DesignStudyStatus.Cancelled)
        {
            return await FailAsync(
                context,
                study,
                $"The design study is {study.Status}; a closed study cannot render a new variant.",
                null,
                cancellationToken);
        }

        var adapter = adapters.Resolve(study.AdapterKey);
        if (adapter is null)
        {
            return await FailAsync(
                context,
                study,
                $"No design adapter named '{study.AdapterKey}' is registered. Available adapters: {string.Join(", ", adapters.Keys)}.",
                study.Status,
                cancellationToken);
        }

        await SetStudyStatusAsync(study.Id, DesignStudyStatus.Generating, cancellationToken);

        var changedPaths = await ReadChangedPathsAsync(context, cancellationToken);
        if (changedPaths.Failure is not null)
        {
            return await FailAsync(
                context,
                study,
                changedPaths.Failure,
                DesignStudyStatus.BriefApproved,
                cancellationToken,
                changedPaths.Infrastructure);
        }

        var validation = new DesignValidationContext(
            context.Handle.Path,
            context.Project.Id,
            study.Id,
            study.Round,
            changedPaths.Paths);

        var stopwatch = Stopwatch.StartNew();
        var validationResult = await adapter.ValidateAsync(validation, cancellationToken);
        if (!validationResult.Succeeded)
        {
            return await FailAsync(
                context,
                study,
                "The design variant failed validation: " + validationResult.Describe(),
                DesignStudyStatus.BriefApproved,
                cancellationToken);
        }

        var outputRoot = Path.Combine(
            Path.GetTempPath(),
            "atrium-design",
            context.Run.Id.ToString("N"),
            Guid.NewGuid().ToString("N"));

        DesignRenderResult render;
        try
        {
            render = await adapter.RenderAsync(
                new DesignRenderContext(validation, outputRoot),
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Design adapter {Adapter} threw while rendering study {StudyId} round {Round}.",
                adapter.Key,
                study.Id,
                study.Round);
            render = DesignRenderResult.Failed(
            [
                new DesignValidationIssue(
                    "render_failed",
                    "The design renderer failed unexpectedly: " + ex.GetType().Name + ": " + ex.Message)
            ]);
        }
        finally
        {
            TryDelete(outputRoot);
        }

        stopwatch.Stop();

        if (!render.Succeeded)
        {
            return await FailAsync(
                context,
                study,
                "The design variant failed to render: " + render.Describe(),
                DesignStudyStatus.BriefApproved,
                cancellationToken);
        }

        var stored = new List<(DesignVariant Row, Guid Id, DesignStoredVariant Artifact)>();
        try
        {
            for (var index = 0; index < render.Variants.Count; index++)
            {
                var variant = render.Variants[index];
                var variantId = Guid.NewGuid();
                var artifact = await artifacts.SaveAsync(
                    context.Project.Id,
                    study.Id,
                    study.Round,
                    variantId,
                    variant,
                    cancellationToken);
                var row = new DesignVariant
                {
                    Id = variantId,
                    StudyId = study.Id,
                    Round = study.Round,
                    Index = index,
                    Name = variant.Name,
                    Rationale = variant.Rationale,
                    ComponentPath = variant.ComponentPath,
                    RenderPath = artifact.RenderPath,
                    CssPath = artifact.CssPath,
                    ContentHash = artifact.ContentHash,
                    Status = DesignVariantStatus.Rendered,
                    CreatedAt = time.GetUtcNow()
                };

                stored.Add((row, variantId, artifact));
            }
        }
        catch (Exception ex) when (ex is DesignArtifactStoreException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(
                ex,
                "Storing design variants for study {StudyId} round {Round} failed.",
                study.Id,
                study.Round);
            return await FailAsync(
                context,
                study,
                "The design artifacts could not be stored: " + ex.Message,
                DesignStudyStatus.BriefApproved,
                cancellationToken);
        }

        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            var tracked = await db.DesignStudies
                .Include(row => row.Variants)
                .SingleAsync(row => row.Id == study.Id, cancellationToken);

            if (tracked.Status is DesignStudyStatus.Approved
                or DesignStudyStatus.Rejected
                or DesignStudyStatus.Cancelled)
            {
                return await FailAsync(
                    context,
                    study,
                    $"The design study became {tracked.Status} while rendering; the variants were not published.",
                    null,
                    cancellationToken);
            }

            var existing = tracked.Variants
                .Where(variant => variant.Round == study.Round)
                .ToArray();
            if (existing.Length > 0)
            {
                db.DesignVariants.RemoveRange(existing);
            }

            db.DesignVariants.AddRange(stored.Select(item => item.Row));
            tracked.Status = DesignStudyStatus.Review;
            tracked.UpdatedAt = time.GetUtcNow();
            await db.SaveChangesAsync(cancellationToken);
        }

        await EmitAsync(
            context.Run.Id,
            VariantsReadyEventType,
            new
            {
                projectId = context.Project.Id,
                studyId = study.Id,
                round = study.Round,
                adapterKey = adapter.Key,
                durationMs = (int)Math.Min(int.MaxValue, stopwatch.Elapsed.TotalMilliseconds),
                variants = stored.Select(item => new
                {
                    variantId = item.Id,
                    item.Row.Name,
                    item.Row.Index,
                    item.Row.ComponentPath,
                    item.Row.RenderPath,
                    item.Row.CssPath,
                    item.Row.ContentHash
                }).ToArray()
            });

        logger.LogInformation(
            "Design study {StudyId} round {Round} rendered {Count} variants through {Adapter} in {DurationMs} ms.",
            study.Id,
            study.Round,
            stored.Count,
            adapter.Key,
            stopwatch.ElapsedMilliseconds);

        return DesignRunOutcome.Ok();
    }

    private async Task<(IReadOnlyList<string> Paths, string? Failure, bool Infrastructure)> ReadChangedPathsAsync(
        DesignRunContext context,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(context.Handle.BaseRef))
        {
            return ([], "The worktree has no base ref, so the allowed-path contract cannot be checked.", false);
        }

        // --no-renames makes a move show its old and new path, so a production file cannot leave
        // the allowlist inside a rename record.
        var commandLine = $"git diff --name-only --no-renames \"{context.Handle.BaseRef}...{context.CommitSha}\"";
        CommandResult result;
        try
        {
            result = await commands.RunAsync(
                commandLine,
                context.Handle.Path,
                ChangedPathsTimeout,
                environment: null,
                cancellationToken);
        }
        catch (CommandExecutionException ex)
        {
            return ([], $"The changed paths could not be read: {ex.Message}", false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }

        if (result.InfrastructureFailure)
        {
            return (
                [],
                "The changed paths could not be read through the worker lane: " + result.Stderr,
                true);
        }

        if (result.TimedOut)
        {
            return ([], "Reading the changed paths timed out.", true);
        }

        if (!result.Succeeded)
        {
            return (
                [],
                $"git diff failed with code {result.ExitCode}: {result.Stderr}",
                false);
        }

        var paths = result.Stdout
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(path => path.Length > 0)
            .ToArray();

        return (paths, null, false);
    }

    private async Task<DesignRunOutcome> FailAsync(
        DesignRunContext context,
        DesignStudy? study,
        string feedback,
        DesignStudyStatus? restoreStatus,
        CancellationToken cancellationToken,
        bool infrastructure = false)
    {
        var capped = Cap(feedback, MaxFeedbackBytes);
        var studyId = study?.Id;

        if (studyId is { } id && restoreStatus is { } status)
        {
            await SetStudyStatusAsync(id, status, cancellationToken);
        }

        await EmitAsync(
            context.Run.Id,
            RenderFailedEventType,
            new
            {
                projectId = context.Project.Id,
                studyId,
                round = study?.Round,
                adapterKey = study?.AdapterKey,
                message = capped
            });

        logger.LogWarning(
            "Design render failed for task {TaskId} study {StudyId}: {Feedback}",
            context.Task.Id,
            studyId,
            capped);

        return infrastructure
            ? DesignRunOutcome.InfrastructureFailure(capped)
            : DesignRunOutcome.Failed(capped);
    }

    private async Task SetStudyStatusAsync(
        Guid studyId,
        DesignStudyStatus status,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            var study = await db.DesignStudies.SingleOrDefaultAsync(
                row => row.Id == studyId,
                cancellationToken);
            if (study is null
                || study.Status is DesignStudyStatus.Approved
                or DesignStudyStatus.Rejected
                or DesignStudyStatus.Cancelled)
            {
                return;
            }

            study.Status = status;
            study.UpdatedAt = time.GetUtcNow();
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The design study {StudyId} status could not be set to {Status}.", studyId, status);
        }
    }

    private async Task EmitAsync(Guid runId, string type, object payload)
    {
        try
        {
            await events.EmitAsync(runId, type, payload, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The design event {EventType} for run {RunId} could not be written.", type, runId);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A failed temp cleanup must not hide the render result.
        }
    }

    private static string Cap(string value, int max) =>
        value.Length <= max ? value : value[..max] + "…[truncated]";
}
