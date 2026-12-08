using AgentAtrium.Core.Localization;
using Microsoft.AspNetCore.Localization;

namespace AgentAtrium.Web.Localization;

/// <summary>
/// Chooses the request culture with the documented precedence: an explicit <c>?lang=</c> choice,
/// then the persisted cookie, then the browser's <c>Accept-Language</c>, then English. The
/// provider only returns supported codes, so an unknown value can never win.
/// </summary>
public sealed class AtriumRequestCultureProvider : IRequestCultureProvider
{
    public Task<ProviderCultureResult?> DetermineProviderCultureResult(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        // 1. An explicit choice in this request beats every persisted value.
        if (httpContext.Request.Query.TryGetValue(AtriumCulture.QueryKey, out var queryValues))
        {
            var explicitChoice = AtriumLanguages.Normalize(queryValues.FirstOrDefault());
            if (explicitChoice is not null)
            {
                return Task.FromResult<ProviderCultureResult?>(Result(explicitChoice));
            }
        }

        // 2. The cookie remembers the last switch without a query string.
        if (httpContext.Request.Cookies.TryGetValue(AtriumCulture.CookieName, out var cookieValue))
        {
            var cookieChoice = AtriumLanguages.Normalize(cookieValue);
            if (cookieChoice is not null)
            {
                return Task.FromResult<ProviderCultureResult?>(Result(cookieChoice));
            }
        }

        // 3. The browser's ordered preferences; only a supported language is accepted.
        foreach (var language in ParseAcceptLanguage(httpContext.Request.Headers.AcceptLanguage))
        {
            var browserChoice = AtriumLanguages.Normalize(language);
            if (browserChoice is not null)
            {
                return Task.FromResult<ProviderCultureResult?>(Result(browserChoice));
            }
        }

        // 4. English is the deterministic fallback; RequestLocalizationOptions also carries it.
        return Task.FromResult<ProviderCultureResult?>(null);
    }

    private static ProviderCultureResult Result(string code) => new(code, code);

    /// <summary>
    /// Returns the accepted languages in descending preference. Quality weights are honoured so
    /// <c>cs;q=0.4, en;q=0.9</c> does not pick Czech merely because it is listed first.
    /// </summary>
    internal static IEnumerable<string> ParseAcceptLanguage(IEnumerable<string?> headers)
    {
        var weighted = new List<(string Language, double Quality, int Index)>();
        var index = 0;

        foreach (var header in headers)
        {
            if (string.IsNullOrWhiteSpace(header))
            {
                continue;
            }

            foreach (var entry in header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var parts = entry.Split(';', StringSplitOptions.TrimEntries);
                var language = parts[0];
                if (language.Length == 0)
                {
                    continue;
                }

                var quality = 1d;
                foreach (var parameter in parts.Skip(1))
                {
                    if (parameter.StartsWith("q=", StringComparison.OrdinalIgnoreCase) &&
                        double.TryParse(
                            parameter[2..],
                            System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture,
                            out var parsed))
                    {
                        quality = parsed;
                    }
                }

                weighted.Add((language, quality, index++));
            }
        }

        return weighted
            .OrderByDescending(candidate => candidate.Quality)
            .ThenBy(candidate => candidate.Index)
            .Select(candidate => candidate.Language)
            .ToArray();
    }
}
