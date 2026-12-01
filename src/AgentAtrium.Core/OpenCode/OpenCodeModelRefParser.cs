namespace AgentAtrium.Core.OpenCode;

/// <summary>
/// Parses the <c>Role.Model</c> setting into the published OpenCode model reference.
/// The stored form is <c>provider/id</c> with an optional <c>#variant</c> suffix, for example
/// <c>anthropic/claude-sonnet-5-5</c> or <c>openai/gpt-5.4#high</c>.
/// </summary>
/// <remarks>
/// The provider is the text before the first <c>/</c>; the model id is the rest, so a nested id
/// such as <c>openrouter/anthropic/claude-sonnet-4</c> keeps its slashes. The optional variant is
/// the text after the first <c>#</c>. A blank value means "no model override" and parses to
/// <see langword="null"/>.
/// </remarks>
public static class OpenCodeModelRefParser
{
    /// <summary>
    /// Parses <paramref name="value"/>. Returns <see langword="true"/> for a blank value with a
    /// <see langword="null"/> model, or for a valid reference. Returns <see langword="false"/> and
    /// a diagnostic when the value is malformed.
    /// </summary>
    public static bool TryParse(
        string? value,
        out OpenCodeModelRef? model,
        out string? error)
    {
        model = null;
        error = null;

        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        var text = value.Trim();
        var hash = text.IndexOf('#');
        string reference;
        string? variant = null;

        if (hash >= 0)
        {
            reference = text[..hash].Trim();
            variant = text[(hash + 1)..].Trim();

            if (variant.Length == 0)
            {
                error = "The model variant after '#' is empty.";
                return false;
            }
        }
        else
        {
            reference = text;
        }

        var slash = reference.IndexOf('/');
        if (slash < 0)
        {
            error = "The model reference must be 'provider/id'.";
            return false;
        }

        var provider = reference[..slash].Trim();
        var id = reference[(slash + 1)..].Trim();

        if (provider.Length == 0)
        {
            error = "The model provider before '/' is empty.";
            return false;
        }

        if (id.Length == 0)
        {
            error = "The model id after '/' is empty.";
            return false;
        }

        model = new OpenCodeModelRef(id, provider, variant);
        return true;
    }

    /// <summary>
    /// Parses <paramref name="value"/> or throws a <see cref="FormatException"/> with the
    /// diagnostic. Prefer <see cref="TryParse"/> when the caller must persist a typed failure.
    /// </summary>
    public static OpenCodeModelRef? Parse(string? value)
    {
        if (TryParse(value, out var model, out var error))
        {
            return model;
        }

        throw new FormatException(error);
    }
}
