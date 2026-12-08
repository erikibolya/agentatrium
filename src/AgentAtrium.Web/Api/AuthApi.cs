using System.Security.Claims;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Security;
using AgentAtrium.Infrastructure.Security;
using AgentAtrium.Web.Infrastructure;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Web.Api;

/// <summary>
/// The real form path for login, registration, logout and account security. The pages render plain
/// HTML forms so the browser performs a normal POST, the server can set/clear the HttpOnly cookie,
/// and the antiforgery token is validated in the same request.
/// </summary>
public static class AuthApi
{
    public const string LoginPath = "/login";
    public const string RegisterPath = "/register";

    public static IEndpointRouteBuilder MapAuthApi(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/auth");

        group.MapPost("/login", LoginAsync)
            .AllowAnonymous()
            .RequireRateLimiting(AtriumRateLimitPolicies.Auth);
        group.MapPost("/register", RegisterAsync)
            .AllowAnonymous()
            .RequireRateLimiting(AtriumRateLimitPolicies.Auth);
        group.MapPost("/logout", LogoutAsync)
            .AllowAnonymous()
            .RequireRateLimiting(AtriumRateLimitPolicies.Auth);
        group.MapPost("/password/change", ChangePasswordAsync)
            .RequireRateLimiting(AtriumRateLimitPolicies.Auth);
        group.MapPost("/sign-out-everywhere", SignOutEverywhereAsync)
            .RequireRateLimiting(AtriumRateLimitPolicies.Auth);

        return app;
    }

