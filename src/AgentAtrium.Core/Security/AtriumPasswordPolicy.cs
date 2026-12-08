namespace AgentAtrium.Core.Security;

/// <summary>
/// The documented password policy for every first-party account. It is intentionally shared by
/// registration, password change and the bootstrap admin so there is exactly one rule set.
/// </summary>
public static class AtriumPasswordPolicy
{
    public const int MinimumLength = 12;
    public const int MaximumLength = 256;

    public const string Description =
        "Use at least 12 characters with an uppercase letter, a lowercase letter, a number and a symbol.";

    /// <summary>
    /// Returns the policy violations for a candidate password. An empty list means the password is
    /// acceptable. A null or whitespace password is always rejected.
    /// </summary>
    public static IReadOnlyList<string> Validate(string? password)
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(password))
        {
            errors.Add("Enter a password.");
            return errors;
        }

        if (password.Length < MinimumLength)
        {
            errors.Add($"Use at least {MinimumLength} characters.");
        }

        if (password.Length > MaximumLength)
        {
            errors.Add($"Use at most {MaximumLength} characters.");
        }

        if (!password.Any(char.IsUpper))
        {
            errors.Add("Add an uppercase letter.");
        }

        if (!password.Any(char.IsLower))
        {
            errors.Add("Add a lowercase letter.");
        }

        if (!password.Any(char.IsDigit))
        {
            errors.Add("Add a number.");
        }

        if (password.All(char.IsLetterOrDigit))
        {
            errors.Add("Add a symbol.");
        }

        return errors;
    }
}
