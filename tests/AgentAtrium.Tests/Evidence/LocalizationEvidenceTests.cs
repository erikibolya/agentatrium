using System.Text.RegularExpressions;

namespace AgentAtrium.Tests.Evidence;

/// <summary>
/// The committed browser evidence is part of the localization verification contract. A capture must
/// never carry a live antiforgery secret or a Blazor component-state payload, and every
/// <c>*-testids.txt</c> list must describe the document it was captured with, so the report can point
/// at the capture for a hook claim.
/// </summary>
public sealed class LocalizationEvidenceTests
{
    private const string EvidenceDirectory = "docs/evidence/localization-verification/html";

    /// <summary>The only protected-value spelling a committed capture may contain.</summary>
    private const string Redacted = "CfDJ8REDACTED";

    [Fact]
    public void CapturedDocuments_MatchTheirTestIdLists()
    {
        var directory = EvidencePath();
        var checkedDocuments = 0;

        foreach (var document in Directory.EnumerateFiles(directory, "*.html"))
        {
            var listPath = Path.ChangeExtension(document, null) + "-testids.txt";
            if (!File.Exists(listPath))
            {
                continue;
            }

            checkedDocuments++;
            var expected = TestIdPattern()
                .Matches(File.ReadAllText(document))
                .Select(match => match.Groups[1].Value)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .Select(id => $"data-testid=\"{id}\"")
                .ToArray();
            var listed = File.ReadAllLines(listPath)
                .Select(line => line.Trim())
                .Where(line => line.Length > 0)
                .ToArray();

            Assert.Equal(expected, listed);
        }

        Assert.True(
            checkedDocuments >= 5,
            $"Expected the board, office, runs, run detail and settings captures; found {checkedDocuments}.");
    }

    [Fact]
    public void CapturedDocuments_KeepTheEnglishAutomationHooks()
    {
        var board = File.ReadAllText(Path.Combine(EvidencePath(), "board-cs-testids.txt"));

        Assert.Contains("data-testid=\"language-switcher\"", board);
        Assert.Contains("data-testid=\"language-en\"", board);
        Assert.Contains("data-testid=\"language-cs\"", board);
        Assert.Contains("data-testid=\"nav-board\"", board);
        Assert.Contains("data-testid=\"board-tab-active\"", board);
        Assert.Contains("data-testid=\"task-row\"", board);
        Assert.Contains("data-testid=\"task-stop-reason\"", board);

        var settings = File.ReadAllText(Path.Combine(EvidencePath(), "settings-cs-testids.txt"));
        Assert.Contains("data-testid=\"settings-project-name\"", settings);

        var runDetail = File.ReadAllText(Path.Combine(EvidencePath(), "run-detail-cs-testids.txt"));
        Assert.Contains("data-testid=\"review-evidence-notice\"", runDetail);
        Assert.Contains("data-testid=\"review-summary\"", runDetail);
        Assert.Contains("data-testid=\"review-error\"", runDetail);
    }

    /// <summary>
    /// The captured documents are real prerendered responses, so they prove the rendered document
    /// language, not just the helper value. <c>App.razor</c> binds the attribute to the same code the
    /// assertions in <c>LocalizationRenderingTests.HtmlLanguageCode_FollowsTheChosenCulture</c> pin.
    /// </summary>
    [Fact]
    public void CapturedDocuments_DeclareTheChosenDocumentLanguage()
    {
        var directory = EvidencePath();
        var checkedDocuments = 0;

        foreach (var document in Directory.EnumerateFiles(directory, "*.html"))
        {
            var expected = Path.GetFileName(document).Contains("-cs.", StringComparison.Ordinal)
                ? "cs"
                : "en";
            Assert.Contains($"<html lang=\"{expected}\">", File.ReadAllText(document));
            checkedDocuments++;
        }

        Assert.True(checkedDocuments >= 5, $"Expected the committed captures; found {checkedDocuments}.");
    }