    private static async Task<IResult> LoginAsync(
        HttpContext context,
        AccountManager accounts,
        IAntiforgery antiforgery,
        IOptions<AtriumSecurityOptions> securityOptions)
    {
        if (!await ValidateAntiforgeryAsync(context, antiforgery))
        {
            return Results.Redirect(LoginPath + "?error=antiforgery");
        }

        if (!context.Request.HasFormContentType)
        {
            return Results.Redirect(LoginPath + "?error=invalid");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        var email = form["email"].ToString();
        var password = form["password"].ToString();
        var rememberMe = IsChecked(form["rememberMe"]);
        var returnUrl = ReturnUrl.Normalize(form["returnUrl"].ToString());

        var result = await accounts.AuthenticateAsync(email, password, context.RequestAborted);
        if (result.Status != AuthenticationStatus.Success || result.Account is null)
        {
            // Invalid credentials and a locked account share one public answer. The lockout is
            // still enforced server-side; the page never confirms whether an address exists.
            return Results.Redirect(WithReturnUrl(LoginPath + "?error=invalid", form["returnUrl"].ToString()));
        }

        await SignInAsync(context, result.Account, rememberMe, securityOptions.Value);
        return Results.Redirect(returnUrl);
    }

    private static async Task<IResult> RegisterAsync(
        HttpContext context,
        AccountManager accounts,
        IAntiforgery antiforgery,
        IOptions<AtriumSecurityOptions> securityOptions)
    {
        if (!await ValidateAntiforgeryAsync(context, antiforgery))
        {
            return Results.Redirect(RegisterPath + "?error=antiforgery");
        }

        if (!context.Request.HasFormContentType)
        {
            return Results.Redirect(RegisterPath + "?error=validation");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        var result = await accounts.RegisterAsync(
            form["displayName"].ToString(),
            form["email"].ToString(),
            form["password"].ToString(),
            form["confirmPassword"].ToString(),
            context.RequestAborted);

        if (result.Status == RegistrationStatus.Success && result.Account is not null)
        {
            // Registration establishes the session immediately, so record the sign-in time too:
            // /account shows "first sign-in" only for an account that has never been signed in.
            await accounts.RecordSignInAsync(result.Account.Id, context.RequestAborted);
            await SignInAsync(context, result.Account, rememberMe: false, securityOptions.Value);
            return Results.Redirect(ReturnUrl.Normalize(form["returnUrl"].ToString()));
        }

        if (result.Status == RegistrationStatus.DuplicateEmail)
        {
            // Non-enumerating: duplicates take the same generic path as any other rejected form.
            // The page never confirms that the address already exists; docs/AUTH.md explains the
            // residual, inherent signal of open registration (success vs. no account created).
            return Results.Redirect(WithReturnUrl(
                RegisterPath + "?error=validation",
                form["returnUrl"].ToString()));
        }

        var code = RegistrationErrorCode(result.Errors);
        return Results.Redirect(WithReturnUrl(RegisterPath + "?error=" + code, form["returnUrl"].ToString()));
    }

    private static async Task<IResult> LogoutAsync(
        HttpContext context,
        IAntiforgery antiforgery)
    {
        if (!await ValidateAntiforgeryAsync(context, antiforgery))
        {
            return Results.Redirect(LoginPath + "?error=antiforgery");
        }

        await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return Results.Redirect(LoginPath + "?message=signedout");
    }

    private static async Task<IResult> ChangePasswordAsync(
        HttpContext context,
        AccountManager accounts,
        AtriumCircuitAuthSignal circuits,
        IAntiforgery antiforgery)
    {
        if (!await ValidateAntiforgeryAsync(context, antiforgery))
        {
            return Results.Redirect("/account?error=antiforgery");
        }

        if (!TryGetAccountId(context, out var accountId))
        {
            return Results.Redirect(LoginPath + "?expired=1");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        var result = await accounts.ChangePasswordAsync(
            accountId,
            form["currentPassword"].ToString(),
            form["newPassword"].ToString(),
            form["confirmNewPassword"].ToString(),
            context.RequestAborted);

        if (result.Status != PasswordChangeStatus.Success)
        {
            var code = result.Status == PasswordChangeStatus.InvalidCurrentPassword
                ? "current-password"
                : "password-policy";
            return Results.Redirect("/account?error=" + code);
        }

        // The stamp changed, so every cookie including this one is already invalid. Terminate any
        // already-open circuit for this account as well, then clear the browser cookie and send
        // the operator back through sign-in.
        await circuits.NotifySecurityStampChangedAsync(accountId);
        await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return Results.Redirect(LoginPath + "?message=password-changed");
    }

    private static async Task<IResult> SignOutEverywhereAsync(
        HttpContext context,
        AccountManager accounts,
        AtriumCircuitAuthSignal circuits,
        IAntiforgery antiforgery)
    {
        if (!await ValidateAntiforgeryAsync(context, antiforgery))
        {
            return Results.Redirect("/account?error=antiforgery");
        }

        if (!TryGetAccountId(context, out var accountId))
        {
            return Results.Redirect(LoginPath + "?expired=1");
        }

        await accounts.RotateSecurityStampAsync(accountId, context.RequestAborted);
        await circuits.NotifySecurityStampChangedAsync(accountId);
        await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return Results.Redirect(LoginPath + "?message=signed-out-everywhere");
    }

    public static async Task SignInAsync(
        HttpContext context,
        Account account,
        bool rememberMe,
        AtriumSecurityOptions options,
        CancellationToken cancellationToken = default)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, account.Id.ToString()),
            new(ClaimTypes.Name, account.DisplayName),
            new(ClaimTypes.Email, account.Email),
            new(ClaimTypes.Role, account.Role.ToString()),
            new(AtriumClaimTypes.DisplayName, account.DisplayName),
            new(AtriumClaimTypes.SecurityStamp, account.SecurityStamp),
            new(AtriumClaimTypes.BootstrapAdmin, account.IsBootstrapAdmin ? "true" : "false")
        };

        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        var properties = new AuthenticationProperties
        {
            IsPersistent = rememberMe,
            AllowRefresh = true,
            ExpiresUtc = rememberMe
                ? DateTimeOffset.UtcNow.AddDays(Math.Max(1, options.RememberMeDays))
                : DateTimeOffset.UtcNow.AddHours(Math.Max(1, options.SessionHours))
        };

        await context.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(identity),
            properties);
    }

    private static bool TryGetAccountId(HttpContext context, out Guid accountId)
    {
        var value = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        return Guid.TryParse(value, out accountId);
    }

    private static bool IsChecked(string? value) =>
        string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, "on", StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, "1", StringComparison.Ordinal);

    private static string RegistrationErrorCode(IReadOnlyList<AccountFieldError> errors)
    {
        if (errors.Any(error => string.Equals(error.Field, "password", StringComparison.Ordinal)))
        {
            return "weak";
        }

        if (errors.Any(error => string.Equals(error.Field, "email", StringComparison.Ordinal)))
        {
            return "email";
        }

        if (errors.Any(error => string.Equals(error.Field, "displayName", StringComparison.Ordinal)))
        {
            return "name";
        }

        return errors.Any(error => string.Equals(error.Field, "confirmPassword", StringComparison.Ordinal))
            ? "mismatch"
            : "validation";
    }

    private static string WithReturnUrl(string path, string? returnUrl)
    {
        var normalized = ReturnUrl.Normalize(returnUrl, fallback: string.Empty);
        return normalized.Length == 0
            ? path
            : path + "&returnUrl=" + Uri.EscapeDataString(normalized);
    }

    private static async Task<bool> ValidateAntiforgeryAsync(HttpContext context, IAntiforgery antiforgery)
    {
        try
        {
            await antiforgery.ValidateRequestAsync(context);
            return true;
        }
        catch (AntiforgeryValidationException)
        {
            return false;
        }
    }
}
