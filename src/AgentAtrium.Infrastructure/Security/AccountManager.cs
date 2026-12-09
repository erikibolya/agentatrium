using System.Security.Cryptography;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Security;
using AgentAtrium.Infrastructure.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace AgentAtrium.Infrastructure.Security;

/// <summary>
/// Owns account registration, password verification, lockout and security-stamp rotation. It is
/// the only code that reads or writes <see cref="Account.PasswordHash"/>; callers only ever see a
/// typed result and never the hash.
/// </summary>
public sealed class AccountManager
{
    private static readonly string DummyHash =
        new PasswordHasher<Account>().HashPassword(new Account(), "Atrium-Dummy-Password-1!");

    private readonly IDbContextFactory<AtriumDbContext> _factory;
    private readonly IPasswordHasher<Account> _hasher;
    private readonly TimeProvider _time;
    private readonly AtriumSecurityOptions _options;

    public AccountManager(
        IDbContextFactory<AtriumDbContext> factory,
        IPasswordHasher<Account> hasher,
        TimeProvider time,
        IOptions<AtriumSecurityOptions> options)
    {
        _factory = factory;
        _hasher = hasher;
        _time = time;
        _options = options.Value;
    }

    /// <summary>Open registration. It always creates a normal user; the role is not an input.</summary>
    public Task<RegistrationResult> RegisterAsync(
        string? displayName,
        string? email,
        string? password,
        string? confirmPassword,
        CancellationToken cancellationToken = default) =>
        RegisterCoreAsync(
            displayName,
            email,
            password,
            confirmPassword,
            AccountRole.User,
            isBootstrapAdmin: false,
            cancellationToken);

    /// <summary>Used only by <see cref="AdminBootstrapService"/> while the account table is empty.</summary>
    internal Task<RegistrationResult> CreateBootstrapAdminAsync(
        string? displayName,
        string? email,
        string? password,
        CancellationToken cancellationToken = default) =>
        RegisterCoreAsync(
            displayName,
            email,
            password,
            password,
            AccountRole.Admin,
            isBootstrapAdmin: true,
            cancellationToken);

