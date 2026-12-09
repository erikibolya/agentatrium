using AgentAtrium.Core.Domain;

namespace AgentAtrium.Infrastructure.Security;

public sealed record AccountFieldError(string Field, string Message);

public enum RegistrationStatus
{
    Success,
    ValidationFailed,
    DuplicateEmail
}

public sealed class RegistrationResult
{
    private RegistrationResult(
        RegistrationStatus status,
        Account? account,
        IReadOnlyList<AccountFieldError> errors)
    {
        Status = status;
        Account = account;
        Errors = errors;
    }

    public RegistrationStatus Status { get; }

    public Account? Account { get; }

    public IReadOnlyList<AccountFieldError> Errors { get; }

    public static RegistrationResult Success(Account account) =>
        new(RegistrationStatus.Success, account, []);

    public static RegistrationResult Invalid(IReadOnlyList<AccountFieldError> errors) =>
        new(RegistrationStatus.ValidationFailed, null, errors);

    /// <summary>
    /// The caller must not surface this distinction on the public form; it exists so tests and
    /// server-side diagnostics can tell a race/duplicate from a validation failure.
    /// </summary>
    public static RegistrationResult Duplicate() =>
        new(RegistrationStatus.DuplicateEmail, null, []);
}

public enum AuthenticationStatus
{
    Success,
    InvalidCredentials,
    LockedOut
}

public sealed class AuthenticationResult
{
    private AuthenticationResult(AuthenticationStatus status, Account? account)
    {
        Status = status;
        Account = account;
    }

    public AuthenticationStatus Status { get; }

    public Account? Account { get; }

    public static AuthenticationResult Success(Account account) =>
        new(AuthenticationStatus.Success, account);

    public static AuthenticationResult InvalidCredentials() =>
        new(AuthenticationStatus.InvalidCredentials, null);

    public static AuthenticationResult LockedOut() =>
        new(AuthenticationStatus.LockedOut, null);
}

public enum PasswordChangeStatus
{
    Success,
    NotFound,
    InvalidCurrentPassword,
    ValidationFailed
}

public sealed class PasswordChangeResult
{
    private PasswordChangeResult(
        PasswordChangeStatus status,
        IReadOnlyList<AccountFieldError> errors)
    {
        Status = status;
        Errors = errors;
    }

    public PasswordChangeStatus Status { get; }

    public IReadOnlyList<AccountFieldError> Errors { get; }

    public static PasswordChangeResult Success() =>
        new(PasswordChangeStatus.Success, []);

    public static PasswordChangeResult NotFound() =>
        new(PasswordChangeStatus.NotFound, []);

    public static PasswordChangeResult InvalidCurrentPassword() =>
        new(
            PasswordChangeStatus.InvalidCurrentPassword,
            [new AccountFieldError("currentPassword", "The current password is incorrect.")]);

    public static PasswordChangeResult Invalid(IReadOnlyList<AccountFieldError> errors) =>
        new(PasswordChangeStatus.ValidationFailed, errors);
}
