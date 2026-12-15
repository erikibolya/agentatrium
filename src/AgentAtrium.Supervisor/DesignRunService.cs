using System.Diagnostics;
using AgentAtrium.Core.Design;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Processes;
using AgentAtrium.Core.Runs;
using AgentAtrium.Core.Workers;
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
/// A server-local run (<c>Run.WorkerId == null</c>) reads its worktree directly. A worker-owned run
/// sends <c>design.render</c> to the worker and never opens the server path.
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
    ILogger<DesignRunService> logger,
    DesignRenderEngine? renderEngine = null,
    IDesignWorkerRenderer? workerRenderer = null) : IDesignRunService
{
    public const string VariantsReadyEventType = "design.variants_ready";
    public const string RenderFailedEventType = "design.render_failed";

    private const int MaxFeedbackBytes = 4 * 1024;

    private readonly DesignStudioOptions _options = options.Value;
    private readonly DesignRenderEngine _renderEngine =
        renderEngine ?? new DesignRenderEngine(adapters, options);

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

        var stopwatch = Stopwatch.StartNew();
        IReadOnlyList<DesignRenderedVariant> renderedVariants;
        IReadOnlyDictionary<string, string>? expectedHashes = null;

        if (context.Run.WorkerId is { } workerId)
        {
            if (workerRenderer is null)
            {
                return await FailAsync(
                    context,
                    study,
                    "No worker design renderer is configured, so the worker-owned design run cannot render. Register IDesignWorkerRenderer in the Web host.",
                    DesignStudyStatus.BriefApproved,
                    cancellationToken,
                    infrastructure: true);
            }

            WorkerDesignRenderResult workerResult;
            try
            {
                workerResult = await workerRenderer.RenderAsync(
                    new DesignWorkerRenderRequest(
                        workerId,
                        new WorkerDesignRenderPayload(
                            context.Project.Id,
                            study.Id,
                            context.Handle.Path,
                            adapter.Key,
                            study.Round,
                            study.VariantCount,
                            context.Handle.BaseRef,
                            context.CommitSha,
                            context.Run.Id,
                            context.Task.Id)),
                    cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "The worker design render for study {StudyId} round {Round} failed on worker {WorkerId}.",
                    study.Id,
                    study.Round,
                    workerId);
                return await FailAsync(
                    context,
                    study,
                    ex.Message,
                    DesignStudyStatus.BriefApproved,
                    cancellationToken,
                    infrastructure: true);
            }

            if (!workerResult.Succeeded)
            {
                return await FailAsync(
                    context,
                    study,
                    string.IsNullOrWhiteSpace(workerResult.Error)
                        ? "The worker design render failed without a message."
                        : workerResult.Error,
                    DesignStudyStatus.BriefApproved,
                    cancellationToken,
                    workerResult.InfrastructureFailure);
            }

            try
            {
                renderedVariants = workerResult.Variants
                    .Select(variant => variant.ToRenderedVariant())
                    .ToArray();
                expectedHashes = workerResult.Variants.ToDictionary(
                    variant => variant.Id,
                    variant => variant.ContentHash,
                    StringComparer.Ordinal);
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException)
            {
                return await FailAsync(
                    context,
                    study,
                    "The worker returned an invalid design render result: " + ex.Message,
                    DesignStudyStatus.BriefApproved,
                    cancellationToken);
            }
        }
        else
        {
            var changedPaths = await DesignChangedPathsReader.ReadAsync(
                commands,
                context.Handle.Path,
                context.Handle.BaseRef,
                context.CommitSha,
                cancellationToken);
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

            var engineResult = await _renderEngine.RenderAsync(
                new DesignEngineRequest(
                    context.Handle.Path,
                    context.Project.Id,
                    study.Id,
                    study.Round,
                    study.VariantCount,
                    adapter.Key,
                    changedPaths.Paths),
                cancellationToken);

            if (!engineResult.Succeeded)
            {
                return await FailAsync(
                    context,
                    study,
                    engineResult.Failure ?? "The design variant could not be rendered.",
                    DesignStudyStatus.BriefApproved,
                    cancellationToken,
                    engineResult.Infrastructure);
            }

            renderedVariants = engineResult.Variants;
        }

        stopwatch.Stop();

        if (renderedVariants.Count == 0)
        {
            return await FailAsync(
                context,
                study,
                "The design render produced no variants.",
                DesignStudyStatus.BriefApproved,
                cancellationToken);
        }

        var stored = new List<(DesignVariant Row, Guid Id, DesignStoredVariant Artifact)>();
        try
        {
            for (var index = 0; index < renderedVariants.Count; index++)
            {
                var variant = renderedVariants[index];
                var variantId = Guid.NewGuid();
                var artifact = await artifacts.SaveAsync(
                    context.Project.Id,
                    study.Id,
                    study.Round,
                    variantId,
                    variant,
                    cancellationToken);

                if (expectedHashes is not null
                    && expectedHashes.TryGetValue(variant.Id, out var expectedHash)
                    && !string.Equals(expectedHash, artifact.ContentHash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new DesignArtifactStoreException(
                        $"The worker content hash for variant '{variant.Id}' does not match the stored artifact.");
                }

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
                cancellationToken,
                infrastructure: ex is IOException or UnauthorizedAccessException);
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

    private static string Cap(string value, int max) =>
        value.Length <= max ? value : value[..max] + "…[truncated]";
}
