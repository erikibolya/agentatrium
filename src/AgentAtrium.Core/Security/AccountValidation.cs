using System.Net.Mail;

namespace AgentAtrium.Core.Security;

/// <summary>Pure validation helpers shared by registration and the bootstrap admin.</summary>
public static class AccountValidation
{
    public const int MaxDisplayNameLength = 120;
    public const int MaxEmailLength = 254;

    public static bool TryNormalizeDisplayName(
        string? value,
        out string displayName,
        out string? error)
    {
        displayName = (value ?? string.Empty).Trim();

        if (displayName.Length == 0)
        {
            error = "Enter a display name.";
            return false;
        }

        if (displayName.Length > MaxDisplayNameLength)
        {
            error = $"The display name must be at most {MaxDisplayNameLength} characters.";
            return false;
        }

        if (displayName.Any(char.IsControl))
        {
            error = "The display name contains an unsupported character.";
            return false;
        }

        error = null;
        return true;
    }

    /// <summary>
    /// Trims the address, rejects a display-name form such as <c>Name &lt;a@b&gt;</c> and returns
    /// the lower-invariant lookup value. The original trimmed address is available to callers from
    /// <paramref name="normalizedEmail"/> only for lookup; the canonical display address is kept by
    /// <see cref="TryNormalizeEmail(string?, out string, out string, out string?)"/>.
    /// </summary>
    public static bool TryNormalizeEmail(
        string? value,
        out string email,
        out string normalizedEmail,
        out string? error)
    {
        email = string.Empty;
        normalizedEmail = string.Empty;

        var trimmed = (value ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            error = "Enter your email address.";
            return false;
        }

        if (trimmed.Length > MaxEmailLength)
        {
            error = $"The email address must be at most {MaxEmailLength} characters.";
            return false;
        }

        if (trimmed.Any(char.IsWhiteSpace) || trimmed.Any(char.IsControl))
        {
            error = "Enter a valid email address.";
            return false;
        }

        try
        {
            var address = new MailAddress(trimmed);
            if (!string.IsNullOrEmpty(address.DisplayName)
                || !string.Equals(address.Address, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                error = "Enter a valid email address.";
                return false;
            }
        }
        catch (FormatException)
        {
            error = "Enter a valid email address.";
            return false;
        }

        email = trimmed;
        normalizedEmail = trimmed.ToLowerInvariant();
        error = null;
        return true;
    }

    public static bool TryNormalizeEmail(
        string? value,
        out string normalizedEmail,
        out string? error)
    {
        var valid = TryNormalizeEmail(value, out _, out normalizedEmail, out error);
        return valid;
    }
}
