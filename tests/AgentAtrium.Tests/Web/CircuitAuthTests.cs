using System.Net;
using System.Security.Claims;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Security;
using AgentAtrium.Infrastructure.Security;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Regression fence for "sign out everywhere" on an already-open Blazor circuit. The HTTP cookie
/// is revalidated only on HTTP requests, so the circuit owns a second copy of the authentication
/// state. These tests prove that a rotated stamp terminates that state instead of letting a live
/// tab keep calling the loop/review services with stale claims.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class CircuitAuthTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string Password = "Atrium-Valid-Password-1!";

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task RotatedSecurityStamp_TerminatesAnOpenCircuitState()
    {
        var manager = CreateManager();
        var registered = await manager.RegisterAsync(
            "Circuit User",
            "circuit-direct@example.com",
            Password,
            Password);
        Assert.Equal(RegistrationStatus.Success, registered.Status);
        var account = registered.Account!;

        var signal = new AtriumCircuitAuthSignal(NullLogger<AtriumCircuitAuthSignal>.Instance);
        using var provider = new AtriumRevalidatingAuthenticationStateProvider(
            NullLoggerFactory.Instance,
            manager,
            signal);
        provider.SetAuthenticationState(
            Task.FromResult(new AuthenticationState(CreatePrincipal(account))));

        Assert.True((await provider.GetAuthenticationStateAsync()).User.Identity?.IsAuthenticated);

        // A signal for an unchanged stamp must not sign the circuit out.
        await signal.NotifySecurityStampChangedAsync(account.Id);
        Assert.True((await provider.GetAuthenticationStateAsync()).User.Identity?.IsAuthenticated);

        var notified = new TaskCompletionSource<AuthenticationState>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        provider.AuthenticationStateChanged += task => notified.TrySetResult(task.Result);

        Assert.True(await manager.RotateSecurityStampAsync(account.Id));
        await signal.NotifySecurityStampChangedAsync(account.Id);

        var current = await provider.GetAuthenticationStateAsync();
        Assert.False(current.User.Identity?.IsAuthenticated);
        Assert.Null(current.User.FindFirstValue(ClaimTypes.NameIdentifier));

        var changed = await notified.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(changed.User.Identity?.IsAuthenticated);
    }

    [Fact]
    public async Task SignOutEverywhereEndpoint_TerminatesTheLiveCircuitAndKeepsHttpRevocation()
    {
        await using var factory = new AtriumWebFactory(fixture.ConnectionString);
        using var client = factory.CreateNoRedirectClient();

        var token = await AuthFormHelpers.GetTokenAsync(client, "/register");
        var registered = await client.PostAsync(
            "/auth/register",
            AuthFormHelpers.Form(
                token,
                ("displayName", "Circuit Web"),
                ("email", "circuit-web@example.com"),
                ("password", Password),
                ("confirmPassword", Password),
                ("returnUrl", "/")));
        Assert.Equal(HttpStatusCode.Redirect, registered.StatusCode);
        Assert.Equal("/", registered.Headers.Location!.ToString());

        var account = await ReadAccountAsync("circuit-web@example.com");

        using var scope = factory.Services.CreateScope();
        var provider = Assert.IsType<AtriumRevalidatingAuthenticationStateProvider>(
            scope.ServiceProvider.GetRequiredService<AuthenticationStateProvider>());
        provider.SetAuthenticationState(
            Task.FromResult(new AuthenticationState(CreatePrincipal(account))));
        Assert.True((await provider.GetAuthenticationStateAsync()).User.Identity?.IsAuthenticated);

        var accountPage = await client.GetStringAsync("/account");
        var accountToken = AuthFormHelpers.ExtractToken(accountPage);
        var signedOut = await client.PostAsync(
            "/auth/sign-out-everywhere",
            AuthFormHelpers.Form(accountToken));
        Assert.Equal(HttpStatusCode.Redirect, signedOut.StatusCode);
        Assert.Equal("/login?message=signed-out-everywhere", signedOut.Headers.Location!.ToString());

        var after = await provider.GetAuthenticationStateAsync();
        Assert.False(after.User.Identity?.IsAuthenticated);

        var httpAfter = await client.GetAsync("/account");
        Assert.Equal(HttpStatusCode.Redirect, httpAfter.StatusCode);
        Assert.StartsWith("/login?returnUrl=", httpAfter.Headers.Location!.ToString());
    }

    private AccountManager CreateManager() =>
        new(
            fixture.CreateFactory(),
            new PasswordHasher<Account>(),
            TimeProvider.System,
            Options.Create(new AtriumSecurityOptions()));

    private static ClaimsPrincipal CreatePrincipal(Account account) =>
        new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, account.Id.ToString()),
            new Claim(ClaimTypes.Name, account.DisplayName),
            new Claim(ClaimTypes.Email, account.Email),
            new Claim(ClaimTypes.Role, account.Role.ToString()),
            new Claim(AtriumClaimTypes.DisplayName, account.DisplayName),
            new Claim(AtriumClaimTypes.SecurityStamp, account.SecurityStamp)
        ], CookieAuthenticationDefaults.AuthenticationScheme));

    private async Task<Account> ReadAccountAsync(string normalizedEmail)
    {
        await using var db = fixture.CreateDbContext();
        return await db.Accounts.AsNoTracking()
            .SingleAsync(account => account.NormalizedEmail == normalizedEmail);
    }
}