    /// <summary>
    /// The wiring itself: <c>App.razor</c> must keep writing the culture code to the document
    /// element. Without this the pre-rendered captures could pass while a future markup change
    /// drops the attribute.
    /// </summary>
    [Fact]
    public void AppRazor_BindsTheHtmlLanguageToTheCulture()
    {
        var app = File.ReadAllText(Path.Combine(RepoRoot(), "src", "AgentAtrium.Web", "Components", "App.razor"));

        Assert.Contains("<html lang=\"@AtriumCulture.HtmlLanguageCode\">", app);
    }

    [Fact]
    public void CommittedCaptures_CarryNoAntiforgeryTokenOrCookieValue()
    {
        var offenders = new List<string>();

        foreach (var file in Directory.EnumerateFiles(EvidencePath()))
        {
            var extension = Path.GetExtension(file);
            if (extension is not (".html" or ".txt" or ".json"))
            {
                continue;
            }

            offenders.AddRange(FindProtectedPayloads(File.ReadAllText(file), Path.GetFileName(file)));
        }

        Assert.True(
            offenders.Count == 0,
            "Committed captures must replace the whole antiforgery cookie value and the full Blazor " +
            $"component-state payload (including the descriptor values) with {Redacted}:" +
            Environment.NewLine +
            string.Join(Environment.NewLine, offenders));
    }

    /// <summary>
    /// Proves the fence catches exactly the defect the review found: a payload that was only
    /// prefix-truncated (`CfDJ8REDACTED\u002B...`) still counts as live component state.
    /// </summary>
    [Theory]
    [InlineData("Set-Cookie: .AspNetCore.Antiforgery.x=CfDJ8REDACTED; path=/; samesite=strict")]
    [InlineData("\"descriptor\":\"CfDJ8REDACTED\"")]
    [InlineData("<!--Blazor-Server-Component-State:CfDJ8REDACTED>")]
    public void RedactionFence_AcceptsTheExactToken(string probe)
    {
        Assert.Empty(FindProtectedPayloads(probe, "probe.html"));
    }

    [Theory]
    [InlineData("\"descriptor\":\"CfDJ8REDACTED\\u002BLl9fcMLTxewvY0NuuatWJ9605tSDw\"")]
    [InlineData("<!--Blazor-Server-Component-State:CfDJ8REDACTEDjA6ZUdizjJJdzQNDxAIYEu8Zpohl")]
    [InlineData("Set-Cookie: .AspNetCore.Antiforgery.x=CfDJ8QwErTyUiOpAsDfGh; path=/")]
    public void RedactionFence_RejectsAPartiallyRedactedPayload(string probe)
    {
        Assert.NotEmpty(FindProtectedPayloads(probe, "probe.html"));
    }

    /// <summary>
    /// Finds protected payloads in one capture. The cookie value and the component-state tokens all
    /// share the data-protection prefix; the fence accepts only the bare <c>CfDJ8REDACTED</c>
    /// spelling, so a payload that merely starts with the token fails.
    /// </summary>
    private static IReadOnlyList<string> FindProtectedPayloads(string content, string name)
    {
        var offenders = new List<string>();

        foreach (Match match in ProtectedPayloadPattern().Matches(content))
        {
            if (!string.Equals(match.Value, Redacted, StringComparison.Ordinal))
            {
                offenders.Add($"{name}: {Describe(match.Value)}");
            }
        }

        return offenders;
    }

    private static string Describe(string value) =>
        value.Length <= 24 ? value : value[..24] + "…";

    private static string EvidencePath()
    {
        var path = Path.Combine(
            RepoRoot(),
            EvidenceDirectory.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(Directory.Exists(path), $"Expected the evidence directory at {path}.");
        return path;
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null &&
               !File.Exists(Path.Combine(directory.FullName, "AgentAtrium.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory!.FullName;
    }

    private static Regex TestIdPattern() => new("data-testid=\"([^\"]+)\"", RegexOptions.Compiled);

    /// <summary>
    /// Every protected value starts with the data-protection prefix. The match continues through
    /// base64 characters and the JSON <c>\u00XX</c> escapes Blazor uses, so a truncated value is
    /// one long match rather than a prefix followed by unrelated text.
    /// </summary>
    private static Regex ProtectedPayloadPattern() =>
        new("CfDJ8(?:[0-9A-Za-z_+/=.\\-]|\\\\u00[0-9A-Fa-f]{2})*", RegexOptions.Compiled);
}
