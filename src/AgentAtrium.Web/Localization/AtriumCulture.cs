using System.Globalization;
using AgentAtrium.Core.Localization;

namespace AgentAtrium.Web.Localization;

/// <summary>
/// The names and helpers shared by the request culture provider, the selection middleware and the
/// header switcher. The language is a stable code (<c>en</c>/<c>cs</c>), never a display name.
/// </summary>
public static class AtriumCulture
{
    /// <summary>The cookie that keeps an explicit choice across requests.</summary>
    public const string CookieName = "atrium-lang";

    /// <summary>The query key the switcher uses; it wins over the cookie for that one request.</summary>
    public const string QueryKey = "lang";

    public const string EnglishName = "en";
    public const string CzechName = "cs";

    public static string CurrentCode =>
        AtriumLanguages.IsUiCzech(CultureInfo.CurrentUICulture.Name)
            ? AtriumLanguages.Czech
            : AtriumLanguages.English;

    /// <summary>
    /// The value for the document's <c>lang</c> attribute. It is the same code that selects the
    /// catalog, so the rendered text and the declared document language cannot disagree.
    /// </summary>
    public static string HtmlLanguageCode => CurrentCode;

    public static string Normalize(string? value) => AtriumLanguages.Normalize(value) ?? AtriumLanguages.Default;

    /// <summary>The culture for a supported code; unknown codes resolve to English.</summary>
    public static CultureInfo CultureFor(string? language) =>
        CultureInfo.GetCultureInfo(Normalize(language));

    /// <summary>
    /// Applies the chosen language to the current async flow. Used by a request switch so the
    /// current request and its render see the choice without changing the process default while
    /// another request is in flight.
    /// </summary>
    public static void Apply(string? language)
    {
        var culture = CultureFor(language);
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
    }

    /// <summary>
    /// Applies the durable choice to the whole process at startup. It is the fallback for work
    /// with no request culture, such as an interactive circuit or a prompt rendered by the
    /// supervisor.
    /// </summary>
    public static void ApplyDefault(string? language)
    {
        var culture = CultureFor(language);
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        Apply(language);
    }
}
