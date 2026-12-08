namespace AgentAtrium.Core.Localization;

/// <summary>
/// The supported UI and prompt languages. The code is the stable identifier stored in the cookie
/// and in the durable <see cref="LanguageSetting"/> row; the display name is only for people.
/// </summary>
public static class AtriumLanguages
{
    public const string English = "en";
    public const string Czech = "cs";

    /// <summary>The fallback language when nothing else is chosen or understood.</summary>
    public const string Default = English;

    public static readonly IReadOnlyList<string> Supported = [English, Czech];

    /// <summary>
    /// Maps a culture, cookie or header value to a supported code. An unknown value returns
    /// <c>null</c> so a caller can apply its own fallback instead of silently picking a language.
    /// </summary>
    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        var separator = trimmed.IndexOfAny(['-', '_']);
        if (separator > 0)
        {
            trimmed = trimmed[..separator];
        }

        return trimmed.ToLowerInvariant() switch
        {
            English => English,
            Czech => Czech,
            _ => null
        };
    }

    public static bool IsSupported(string? value) => Normalize(value) is not null;

    /// <summary>
    /// True when the UI culture is exactly the Czech code. The request provider and the startup
    /// default always set that exact code, so a regional default culture such as <c>cs-CZ</c> on
    /// the host cannot silently switch the UI without an accepted request choice.
    /// </summary>
    public static bool IsUiCzech(string? cultureName) =>
        string.Equals(cultureName, Czech, StringComparison.OrdinalIgnoreCase);

    public static string DisplayName(string? value) => Normalize(value) switch
    {
        Czech => "Čeština",
        _ => "English"
    };
}

/// <summary>
/// The durable, process-wide language choice. It exists so the supervisor can render prompts in
/// the operator's language without a browser, and so a restart keeps the last explicit choice.
/// The singleton row is seeded with <see cref="AtriumLanguages.Default"/>.
/// </summary>
public sealed class LanguageSetting
{
    /// <summary>The fixed primary key of the one settings row.</summary>
    public const int SingletonId = 1;

    public int Id { get; set; } = SingletonId;

    /// <summary>A supported code from <see cref="AtriumLanguages"/>.</summary>
    public string Language { get; set; } = AtriumLanguages.Default;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Reads the persisted language for work that has no request context, such as prompts rendered by
/// the supervisor. The interface lives in Core so the supervisor never depends on the web layer.
/// </summary>
public interface ILanguageSettingSource
{
    /// <summary>Returns a supported code; never <c>null</c>.</summary>
    Task<string> GetLanguageAsync(CancellationToken cancellationToken = default);
}

/// <summary>The fallback used by tests and hosts without a database-backed language row.</summary>
public sealed class EnglishLanguageSettingSource : ILanguageSettingSource
{
    public static readonly EnglishLanguageSettingSource Instance = new();

    public Task<string> GetLanguageAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(AtriumLanguages.Default);
}
