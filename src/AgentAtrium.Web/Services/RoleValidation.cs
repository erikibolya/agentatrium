using System.Text.Json;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Web.Localization;

namespace AgentAtrium.Web.Services;

/// <summary>
/// The one set of role validation rules shared by the manual role editor and the AI draft parser.
/// Keeping the limits and error strings here means a draft cannot bypass a rule the human editor
/// enforces, and a later rule change cannot update only one path.
/// </summary>
internal static class RoleValidation
{
    public const int MaxNameChars = 120;
    public const int MaxAgentNameChars = 120;
    public const int MaxModelChars = 200;
    public const int MaxPromptChars = 16_384;
    public const int MaxPermissionsBytes = 4_096;

    public static bool IsValidName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var name = value.Trim();
        return name.Length <= MaxNameChars && name.All(character => !char.IsControl(character));
    }

    public static bool IsValidAgentName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var name = value.Trim();
        return name.Length <= MaxAgentNameChars;
    }

    public static bool IsValidPrompt(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var prompt = value.Trim();
        return prompt.Length <= MaxPromptChars;
    }

    public static bool IsValidModel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        var model = value.Trim();
        return model.Length <= MaxModelChars && OpenCodeModelRefParser.TryParse(model, out _, out _);
    }

    /// <summary>Mirrors the existing role editor rule: the permissions text is a JSON object.</summary>
    public static bool IsJsonObject(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(value);
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static string RoleNameRequired() => UiText.Settings.RoleNameRequired;

    public static string RoleNameTooLong() =>
        string.Format(
            System.Globalization.CultureInfo.CurrentCulture,
            UiText.Settings.RoleNameTooLong,
            MaxNameChars);

    public static string RoleNameTaken(string name) =>
        string.Format(
            System.Globalization.CultureInfo.CurrentCulture,
            UiText.Settings.RoleNameTaken,
            name);

    public static string AgentNameInvalid() =>
        string.Format(
            System.Globalization.CultureInfo.CurrentCulture,
            UiText.Messages.AgentNameInvalid,
            MaxAgentNameChars);

    public static string RolePromptRequired() => UiText.Messages.RolePromptRequired;

    public static string RolePromptTooLong() =>
        string.Format(
            System.Globalization.CultureInfo.CurrentCulture,
            UiText.Settings.RolePromptTooLong,
            MaxPromptChars);
}
