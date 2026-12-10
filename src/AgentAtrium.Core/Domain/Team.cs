using System.Globalization;
using System.Text;

namespace AgentAtrium.Core.Domain;

/// <summary>
/// A durable, project-scoped group of agents and roles. Every project owns exactly one default
/// team, which is the migration and seed target; further teams group the roster without changing
/// the project, task or run lifecycle.
/// </summary>
public sealed class Team
{
    public const int MaxNameLength = 60;
    public const int MaxSlugLength = 60;
    public const int MaxDescriptionLength = 400;

    /// <summary>The stored label and slug the migration and the seed use for the default team.</summary>
    public const string DefaultName = "Development";
    public const string DefaultSlug = "development";
    public const string DefaultColor = "#38bdf8";

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }
    public Project Project { get; set; } = null!;

    /// <summary>The display name. Unique per project, case-insensitively, and may change.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Stable url-safe identity. Immutable after creation and unique per project.</summary>
    public string Slug { get; set; } = string.Empty;

    /// <summary>Lower-case <c>#rrggbb</c> accent used by the board and the office.</summary>
    public string Color { get; set; } = DefaultColor;

    /// <summary>Optional plain-text description; empty is stored as <c>NULL</c>.</summary>
    public string? Description { get; set; }

    /// <summary>Exactly one team per project is the default. It cannot be archived.</summary>
    public bool IsDefault { get; set; }

    /// <summary><c>NULL</c> means an active team; a value archives it as read-only history.</summary>
    public DateTimeOffset? ArchivedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public List<AgentInstance> Agents { get; set; } = [];
    public List<Role> Roles { get; set; } = [];
    public List<TemporaryBoost> TemporaryBoosts { get; set; } = [];

    public bool IsArchived => ArchivedAt is not null;
}

/// <summary>
/// Pure rules for team names and slugs, shared by the settings service, the migration and the
/// tests so validation cannot drift between the write path and the database constraints.
/// </summary>
public static class TeamNaming
{
    /// <summary>Slugs that would collide with a reserved scope word.</summary>
    public static readonly IReadOnlySet<string> ReservedSlugs =
        new HashSet<string>(StringComparer.Ordinal) { "shared", "all" };

    /// <summary>The characters a team name may contain besides letters and digits.</summary>
    private static readonly char[] AllowedPunctuation = ['.', ',', '\'', '&', '+', '/', '-'];

    public static bool IsValidName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > Team.MaxNameLength || name != name.Trim())
        {
            return false;
        }

        foreach (var character in name)
        {
            if (char.IsLetterOrDigit(character) || character == ' ' || AllowedPunctuation.Contains(character))
            {
                continue;
            }

            return false;
        }

        return true;
    }

    public static bool IsValidSlug(string slug) => TryNormalizeSlug(slug, out _);

    public static bool TryNormalizeSlug(string? slug, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(slug))
        {
            return false;
        }

        var candidate = slug.Trim();
        if (candidate.Length is 0 or > Team.MaxSlugLength || ReservedSlugs.Contains(candidate))
        {
            return false;
        }

        var previousWasHyphen = true;
        foreach (var character in candidate)
        {
            if (character is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                previousWasHyphen = false;
                continue;
            }

            if (character == '-' && !previousWasHyphen)
            {
                previousWasHyphen = true;
                continue;
            }

            return false;
        }

        if (previousWasHyphen)
        {
            return false;
        }

        normalized = candidate;
        return true;
    }

    /// <summary>
    /// Derives a free slug from a display name: diacritics are stripped, the value is lower-cased
    /// and runs of unsupported characters become single hyphens. A name that yields nothing falls
    /// back to <c>team-&lt;8 hex&gt;</c>. The returned slug is not yet checked for uniqueness.
    /// </summary>
    public static string DeriveSlug(string? name, Guid? fallbackId = null)
    {
        var builder = new StringBuilder();
        var previousWasHyphen = true;

        foreach (var character in (name ?? string.Empty).Normalize(NormalizationForm.FormD))
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(character);
            if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark)
            {
                continue;
            }

            var lower = char.ToLowerInvariant(character);
            if (lower is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                builder.Append(lower);
                previousWasHyphen = false;
            }
            else if (!previousWasHyphen)
            {
                builder.Append('-');
                previousWasHyphen = true;
            }
        }

        var slug = builder.ToString().Trim('-');
        if (slug.Length > Team.MaxSlugLength)
        {
            slug = slug[..Team.MaxSlugLength].Trim('-');
        }

        if (slug.Length > 0)
        {
            return slug;
        }

        var id = fallbackId ?? Guid.NewGuid();
        return $"team-{id.ToString("N")[..8]}";
    }

    /// <summary>Appends <c>-2</c>, <c>-3</c>, ... until the slug is free.</summary>
    public static string WithSuffix(string slug, int suffix)
    {
        if (suffix <= 1)
        {
            return slug;
        }

        var suffixText = $"-{suffix}";
        var room = Team.MaxSlugLength - suffixText.Length;
        var baseSlug = slug.Length > room ? slug[..room].Trim('-') : slug;
        return $"{baseSlug}{suffixText}";
    }
}
