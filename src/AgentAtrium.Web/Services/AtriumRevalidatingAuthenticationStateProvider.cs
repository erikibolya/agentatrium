using System.Security.Claims;
using AgentAtrium.Core.Security;
using AgentAtrium.Infrastructure.Security;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;

namespace AgentAtrium.Web.Services;

/// <summary>
/// Keeps an interactive Blazor circuit honest about the cookie it started with. The HTTP cookie
/// handler revalidates only on HTTP requests, so without this provider an already-open circuit
/// would keep serving the old claims after a password change or "sign out everywhere".
///
/// Two mechanisms close that gap:
/// <list type="bullet">
/// <item>a periodic revalidation through <see cref="RevalidatingServerAuthenticationStateProvider"/>;</item>
/// <item>an immediate <see cref="AtriumCircuitAuthSignal"/> callback published by the auth endpoints.</item>
/// </list>
/// When the account is gone, the stamp rotated or the role changed, the circuit is switched to an
/// anonymous principal. <c>AuthorizeRouteView</c> then unmounts the protected page and
/// <c>RedirectToLogin</c> performs a full navigation, so the stale circuit can no longer invoke
/// loop, review or other application services.
/// </summary>
public sealed class AtriumRevalidatingAuthenticationStateProvider : RevalidatingServerAuthenticationStateProvider
{
    private readonly AccountManager _accounts;
    private readonly ILogger<AtriumRevalidatingAuthenticationStateProvider> _logger;
    private readonly IDisposable _subscription;
    private readonly SynchronizationContext? _circuitContext;

    public AtriumRevalidatingAuthenticationStateProvider(
        ILoggerFactory loggerFactory,
        AccountManager accounts,
        AtriumCircuitAuthSignal signal)
        : base(loggerFactory)
    {
        _accounts = accounts;
        _logger = loggerFactory.CreateLogger<AtriumRevalidatingAuthenticationStateProvider>();
        _circuitContext = SynchronizationContext.Current;
        _subscription = signal.Subscribe(OnSecurityStampChangedAsync);
    }

    /// <summary>
    /// The safety net for a stamp change that did not come through an auth endpoint (a database
    /// action, a recovery start or a missed signal). The immediate signal is the primary path.
    /// </summary>
    protected override TimeSpan RevalidationInterval => TimeSpan.FromMinutes(2);

    protected override async Task<bool> ValidateAuthenticationStateAsync(
        AuthenticationState authenticationState,
        CancellationToken cancellationToken)
    {
        var user = authenticationState.User;
        if (user.Identity?.IsAuthenticated != true
            || !Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var accountId))
        {
            // The circuit is already anonymous. Do not keep querying the database for it.
            return true;
        }

        var stamp = user.FindFirstValue(AtriumClaimTypes.SecurityStamp);
        if (string.IsNullOrEmpty(stamp))
        {
            return false;
        }

        var account = await _accounts.FindByIdAsync(accountId, cancellationToken);
        return account is not null
            && account.DeactivatedAt is null
            && string.Equals(account.SecurityStamp, stamp, StringComparison.Ordinal)
            && string.Equals(
                account.Role.ToString(),
                user.FindFirstValue(ClaimTypes.Role),
                StringComparison.Ordinal);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _subscription.Dispose();
        }

        base.Dispose(disposing);
    }

    private async Task OnSecurityStampChangedAsync(Guid accountId)
    {
        var state = await GetAuthenticationStateAsync();
        var user = state.User;
        if (user.Identity?.IsAuthenticated != true
            || !Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var circuitAccountId)
            || circuitAccountId != accountId)
        {
            return;
        }

        bool stillValid;
        try
        {
            stillValid = await ValidateAuthenticationStateAsync(state, CancellationToken.None);
        }
        catch (Exception exception)
        {
            // A transient database error must not silently keep a revoked circuit alive. Fail
            // closed: the periodic loop would otherwise be the only remaining check.
            _logger.LogWarning(exception, "Circuit security-stamp revalidation failed; signing the circuit out.");
            stillValid = false;
        }

        if (stillValid)
        {
            return;
        }

        await InvokeOnCircuitAsync(() =>
        {
            var anonymous = new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity()));
            var task = Task.FromResult(anonymous);
            SetAuthenticationState(task);
            NotifyAuthenticationStateChanged(task);
            _logger.LogInformation("An open circuit was signed out because its security stamp is no longer valid.");
        });
    }

    private Task InvokeOnCircuitAsync(Action action)
    {
        if (_circuitContext is null || SynchronizationContext.Current == _circuitContext)
        {
            action();
            return Task.CompletedTask;
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _circuitContext.Post(
            _ =>
            {
                try
                {
                    action();
                    completion.SetResult();
                }
                catch (Exception exception)
                {
                    completion.SetException(exception);
                }
            },
            null);
        return completion.Task;
    }
}
