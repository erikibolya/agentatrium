using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentAtrium.Core.Design;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Infrastructure.Design;

/// <summary>Thrown when a design artifact violates the store contract.</summary>
public sealed class DesignArtifactStoreException : Exception
{
    public DesignArtifactStoreException(string message, IReadOnlyList<DesignValidationIssue>? issues = null)
        : base(message)
    {
        Issues = issues ?? [];
    }

    public IReadOnlyList<DesignValidationIssue> Issues { get; }
}

/// <summary>
/// Filesystem implementation of the durable design artifact store. A variant is written below
/// <c>&lt;root&gt;/&lt;project&gt;/&lt;study&gt;/&lt;round&gt;/&lt;variant&gt;</c> in a temporary folder and moved into
/// place only when every file passed the caps. Every stored file has a SHA-256 hash in the variant
/// manifest, and reads are proven inside the variant folder with no symlink on the path.
/// </summary>
public sealed class DesignArtifactStore(
    IOptions<DesignStudioOptions> options,
    ILogger<DesignArtifactStore> logger) : IDesignArtifactStore
{
    public const string HtmlContentType = "text/html; charset=utf-8";
    public const string CssContentType = "text/css; charset=utf-8";

    private static readonly Dictionary<string, string> ContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = HtmlContentType,
        [".css"] = CssContentType,
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".webp"] = "image/webp",
        [".svg"] = "image/svg+xml",
        [".woff"] = "font/woff",
        [".woff2"] = "font/woff2",
        [".ttf"] = "font/ttf",
        [".otf"] = "font/otf"
    };

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly DesignStudioOptions _options = options.Value;

    public string RootPath { get; } = options.Value.ResolveArtifactRoot();

    public async Task<DesignStoredVariant> SaveAsync(
        Guid projectId,
        Guid studyId,
        int round,
        Guid variantId,
        DesignRenderedVariant variant,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(variant);
        cancellationToken.ThrowIfCancellationRequested();

        if (!IsSafeSegment(variant.Id))
        {
            throw new DesignArtifactStoreException(
                $"The variant id '{variant.Id}' is not a safe path segment.");
        }

        var htmlIssues = DesignSecurityValidator.ValidateHtml(variant.Html, _options.MaxHtmlBytes);
        var cssIssues = DesignSecurityValidator.ValidateCss(variant.Css, _options.MaxCssBytes);
        var issues = htmlIssues.Concat(cssIssues).ToArray();
        if (issues.Length > 0)
        {
            throw new DesignArtifactStoreException(
                "The rendered variant is not safe to store: " + string.Join(" ", issues.Select(issue => issue.Message)),
                issues);
        }

        var componentName = string.IsNullOrWhiteSpace(variant.ComponentPath)
            ? "component.razor"
            : Path.GetFileName(variant.ComponentPath.Replace('\\', '/'));
        if (!IsSafeSegment(componentName))
        {
            throw new DesignArtifactStoreException(
                $"The component file name '{componentName}' is not a safe path segment.");
        }

        var html = Encoding.UTF8.GetBytes(variant.Html);
        var css = Encoding.UTF8.GetBytes(variant.Css);
        var component = Encoding.UTF8.GetBytes(variant.ComponentSource ?? string.Empty);

        var files = new List<StoredFile>
        {
            new("index.html", html),
            new("app.css", css),
            new("component/" + componentName, component)
        };

        if (variant.Assets.Count > _options.MaxFiles)
        {
            throw new DesignArtifactStoreException(
                $"The variant has {variant.Assets.Count} assets; the limit is {_options.MaxFiles} files.");
        }

        foreach (var asset in variant.Assets)
        {
            if (!DesignPathPolicy.IsSafeRelativePath(asset.RelativePath))
            {
                throw new DesignArtifactStoreException(
                    $"The asset path '{asset.RelativePath}' is not a safe relative path.");
            }

            var extension = Path.GetExtension(asset.RelativePath);
            if (!ContentTypes.ContainsKey(extension))
            {
                throw new DesignArtifactStoreException(
                    $"The asset '{asset.RelativePath}' has an unsupported extension '{extension}'.");
            }

            if (asset.Content.LongLength > _options.MaxArtifactBytes)
            {
                throw new DesignArtifactStoreException(
                    $"The asset '{asset.RelativePath}' is {asset.Content.LongLength} bytes; the limit is {_options.MaxArtifactBytes} bytes.");
            }

            if (string.Equals(extension, ".svg", StringComparison.OrdinalIgnoreCase))
            {
                var svgIssues = DesignSecurityValidator.ValidateHtml(
                    Encoding.UTF8.GetString(asset.Content),
                    _options.MaxArtifactBytes);
                if (svgIssues.Count > 0)
                {
                    throw new DesignArtifactStoreException(
                        $"The SVG asset '{asset.RelativePath}' is not safe: " + string.Join(" ", svgIssues.Select(issue => issue.Message)),
                        svgIssues);
                }
            }

            files.Add(new StoredFile("assets/" + asset.RelativePath.Replace('\\', '/'), asset.Content));
        }

        if (files.Count > _options.MaxFiles)
        {
            throw new DesignArtifactStoreException(
                $"The variant has {files.Count} files; the limit is {_options.MaxFiles} files.");
        }

        var totalBytes = files.Sum(file => (long)file.Content.Length);
        if (totalBytes > _options.MaxArtifactBytes)
        {
            throw new DesignArtifactStoreException(
                $"The variant is {totalBytes} bytes; the limit is {_options.MaxArtifactBytes} bytes.");
        }

        var contentHash = ComputeContentHash(html, css, component);
        var variantDirectory = Path.Combine(
            RootPath,
            projectId.ToString("N"),
            studyId.ToString("N"),
            round.ToString(),
            variantId.ToString("N"));

        var temporaryParent = Path.Combine(RootPath, ".tmp");
        Directory.CreateDirectory(temporaryParent);
        var temporary = Path.Combine(temporaryParent, Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(temporary);
            foreach (var file in files)
            {
                if (!DesignPathPolicy.TryResolveUnderRoot(temporary, file.RelativePath, out var fullPath))
                {
                    throw new DesignArtifactStoreException(
                        $"The artifact path '{file.RelativePath}' escapes the variant folder.");
                }

                var parent = Path.GetDirectoryName(fullPath);
                if (parent is not null)
                {
                    Directory.CreateDirectory(parent);
                }

                await File.WriteAllBytesAsync(fullPath, file.Content, cancellationToken);
            }

            var manifest = new
            {
                studyId,
                round,
                variantId,
                variantIdLabel = variant.Id,
                name = variant.Name,
                rationale = variant.Rationale,
                componentPath = variant.ComponentPath,
                contentHash,
                totalBytes,
                files = files.Select(file => new
                {
                    path = file.RelativePath,
                    contentType = ContentTypes.GetValueOrDefault(
                        Path.GetExtension(file.RelativePath),
                        "application/octet-stream"),
                    bytes = file.Content.LongLength,
                    sha256 = Convert.ToHexStringLower(SHA256.HashData(file.Content))
                }).ToArray()
            };

            await File.WriteAllTextAsync(
                Path.Combine(temporary, "manifest.json"),
                JsonSerializer.Serialize(manifest, JsonOptions),
                cancellationToken);

            var parentDirectory = Path.GetDirectoryName(variantDirectory)!;
            Directory.CreateDirectory(parentDirectory);
            if (Directory.Exists(variantDirectory))
            {
                Directory.Delete(variantDirectory, recursive: true);
            }

            Directory.Move(temporary, variantDirectory);
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }

        logger.LogInformation(
            "Stored design variant {VariantId} for study {StudyId} round {Round} at {Directory} with hash {Hash} ({Bytes} bytes).",
            variant.Id,
            studyId,
            round,
            variantDirectory,
            contentHash,
            totalBytes);

        return new DesignStoredVariant(
            DesignStudioLayout.VariantRenderPath(projectId, studyId, round, variantId),
            DesignStudioLayout.VariantCssPath(projectId, studyId, round, variantId),
            contentHash,
            variantDirectory,
            totalBytes);
    }

    public Task<DesignArtifactFile?> OpenAsync(
        Guid projectId,
        Guid studyId,
        int round,
        Guid variantId,
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var variantDirectory = Path.Combine(
            RootPath,
            projectId.ToString("N"),
            studyId.ToString("N"),
            round.ToString(),
            variantId.ToString("N"));

        if (!DesignPathPolicy.TryResolveUnderRoot(variantDirectory, relativePath, out var fullPath))
        {
            logger.LogWarning(
                "Design artifact path {RelativePath} escapes the variant folder under {RootPath}.",
                relativePath,
                RootPath);
            return Task.FromResult<DesignArtifactFile?>(null);
        }

        if (!File.Exists(fullPath))
        {
            logger.LogWarning(
                "Design artifact {Path} is missing under the artifact root {RootPath}.",
                fullPath,
                RootPath);
            return Task.FromResult<DesignArtifactFile?>(null);
        }

        if (DesignPathPolicy.HasReparsePointOnPath(variantDirectory, fullPath))
        {
            logger.LogWarning("Design artifact {Path} resolves through a reparse point.", fullPath);
            return Task.FromResult<DesignArtifactFile?>(null);
        }

        var extension = Path.GetExtension(fullPath);
        if (!ContentTypes.TryGetValue(extension, out var contentType))
        {
            return Task.FromResult<DesignArtifactFile?>(null);
        }

        var info = new FileInfo(fullPath);
        if (info.Length > _options.MaxArtifactBytes)
        {
            logger.LogWarning(
                "The stored design file {File} is {Bytes} bytes, above the {Limit} byte cap; it is not served.",
                fullPath,
                info.Length,
                _options.MaxArtifactBytes);
            return Task.FromResult<DesignArtifactFile?>(null);
        }

        return Task.FromResult<DesignArtifactFile?>(new DesignArtifactFile(fullPath, contentType, info.Length));
    }

    public async Task<byte[]?> ReadRawAsync(
        Guid projectId,
        Guid studyId,
        int round,
        Guid variantId,
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var variantDirectory = Path.Combine(
            RootPath,
            projectId.ToString("N"),
            studyId.ToString("N"),
            round.ToString(),
            variantId.ToString("N"));

        if (!DesignPathPolicy.TryResolveUnderRoot(variantDirectory, relativePath, out var fullPath))
        {
            logger.LogWarning(
                "Design artifact path {RelativePath} escapes the variant folder under {RootPath}.",
                relativePath,
                RootPath);
            return null;
        }

        if (!File.Exists(fullPath)
            || DesignPathPolicy.HasReparsePointOnPath(variantDirectory, fullPath))
        {
            return null;
        }

        var info = new FileInfo(fullPath);
        if (info.Length > _options.MaxArtifactBytes)
        {
            logger.LogWarning(
                "The stored design file {File} is {Bytes} bytes, above the {Limit} byte cap; it is not read.",
                fullPath,
                info.Length,
                _options.MaxArtifactBytes);
            return null;
        }

        return await File.ReadAllBytesAsync(fullPath, cancellationToken);
    }

    /// <summary>
    /// SHA-256 over the rendered HTML, the CSS and the component source, each framed by its length
    /// so moving bytes between the parts changes the hash.
    /// </summary>
    public static string ComputeContentHash(byte[] html, byte[] css, byte[] component)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendPart(hash, html);
        AppendPart(hash, css);
        AppendPart(hash, component);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static void AppendPart(IncrementalHash hash, byte[] content)
    {
        Span<byte> length = stackalloc byte[8];
        BitConverter.TryWriteBytes(length, (long)content.Length);
        hash.AppendData(length);
        hash.AppendData(content);
    }

    private static bool IsSafeSegment(string value) =>
        !string.IsNullOrWhiteSpace(value)
        && value is not "." and not ".."
        && !value.Contains('/')
        && !value.Contains('\\')
        && !value.Contains(':')
        && value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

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
            // A failed cleanup must not hide the original error.
        }
    }

    private sealed record StoredFile(string RelativePath, byte[] Content);
}
