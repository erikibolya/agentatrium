using AgentAtrium.Core.Localization;

namespace AgentAtrium.Core.Prompts;

/// <summary>
/// Turns the selected language into one deterministic directive for every prompt that produces
/// text a person reads. The directive never changes the structure, the JSON schema or any code,
/// status or identifier: only the prose the model writes.
/// </summary>
public static class PromptOutputLanguage
{
    /// <summary>
    /// The requested language as a supported code, or <c>null</c> when the caller did not choose
    /// one. A null value keeps the prompt byte-identical to the pre-localization output.
    /// </summary>
    public static string? Normalize(string? language) => AtriumLanguages.Normalize(language);

    /// <summary>The rendered directive, or an empty string when no language was requested.</summary>
    public static string Directive(string? language) => Normalize(language) switch
    {
        AtriumLanguages.Czech =>
            "- Write every task title, description, acceptance criteria, review summary, findings and run summary in Czech (čeština). Write code, identifiers, log lines, commands and file paths unchanged.",
        AtriumLanguages.English =>
            "- Write every task title, description, acceptance criteria, review summary, findings and run summary in English. Write code, identifiers, log lines, commands and file paths unchanged.",
        _ => string.Empty
    };

    /// <summary>
    /// Appends the directive to an existing section body. The result keeps the prompt's line
    /// endings and never introduces a blank section when no language was requested.
    /// </summary>
    public static string AppendDirective(string body, string? language)
    {
        var directive = Directive(language);
        if (directive.Length == 0)
        {
            return body;
        }

        return string.IsNullOrEmpty(body)
            ? directive
            : body + "\n" + directive;
    }
}