    public async Task<bool> AnyAccountsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        return await db.Accounts.AnyAsync(cancellationToken);
    }

    public async Task<Account?> FindByIdAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        return await db.Accounts.AsNoTracking().SingleOrDefaultAsync(x => x.Id == accountId, cancellationToken);
    }

    /// <summary>
    /// The explicit bootstrap administrator, if one exists. Startup backfill uses it after the
    /// one-time bootstrap configuration has been removed, so an existing installation still gets
    /// a membership row for every pre-auth project.
    /// </summary>
    public async Task<Account?> FindBootstrapAdminAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        return await db.Accounts
            .AsNoTracking()
            .Where(row => row.IsBootstrapAdmin && row.Role == AccountRole.Admin)
            .OrderBy(row => row.CreatedAt)
            .ThenBy(row => row.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<Account?> FindByEmailAsync(string? email, CancellationToken cancellationToken = default)
    {
        if (!AccountValidation.TryNormalizeEmail(email, out var normalized, out _))
        {
            return null;
        }

        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        return await db.Accounts.AsNoTracking()
            .SingleOrDefaultAsync(x => x.NormalizedEmail == normalized, cancellationToken);
    }

    public async Task<AuthenticationResult> AuthenticateAsync(
        string? email,
        string? password,
        CancellationToken cancellationToken = default)
    {
        if (!AccountValidation.TryNormalizeEmail(email, out var normalized, out _)
            || string.IsNullOrEmpty(password))
        {
            // Spend the same password-hash work as a real lookup so an unknown address is not
            // distinguishable by timing.
            _ = _hasher.VerifyHashedPassword(new Account(), DummyHash, password ?? string.Empty);
            return AuthenticationResult.InvalidCredentials();
        }

        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var account = await db.Accounts.SingleOrDefaultAsync(
            x => x.NormalizedEmail == normalized,
            cancellationToken);

        if (account is null)
        {
            _ = _hasher.VerifyHashedPassword(new Account(), DummyHash, password);
            return AuthenticationResult.InvalidCredentials();
        }

        // A deactivated account is indistinguishable from a wrong password on the public form,
        // but still spends the hash work so the two paths are not trivially distinguishable.
        if (account.DeactivatedAt is not null)
        {
            _ = _hasher.VerifyHashedPassword(account, account.PasswordHash, password);
            return AuthenticationResult.InvalidCredentials();
        }

        var now = _time.GetUtcNow();
        if (account.LockoutEnd is { } lockoutEnd && lockoutEnd > now)
        {
            return AuthenticationResult.LockedOut();
        }

        if (account.LockoutEnd is not null)
        {
            // The lockout has elapsed; start a fresh attempt window.
            account.LockoutEnd = null;
            account.AccessFailedCount = 0;
        }

        var verification = _hasher.VerifyHashedPassword(account, account.PasswordHash, password);
        if (verification == PasswordVerificationResult.Failed)
        {
            account.AccessFailedCount++;
            if (account.AccessFailedCount >= Math.Max(1, _options.MaxFailedAccessAttempts))
            {
                account.LockoutEnd = now.AddMinutes(Math.Max(1, _options.LockoutMinutes));
                account.AccessFailedCount = 0;
            }

            await db.SaveChangesAsync(cancellationToken);
            return AuthenticationResult.InvalidCredentials();
        }

        if (verification == PasswordVerificationResult.SuccessRehashNeeded)
        {
            account.PasswordHash = _hasher.HashPassword(account, password);
        }

        account.AccessFailedCount = 0;
        account.LockoutEnd = null;
        account.LastLoginAt = now;
        await db.SaveChangesAsync(cancellationToken);
        return AuthenticationResult.Success(account);
    }

    /// <summary>
    /// Changes the password, reissues the security stamp and therefore invalidates every existing
    /// cookie for the account. The caller signs the current session out explicitly.
    /// </summary>
    public async Task<PasswordChangeResult> ChangePasswordAsync(
        Guid accountId,
        string? currentPassword,
        string? newPassword,
        string? confirmNewPassword,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var account = await db.Accounts.SingleOrDefaultAsync(x => x.Id == accountId, cancellationToken);
        if (account is null)
        {
            return PasswordChangeResult.NotFound();
        }

        if (string.IsNullOrEmpty(currentPassword)
            || _hasher.VerifyHashedPassword(account, account.PasswordHash, currentPassword)
                == PasswordVerificationResult.Failed)
        {
            return PasswordChangeResult.InvalidCurrentPassword();
        }

        var errors = ValidateNewPassword(newPassword, confirmNewPassword);
        if (errors.Count > 0)
        {
            return PasswordChangeResult.Invalid(errors);
        }

        if (string.Equals(newPassword, currentPassword, StringComparison.Ordinal))
        {
            return PasswordChangeResult.Invalid(
                [new AccountFieldError("newPassword", "Choose a password different from the current one.")]);
        }

        account.PasswordHash = _hasher.HashPassword(account, newPassword!);
        account.PasswordChangedAt = _time.GetUtcNow();
        account.SecurityStamp = NewSecurityStamp();
        account.AccessFailedCount = 0;
        account.LockoutEnd = null;
        await db.SaveChangesAsync(cancellationToken);
        return PasswordChangeResult.Success();
    }

    /// <summary>
    /// Stamps the sign-in time for a session the caller has just established without a password
    /// check (open registration signs the new account in). Without it the account page would show
    /// "This is the first sign-in" while the user is already signed in.
    /// </summary>
    public async Task<bool> RecordSignInAsync(
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var account = await db.Accounts.SingleOrDefaultAsync(x => x.Id == accountId, cancellationToken);
        if (account is null)
        {
            return false;
        }

        account.LastLoginAt = _time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    /// <summary>Rotates the stamp so every existing cookie, including this one, stops validating.</summary>
    public async Task<bool> RotateSecurityStampAsync(
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var account = await db.Accounts.SingleOrDefaultAsync(x => x.Id == accountId, cancellationToken);
        if (account is null)
        {
            return false;
        }

        account.SecurityStamp = NewSecurityStamp();
        account.AccessFailedCount = 0;
        account.LockoutEnd = null;
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// Break-glass recovery for an existing account. It promotes the account to Admin and resets
    /// its password; it never creates a new account. Only the environment-gated bootstrap service
    /// calls it.
    /// </summary>
    internal async Task<bool> RecoverAdminAsync(
        string? email,
        string? password,
        CancellationToken cancellationToken = default)
    {
        if (!AccountValidation.TryNormalizeEmail(email, out var normalized, out _)
            || AtriumPasswordPolicy.Validate(password).Count > 0)
        {
            return false;
        }

        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var account = await db.Accounts.SingleOrDefaultAsync(
            x => x.NormalizedEmail == normalized,
            cancellationToken);
        if (account is null)
        {
            return false;
        }

        account.Role = AccountRole.Admin;
        account.IsBootstrapAdmin = true;
        account.PasswordHash = _hasher.HashPassword(account, password!);
        account.PasswordChangedAt = _time.GetUtcNow();
        account.SecurityStamp = NewSecurityStamp();
        account.AccessFailedCount = 0;
        account.LockoutEnd = null;
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    private async Task<RegistrationResult> RegisterCoreAsync(
        string? displayName,
        string? email,
        string? password,
        string? confirmPassword,
        AccountRole role,
        bool isBootstrapAdmin,
        CancellationToken cancellationToken)
    {
        var errors = new List<AccountFieldError>();

        if (!AccountValidation.TryNormalizeDisplayName(displayName, out var cleanName, out var nameError))
        {
            errors.Add(new AccountFieldError("displayName", nameError!));
        }

        var emailValid = AccountValidation.TryNormalizeEmail(email, out var cleanEmail, out var normalizedEmail, out var emailError);
        if (!emailValid)
        {
            errors.Add(new AccountFieldError("email", emailError!));
        }

        if (!string.Equals(password, confirmPassword, StringComparison.Ordinal))
        {
            errors.Add(new AccountFieldError("confirmPassword", "Passwords do not match."));
        }

        var policyErrors = AtriumPasswordPolicy.Validate(password);
        errors.AddRange(policyErrors.Select(error => new AccountFieldError("password", error)));

        if (errors.Count > 0)
        {
            return RegistrationResult.Invalid(errors);
        }

        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        if (await db.Accounts.AnyAsync(x => x.NormalizedEmail == normalizedEmail, cancellationToken))
        {
            return RegistrationResult.Duplicate();
        }

        var now = _time.GetUtcNow();
        var account = new Account
        {
            DisplayName = cleanName,
            Email = cleanEmail,
            NormalizedEmail = normalizedEmail,
            PasswordHash = _hasher.HashPassword(new Account(), password!),
            SecurityStamp = NewSecurityStamp(),
            Role = role,
            IsBootstrapAdmin = isBootstrapAdmin,
            CreatedAt = now,
            PasswordChangedAt = now
        };

        db.Accounts.Add(account);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            // The unique index is the authority; a registration race is a safe duplicate, never
            // a second account with the same normalized address.
            return RegistrationResult.Duplicate();
        }

        if (isBootstrapAdmin)
        {
            await AssignUnownedWorkAsync(db, account.Id, _time.GetUtcNow(), cancellationToken);
        }

        return RegistrationResult.Success(account);
    }

    private static IReadOnlyList<AccountFieldError> ValidateNewPassword(
        string? newPassword,
        string? confirmNewPassword)
    {
        var errors = new List<AccountFieldError>();
        if (!string.Equals(newPassword, confirmNewPassword, StringComparison.Ordinal))
        {
            errors.Add(new AccountFieldError("confirmNewPassword", "Passwords do not match."));
        }

        errors.AddRange(
            AtriumPasswordPolicy.Validate(newPassword)
                .Select(error => new AccountFieldError("newPassword", error)));
        return errors;
    }

    private static async Task AssignUnownedWorkAsync(
        AtriumDbContext db,
        Guid adminId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // Existing pre-auth projects and tasks are preserved; only a null owner is filled in.
        await db.Projects
            .Where(x => x.OwnerAccountId == null)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(x => x.OwnerAccountId, adminId),
                cancellationToken);
        await db.TaskItems
            .Where(x => x.OwnerAccountId == null)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(x => x.OwnerAccountId, adminId),
                cancellationToken);

        // Admin authorization bypasses membership, but the bootstrap admin still gets an explicit
        // row for every existing project so the installation's sharing history is complete.
        await ProjectMembershipBackfill.EnsureAdminMembershipsAsync(db, adminId, now, cancellationToken);
    }

    private static bool IsUniqueViolation(DbUpdateException exception) =>
        exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };

    private static string NewSecurityStamp() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    /// <summary>
    /// A fresh opaque stamp for an administrative role change or deactivation. Rotating it makes
    /// every cookie and live circuit for the account revalidate and sign out.
    /// </summary>
    public static string CreateSecurityStamp() => NewSecurityStamp();
}
