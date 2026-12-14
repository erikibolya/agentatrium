using AgentAtrium.Core.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace AgentAtrium.Web.Services;

/// <summary>
/// Resolves the authenticated account written into a human action's audit fields. The loop row
/// stores a stable account id rather than the constant <c>human</c>, so two administrators remain
/// distinguishable. Internal actors (<c>supervisor</c>, <c>deploy</c>, <c>migration</c>,
/// <c>seed</c>) are written by the supervisor and never pass through this resolver.
/// </summary>
public static class CurrentActor
{
    /// <summary>
    /// Only a host without the access service (isolated endpoint or render tests) falls back to
    /// the legacy actor; production always has an authenticated account on these write paths.
    /// </summary>
    public const string Fallback = ProjectLoopActors.Human;

    /// <summary>
    /// The 32-character "N" GUID form. It is the whole width of <c>ProjectLoop.UpdatedBy</c>.
    /// </summary>
    public static string Format(Guid accountId) => accountId.ToString("N");

    /// <summary>Returns the acting account id, or null for an anonymous/machine caller.</summary>
    public static async Task<Guid?> ResolveAccountIdAsync(
        this IServiceProvider services,
        CancellationToken cancellationToken = default)
    {
        var access = services.GetService<IProjectAccess>();
        return access is null ? null : await access.GetAccountIdAsync(cancellationToken);
    }

    /// <summary>
    /// Returns the actor stored on a loop/review action: the account id when one is authenticated,
    /// otherwise the legacy constant so isolated hosts keep their explicit behavior.
    /// </summary>
    public static async Task<string> ResolveActorIdAsync(
        this IServiceProvider services,
        CancellationToken cancellationToken = default)
    {
        var accountId = await services.ResolveAccountIdAsync(cancellationToken);
        return accountId is { } value ? Format(value) : Fallback;
    }
}
