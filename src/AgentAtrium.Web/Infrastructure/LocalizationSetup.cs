using System.Globalization;
using AgentAtrium.Core.Localization;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Web.Localization;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Web.Infrastructure;

/// <summary>
/// Wires the language stack: one request culture provider with the documented precedence, the
/// one-request selection middleware that persists an explicit switch and a startup initializer
/// that applies the durable row to the process (the supervisor and Blazor circuits read it).
/// </summary>
public static class LocalizationSetup
{
    public static IServiceCollection AddAtriumLocalization(this IServiceCollection services)
    {
        services.AddLocalization();
        services.Configure<RequestLocalizationOptions>(options =>
        {
            var supported = AtriumLanguages.Supported
                .Select(CultureInfo.GetCultureInfo)
                .ToArray();

            options.DefaultRequestCulture = new RequestCulture(AtriumLanguages.Default);
            options.SupportedCultures = supported;
            options.SupportedUICultures = supported;
            options.RequestCultureProviders = [new AtriumRequestCultureProvider()];
        });

        // The durable choice also becomes the process default, so a Blazor circuit and a prompt
        // rendered outside a request see the same language as the server-rendered page.
        services.AddHostedService<LanguageSettingInitializer>();
        return services;
    }

    /// <summary>
    /// Handles an explicit <c>?lang=</c> choice before localization runs: persist it to the cookie
    /// and to the singleton row, apply it to the process, then redirect to the same address without
    /// the query key so the choice is not repeated in every link. Invalid values are ignored.
    /// </summary>
    public static IApplicationBuilder UseAtriumLanguageSelection(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            if (context.Request.Query.TryGetValue(AtriumCulture.QueryKey, out var values))
            {
                var language = AtriumLanguages.Normalize(values.FirstOrDefault());
                if (language is not null)
                {
                    context.Response.Cookies.Append(
                        AtriumCulture.CookieName,
                        language,
                        new CookieOptions
                        {
                            HttpOnly = false,
                            IsEssential = true,
                            SameSite = SameSiteMode.Lax,
                            Secure = context.Request.IsHttps,
                            Path = "/",
                            MaxAge = TimeSpan.FromDays(365)
                        });

                    try
                    {
                        var store = context.RequestServices.GetService<LanguageSettingStore>();
                        if (store is not null)
                        {
                            await store.SetLanguageAsync(language, context.RequestAborted);
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // The cookie still carries the choice for this browser. A database outage
                        // must not turn a language switch into an error page.
                        context.RequestServices
                            .GetService<ILoggerFactory>()?
                            .CreateLogger("AgentAtrium.Localization")
                            .LogWarning(ex, "The language choice could not be persisted to the database.");
                    }

                    AtriumCulture.Apply(language);

                    var cleaned = QueryHelpers.ParseQuery(context.Request.QueryString.Value);
                    cleaned.Remove(AtriumCulture.QueryKey);
                    var query = QueryString.Create(
                        cleaned.SelectMany(pair => pair.Value.Select(value => new KeyValuePair<string, string?>(pair.Key, value))));
                    context.Response.Redirect(context.Request.PathBase + context.Request.Path + query);
                    return;
                }
            }

            await next(context);
        });
}

/// <summary>Applies the durable language row at startup so prompts and circuits start in it.</summary>
internal sealed class LanguageSettingInitializer(
    ILanguageSettingSource language,
    ILogger<LanguageSettingInitializer> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var code = await language.GetLanguageAsync(cancellationToken);
            AtriumCulture.ApplyDefault(code);
            logger.LogInformation("The atrium language is '{Language}'.", code);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AtriumCulture.ApplyDefault(AtriumLanguages.Default);
            logger.LogWarning(ex, "The persisted language could not be read; English is the default.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
