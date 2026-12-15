using AgentAtrium.Core.Design;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Processes;
using AgentAtrium.Core.Runs;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Design;
using AgentAtrium.Web.Localization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Web.Services;

/// <summary>Result of rebuilding one stored design variant artifact from retained source.</summary>
public sealed record DesignVariantRecoveryResult(
    bool Succeeded,
    DesignVariantView? Variant,
    DesignError Error,
    string? Message)
{
    public static DesignVariantRecoveryResult Ok(DesignVariantView variant) =>
        new(true, variant, DesignError.None, null);

    public static DesignVariantRecoveryResult Failed(DesignError error, string message) =>
        new(false, null, error, message);
}

/// <summary>
/// Rebuilds a variant whose stored artifact files disappeared. The retained design worktree
/// (or, when it was pruned, the retained design branch/commit checked out into a temporary
/// detached worktree) is re-rendered through the existing <see cref="DesignRenderEngine"/> and
/// the output is written back through <see cref="IDesignArtifactStore"/>. Only a project manager
/// may trigger a rebuild.
/// </summary>
public interface IDesignVariantRecoveryService
{
    Task<DesignVariantRecoveryResult> RebuildVariantAsync(
        Guid projectId,
        Guid studyId,
        Guid variantId,
        Guid? actorAccountId = null,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class DesignVariantRecoveryService(
    IDbContextFactory<AtriumDbContext> factory,
    IDesignArtifactStore artifacts,
    DesignRenderEngine renderEngine,
    ICommandRunner commands,
    IProjectAccess? access = null,
    IDesignPreviewService? previews = null,
    IDesignWorkerRenderer? workerRenderer = null,
    TimeProvider? time = null,
    ILogger<DesignVariantRecoveryService>? logger = null) : IDesignVariantRecoveryService
{
    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(60);

    public async Task<DesignVariantRecoveryResult> RebuildVariantAsync(
        Guid projectId,
        Guid studyId,
        Guid variantId,
        Guid? actorAccountId = null,
        CancellationToken cancellationToken = default)
    {
        if (!await access.AllowsAsync(projectId, ProjectCapability.ManageProject, cancellationToken))
        {
            return NotFound();
        }

        DesignStudy? study;
        DesignVariant? variant;
        Run? run;
        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            study = await db.DesignStudies
                .AsNoTracking()
                .Include(row => row.Project)
                .SingleOrDefaultAsync(
                    row => row.Id == studyId && row.ProjectId == projectId,
                    cancellationToken);
            if (study is null)
            {
                return NotFound();
            }

            variant = await db.DesignVariants
                .AsNoTracking()
                .SingleOrDefaultAsync(
                    row => row.Id == variantId && row.StudyId == studyId,
                    cancellationToken);
            if (variant is null)
            {
                return DesignVariantRecoveryResult.Failed(
                    DesignError.VariantNotFound,
                    UiText.Design.VariantNotFound);
            }

            if (variant.Status is not (DesignVariantStatus.Rendered or DesignVariantStatus.Selected))
            {
                return DesignVariantRecoveryResult.Failed(
                    DesignError.VariantNotRendered,
                    UiText.Design.VariantNotRendered);
            }

            run = await db.Runs
                .AsNoTracking()
                .Where(row => row.TaskId == study.TaskId && row.Status == RunStatus.Succeeded)
                .OrderByDescending(row => row.EndedAt ?? row.StartedAt)
                .ThenByDescending(row => row.Id)
                .FirstOrDefaultAsync(cancellationToken);
        }

        IReadOnlyList<DesignRenderedVariant> rendered;
        var temporaryWorktree = (string?)null;
        var repositoryPath = study.Project.RepoPath;
        try
        {
            if (run?.WorkerId is { } workerId)
            {
                rendered = await RenderOnWorkerAsync(study, variant, run, workerId, cancellationToken);
            }
            else
            {
                var source = await ResolveLocalSourceAsync(
                    study,
                    variant,
                    run,
                    cancellationToken);
                if (source.Failure is not null)
                {
                    return source.Failure;
                }

                temporaryWorktree = source.TemporaryWorktree;
                if (temporaryWorktree is not null)
                {
                    repositoryPath = study.Project.RepoPath;
                }

                var engineResult = await renderEngine.RenderAsync(
                    new DesignEngineRequest(
                        source.WorktreePath!,
                        study.ProjectId,
                        study.Id,
                        variant.Round,
                        study.VariantCount,
                        study.AdapterKey,
                        []),
                    cancellationToken);
                if (!engineResult.Succeeded)
                {
                    return DesignVariantRecoveryResult.Failed(
                        DesignError.VariantRebuildFailed,
                        engineResult.Failure ?? "The design variant could not be rebuilt.");
                }

                rendered = engineResult.Variants;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(
                ex,
                "Rebuilding design variant {VariantId} of study {StudyId} failed.",
                variant.Id,
                study.Id);
            return DesignVariantRecoveryResult.Failed(
                DesignError.VariantRebuildFailed,
                "The design variant could not be rebuilt: " + ex.Message);
        }
        finally
        {
            if (temporaryWorktree is not null && !string.IsNullOrWhiteSpace(repositoryPath))
            {
                await RemoveTemporaryWorktreeAsync(repositoryPath, temporaryWorktree);
            }
        }

        var selected = SelectRenderedVariant(rendered, variant);
        if (selected is null)
        {
            return DesignVariantRecoveryResult.Failed(
                DesignError.VariantRebuildFailed,
                $"The retained design source no longer produces variant '{variant.Name}'.");
        }

        var integrity = DesignRenderOutputGuard.Validate(selected).ToList();
        if (!DesignRenderOutputGuard.HasVariantMarker(selected))
        {
            integrity.Add(new DesignValidationIssue(
                "render_output_invalid",
                $"Variant '{selected.Id}' has no data-design-variant marker; it is not a rendered variant document."));
        }

        if (integrity.Count > 0)
        {
            return DesignVariantRecoveryResult.Failed(
                DesignError.VariantRebuildFailed,
                "The rebuilt preview is not real rendered markup: "
                    + string.Join(" ", integrity.Select(issue => issue.Message)));
        }

        DesignStoredVariant stored;
        try
        {
            stored = await artifacts.SaveAsync(
                study.ProjectId,
                study.Id,
                variant.Round,
                variant.Id,
                selected,
                cancellationToken);
        }
        catch (DesignArtifactStoreException ex)
        {
            return DesignVariantRecoveryResult.Failed(
                DesignError.VariantRebuildFailed,
                "The rebuilt design artifact could not be stored: " + ex.Message);
        }
        catch (IOException ex)
        {
            return DesignVariantRecoveryResult.Failed(
                DesignError.VariantRebuildFailed,
                "The rebuilt design artifact could not be stored: " + ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return DesignVariantRecoveryResult.Failed(
                DesignError.VariantRebuildFailed,
                "The rebuilt design artifact could not be stored: " + ex.Message);
        }

        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            var trackedStudy = await db.DesignStudies.SingleAsync(
                row => row.Id == study.Id && row.ProjectId == study.ProjectId,
                cancellationToken);
            var trackedVariant = await db.DesignVariants.SingleAsync(
                row => row.Id == variant.Id && row.StudyId == study.Id,
                cancellationToken);

            trackedVariant.RenderPath = stored.RenderPath;
            trackedVariant.CssPath = stored.CssPath;
            trackedVariant.ContentHash = stored.ContentHash;
            trackedStudy.UpdatedAt = (time ?? TimeProvider.System).GetUtcNow();
            await db.SaveChangesAsync(cancellationToken);
        }

        // A live preview container mounts the old variant folder. The store replaced that folder,
        // so the running instance is stale and must not keep serving the previous content.
        await StopStalePreviewAsync(study.ProjectId, study.Id, actorAccountId, cancellationToken);

        logger?.LogInformation(
            "Rebuilt design variant {VariantId} of study {StudyId} from retained source with hash {Hash}.",
            variant.Id,
            study.Id,
            stored.ContentHash);

        return DesignVariantRecoveryResult.Ok(new DesignVariantView(
            variant.Id,
            variant.Round,
            variant.Index,
            variant.Name,
            variant.Rationale,
            variant.Status,
            stored.RenderPath,
            stored.ContentHash,
            PreviewAvailable: true));
    }

    private async Task<IReadOnlyList<DesignRenderedVariant>> RenderOnWorkerAsync(
        DesignStudy study,
        DesignVariant variant,
        Run run,
        Guid workerId,
        CancellationToken cancellationToken)
    {
        if (workerRenderer is null)
        {
            throw new InvalidOperationException(
                "This design run is worker-owned and no worker renderer is configured to rebuild its preview.");
        }

        if (string.IsNullOrWhiteSpace(run.WorktreePath))
        {
            throw new InvalidOperationException(
                "The worker-owned design run has no retained worktree path.");
        }

        var result = await workerRenderer.RenderAsync(
            new DesignWorkerRenderRequest(
                workerId,
                new WorkerDesignRenderPayload(
                    study.ProjectId,
                    study.Id,
                    run.WorktreePath,
                    study.AdapterKey,
                    variant.Round,
                    study.VariantCount,
                    study.BranchName ?? study.Project.DefaultBranch,
                    run.CommitSha ?? study.BaseCommit,
                    run.Id,
                    study.TaskId)),
            cancellationToken);
        if (!result.Succeeded)
        {
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(result.Error)
                    ? "The worker design render failed without a message."
                    : result.Error);
        }

        return result.Variants
            .Select(item => item.ToRenderedVariant())
            .ToArray();
    }

    private async Task<SourceResolution> ResolveLocalSourceAsync(
        DesignStudy study,
        DesignVariant variant,
        Run? run,
        CancellationToken cancellationToken)
    {
        var worktree = run?.WorktreePath;
        if (!string.IsNullOrWhiteSpace(worktree)
            && Directory.Exists(worktree)
            && File.Exists(Path.Combine(
                worktree,
                DesignStudioLayout.ManifestPath(study.Id).Replace('/', Path.DirectorySeparatorChar))))
        {
            return new SourceResolution(worktree, null, null);
        }

        var reference = FirstNonBlank(
            run?.CommitSha,
            study.BaseCommit,
            run?.BranchName,
            study.BranchName);
        if (reference is null)
        {
            return new SourceResolution(
                null,
                null,
                DesignVariantRecoveryResult.Failed(
                    DesignError.DesignBranchMissing,
                    UiText.Design.DesignBranchMissing));
        }

        var repositoryPath = study.Project.RepoPath;
        if (string.IsNullOrWhiteSpace(repositoryPath) || !Directory.Exists(repositoryPath))
        {
            return new SourceResolution(
                null,
                null,
                DesignVariantRecoveryResult.Failed(
                    DesignError.DesignBranchMissing,
                    "The project repository is not available on the server, so the retained design source cannot be checked out."));
        }

        var temporary = Path.Combine(
            Path.GetTempPath(),
            "atrium-design-rebuild",
            Guid.NewGuid().ToString("N"));
        var parent = Path.GetDirectoryName(temporary);
        if (parent is not null)
        {
            Directory.CreateDirectory(parent);
        }

        var add = await RunGitAsync(
            repositoryPath,
            $"git worktree add --detach \"{temporary}\" \"{reference}\"",
            cancellationToken);
        if (!add.Succeeded)
        {
            TryDeleteDirectory(temporary);
            var error = add.Stderr.Trim();
            var missingRef = error.Contains("not a valid", StringComparison.OrdinalIgnoreCase)
                || error.Contains("unknown revision", StringComparison.OrdinalIgnoreCase)
                || error.Contains("invalid reference", StringComparison.OrdinalIgnoreCase)
                || error.Contains("not a commit", StringComparison.OrdinalIgnoreCase)
                || error.Contains("invalid object name", StringComparison.OrdinalIgnoreCase);
            return new SourceResolution(
                null,
                null,
                DesignVariantRecoveryResult.Failed(
                    missingRef ? DesignError.DesignBranchMissing : DesignError.VariantRebuildFailed,
                    "The retained design source could not be checked out: "
                        + (error.Length == 0 ? $"git exited with code {add.ExitCode}." : error)));
        }

        return new SourceResolution(temporary, temporary, null);
    }

    /// <summary>
    /// Finds the rendered item that corresponds to the stored row. Rows were written in manifest
    /// order with zero-based slots, so the slot with the same name/component is authoritative;
    /// name and component matches cover a reordered manifest.
    /// </summary>
    private static DesignRenderedVariant? SelectRenderedVariant(
        IReadOnlyList<DesignRenderedVariant> rendered,
        DesignVariant variant)
    {
        if (rendered.Count == 0)
        {
            return null;
        }

        if (variant.Index >= 0 && variant.Index < rendered.Count)
        {
            var byIndex = rendered[variant.Index];
            if (SameName(byIndex.Name, variant.Name)
                || SameComponent(byIndex.ComponentPath, variant.ComponentPath))
            {
                return byIndex;
            }
        }

        var byName = rendered.FirstOrDefault(item => SameName(item.Name, variant.Name));
        if (byName is not null)
        {
            return byName;
        }

        var byComponent = rendered.FirstOrDefault(
            item => SameComponent(item.ComponentPath, variant.ComponentPath));
        if (byComponent is not null)
        {
            return byComponent;
        }

        if (rendered.Count == 1)
        {
            return rendered[0];
        }

        return variant.Index >= 0 && variant.Index < rendered.Count
            ? rendered[variant.Index]
            : null;
    }

    private static bool SameName(string? left, string? right) =>
        !string.IsNullOrWhiteSpace(left)
        && !string.IsNullOrWhiteSpace(right)
        && string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool SameComponent(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        static string Normalize(string value) =>
            value.Replace('\\', '/').Trim().TrimStart('/');

        var a = Normalize(left);
        var b = Normalize(right);
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
            || string.Equals(Path.GetFileName(a), Path.GetFileName(b), StringComparison.OrdinalIgnoreCase);
    }

    private async Task StopStalePreviewAsync(
        Guid projectId,
        Guid studyId,
        Guid? actorAccountId,
        CancellationToken cancellationToken)
    {
        if (previews is null)
        {
            return;
        }

        try
        {
            var latest = await previews.GetLatestAsync(projectId, studyId, cancellationToken);
            if (latest is not null
                && latest.Status is DesignPreviewStatus.Starting
                    or DesignPreviewStatus.Ready
                    or DesignPreviewStatus.StopFailed)
            {
                var stopped = await previews.StopAsync(
                    projectId,
                    studyId,
                    actorAccountId,
                    cancellationToken);
                if (!stopped.Succeeded)
                {
                    logger?.LogWarning(
                        "The stale live preview of study {StudyId} could not be stopped after rebuilding a variant ({Error}).",
                        studyId,
                        stopped.Error);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(
                ex,
                "The stale live preview of study {StudyId} could not be invalidated after rebuilding a variant.",
                studyId);
        }
    }

    private async Task<CommandResult> RunGitAsync(
        string workingDirectory,
        string commandLine,
        CancellationToken cancellationToken)
    {
        try
        {
            return await commands.RunAsync(
                commandLine,
                workingDirectory,
                GitTimeout,
                environment: null,
                cancellationToken);
        }
        catch (CommandExecutionException ex)
        {
            return new CommandResult(-1, string.Empty, ex.Message, TimeSpan.Zero, false, false, true);
        }
    }

    private async Task RemoveTemporaryWorktreeAsync(string repositoryPath, string temporary)
    {
        try
        {
            await commands.RunAsync(
                $"git worktree remove --force \"{temporary}\"",
                repositoryPath,
                GitTimeout,
                environment: null,
                CancellationToken.None);
        }
        catch (Exception ex) when (ex is CommandExecutionException or OperationCanceledException)
        {
            logger?.LogWarning(
                ex,
                "The temporary design rebuild worktree {Worktree} could not be removed through git.",
                temporary);
        }

        TryDeleteDirectory(temporary);
    }

    private static void TryDeleteDirectory(string path)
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
            // Best-effort cleanup of a temporary checkout.
        }
    }

    private static string? FirstNonBlank(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }

    private static DesignVariantRecoveryResult NotFound() =>
        DesignVariantRecoveryResult.Failed(DesignError.DesignNotFound, UiText.Design.NotFound);

    private sealed record SourceResolution(
        string? WorktreePath,
        string? TemporaryWorktree,
        DesignVariantRecoveryResult? Failure);
}
