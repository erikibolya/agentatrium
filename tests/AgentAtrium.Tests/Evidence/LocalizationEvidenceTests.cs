using System.Text.RegularExpressions;

namespace AgentAtrium.Tests.Evidence;

/// <summary>
/// The committed browser evidence is part of the localization verification contract. A capture must
/// never carry a live antiforgery secret, and every `<c>*-testids.txt</c>` list must describe the
/// document it was captured with, so the report can point at the capture for a hook claim.
/// </summary>
public sealed class LocalizationEvidenceTests
{
    private const string EvidenceDirectory = "docs/evidence/localization-verification/html";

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

            var content = File.ReadAllText(file);
            foreach (Match match in AntiforgeryTokenPattern().Matches(content))
            {
                offenders.Add($"{Path.GetFileName(file)} lines: {Describe(match.Value)}");
            }

            foreach (var line in content.Split('\n'))
            {
                if (line.StartsWith("Set-Cookie:", StringComparison.OrdinalIgnoreCase) &&
                    line.Contains("Antiforgery", StringComparison.OrdinalIgnoreCase) &&
                    !line.Contains("=CfDJ8REDACTED", StringComparison.Ordinal))
                {
                    offenders.Add($"{Path.GetFileName(file)} header: {line.Trim()}");
                }
            }
        }

        Assert.True(
            offenders.Count == 0,
            "Committed captures must redact the antiforgery value and the Blazor component-state tokens " +
            "before they are committed (replace them with CfDJ8REDACTED):" + Environment.NewLine +
            string.Join(Environment.NewLine, offenders));
    }

    private static string Describe(string value) =>
        value.Length <= 12 ? value : value[..12] + "…";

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

    private static Regex AntiforgeryTokenPattern() =>
        new("CfDJ8(?!REDACTED\\b)[0-9A-Za-z_+/=.\\-]{8,}", RegexOptions.Compiled);
}
