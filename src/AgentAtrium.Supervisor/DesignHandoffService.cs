using System.Text;
using System.Text.Json;
using AgentAtrium.Core.Design;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Workers;
using AgentAtrium.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Supervisor;

/// <summary>
/// Reads an approved design study and materializes its selected variant into the implementation
/// worktree under <see cref="ApprovedDesignLayout.Directory"/>. The reference copy is ignored by
/// git; the builder sees the component, the rendered HTML, the stylesheet, a manifest and the
/// frozen content hash.
/// </summary>
public interface IDesignHandoffService
{
    /// <summary>
    /// The approved contract for an implementation task, or null when the task has no design.
    /// The path is the reference folder the executor would use in this worktree.
    /// </summary>
    Task<ApprovedDesignContract?> LoadContractAsync(
        TaskItem task,
        string worktreePath,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes the approved reference folder into the implementation worktree and returns the
    /// contract the builder prompt uses. Throws when the study is not approved or an artifact is
    /// missing; the executor turns that into a typed run failure.
    /// </summary>
    Task<ApprovedDesignMaterial?> MaterializeAsync(
        Project project,
        TaskItem task,
        string worktreePath,
        Guid? workerId,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class DesignHandoffService(
    IDbContextFactory<AtriumDbContext> factory,
    IDesignArtifactStore artifacts,
    ILogger<DesignHandoffService> logger,
    IWorkerDesignFiles? workerFiles = null) : IDesignHandoffService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly IWorkerDesignFiles _workerFiles = workerFiles ?? new NullWorkerDesignFiles();

    public async Task<ApprovedDesignContract?> LoadContractAsync(
        TaskItem task,
        string worktreePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentException.ThrowIfNullOrWhiteSpace(worktreePath);

        if (task.SourceDesignStudyId is null)
        {
            return null;
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var study = await LoadStudyAsync(db, task, cancellationToken);
        if (study is null)
        {
            return null;
        }

        return BuildContract(study, ApprovedDesignLayout.PathUnder(worktreePath));
    }

    public async Task<ApprovedDesignMaterial?> MaterializeAsync(
        Project project,
        TaskItem task,
        string worktreePath,
        Guid? workerId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(task);
        ArgumentException.ThrowIfNullOrWhiteSpace(worktreePath);

        if (task.SourceDesignStudyId is null)
        {
            return null;
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var study = await LoadStudyAsync(db, task, cancellationToken)
            ?? throw new InvalidOperationException(
                $"Implementation task '{task.Id}' has SourceDesignStudyId '{task.SourceDesignStudyId}' but the study row is missing.");

        if (study.Status != DesignStudyStatus.Approved || study.SelectedVariantId is null)
        {
            throw new InvalidOperationException(
                $"Design study '{study.Id}' is {study.Status}; only an approved study can start an implementation run.");
        }

        var variant = study.Variants.SingleOrDefault(row => row.Id == study.SelectedVariantId)
            ?? throw new InvalidOperationException(
                $"Design study '{study.Id}' points at a selected variant that no longer exists.");

        var contentHash = study.SelectedVariantHash ?? variant.ContentHash
            ?? throw new InvalidOperationException(
                $"Design study '{study.Id}' has no approved content hash.");

        if (!string.IsNullOrWhiteSpace(variant.ContentHash)
            && !string.Equals(variant.ContentHash, contentHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"The selected variant hash '{variant.ContentHash}' does not match the approved study hash '{contentHash}'.");
        }

        var componentName = string.IsNullOrWhiteSpace(variant.ComponentPath)
            ? "component.razor"
            : Path.GetFileName(variant.ComponentPath.Replace('\\', '/'));
        var componentRelative = ApprovedDesignLayout.ComponentDirectory + "/" + componentName;

        var component = await ReadRequiredAsync(
            study.ProjectId,
            study.Id,
            variant.Round,
            variant.Id,
            componentRelative,
            cancellationToken);
        var html = await ReadRequiredAsync(
            study.ProjectId,
            study.Id,
            variant.Round,
            variant.Id,
            ApprovedDesignLayout.HtmlFileName,
            cancellationToken);
        var css = await ReadRequiredAsync(
            study.ProjectId,
            study.Id,
            variant.Round,
            variant.Id,
            ApprovedDesignLayout.CssFileName,
            cancellationToken);

        var approvedPath = ApprovedDesignLayout.PathUnder(worktreePath);
        var contract = BuildContract(study, approvedPath, variant);

        var manifest = new
        {
            studyId = study.Id,
            projectId = study.ProjectId,
            studyTitle = study.Title,
            variantId = variant.Id,
            variantName = variant.Name,
            rationale = variant.Rationale,
            round = variant.Round,
            componentPath = variant.ComponentPath,
            contentHash,
            approvedAt = study.ApprovedAt,
            approvedBy = study.ApprovedBy,
            baseBranch = study.BranchName,
            baseCommit = study.BaseCommit,
            referencePath = approvedPath,
            files = new[]
            {
                componentRelative,
                ApprovedDesignLayout.HtmlFileName,
                ApprovedDesignLayout.CssFileName,
                ApprovedDesignLayout.ManifestFileName,
                ApprovedDesignLayout.HashFileName
            }
        };

        var files = new List<ApprovedDesignFile>
        {
            new(componentRelative, component),
            new(ApprovedDesignLayout.HtmlFileName, html),
            new(ApprovedDesignLayout.CssFileName, css),
            new(ApprovedDesignLayout.ManifestFileName, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest, JsonOptions))),
            new(ApprovedDesignLayout.HashFileName, Encoding.UTF8.GetBytes(contentHash + "\n"))
        };

        if (workerId is { } id)
        {
            await _workerFiles.WriteAsync(id, approvedPath, files, cancellationToken);
        }
        else
        {
            await WriteLocalAsync(approvedPath, files, cancellationToken);
        }

        logger.LogInformation(
            "Materialized approved design study {StudyId} variant {VariantId} with hash {Hash} into {Path}.",
            study.Id,
            variant.Id,
            contentHash,
            approvedPath);

        return new ApprovedDesignMaterial(contract, files.Select(file => file.RelativePath).ToArray());
    }

    private static async Task<DesignStudy?> LoadStudyAsync(
        AtriumDbContext db,
        TaskItem task,
        CancellationToken cancellationToken) =>
        await db.DesignStudies
            .Include(study => study.Task)
            .Include(study => study.Variants)
            .SingleOrDefaultAsync(
                study => study.ImplementationTaskId == task.Id
                    || study.Id == task.SourceDesignStudyId,
                cancellationToken);

    private static ApprovedDesignContract BuildContract(
        DesignStudy study,
        string referencePath,
        DesignVariant? selected = null)
    {
        var variant = selected
            ?? study.Variants.SingleOrDefault(row => row.Id == study.SelectedVariantId);

        return new ApprovedDesignContract(
            study.Id,
            study.Title,
            variant?.Id ?? study.SelectedVariantId ?? Guid.Empty,
            variant?.Name ?? string.Empty,
            variant?.Rationale ?? string.Empty,
            variant?.ComponentPath,
            study.SelectedVariantHash ?? variant?.ContentHash ?? string.Empty,
            referencePath,
            study.BranchName,
            study.BaseCommit);
    }

    private async Task<byte[]> ReadRequiredAsync(
        Guid projectId,
        Guid studyId,
        int round,
        Guid variantId,
        string relativePath,
        CancellationToken cancellationToken)
    {
        var content = await artifacts.ReadRawAsync(
            projectId,
            studyId,
            round,
            variantId,
            relativePath,
            cancellationToken);

        if (content is null)
        {
            throw new InvalidOperationException(
                $"The approved design artifact '{relativePath}' for study '{studyId}' round {round} variant '{variantId}' is missing from the artifact store.");
        }

        return content;
    }

    private static async Task WriteLocalAsync(
        string approvedPath,
        IReadOnlyList<ApprovedDesignFile> files,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(approvedPath);

        foreach (var file in files)
        {
            var target = Path.Combine(
                approvedPath,
                file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            var parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            await File.WriteAllBytesAsync(target, file.Content, cancellationToken);
        }
    }
}
