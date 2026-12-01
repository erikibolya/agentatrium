using AgentAtrium.Core.Reviews;

namespace AgentAtrium.Tests.Reviews;

public sealed class ReviewVerdictParserTests
{
    [Fact]
    public void Parse_ValidApproveWithFindings_ReturnsTypedVerdict()
    {
        var output = """
            {
              "verdict": "approve",
              "summary": "The change meets the criteria.",
              "findings": [
                { "file": "src/AgentAtrium.Web/Program.cs", "line": 12, "severity": "nit", "message": "Consider a constant." }
              ],
              "feedback": "Ship it."
            }
            """;

        var result = ReviewVerdictParser.Parse(output);

        Assert.True(result.Succeeded);
        Assert.Equal(ReviewVerdict.Approve, result.Result!.Verdict);
        Assert.Equal("The change meets the criteria.", result.Result.Summary);
        Assert.Equal("Ship it.", result.Result.Feedback);
        var finding = Assert.Single(result.Result.Findings);
        Assert.Equal("src/AgentAtrium.Web/Program.cs", finding.File);
        Assert.Equal(12, finding.Line);
        Assert.Equal(ReviewFindingSeverity.Nit, finding.Severity);
        Assert.Equal("src/AgentAtrium.Web/Program.cs:12", finding.Location);
    }

    [Fact]
    public void Parse_FencedJson_IsAccepted()
    {
        var output = """
            Here is my verdict.

            ```json
            { "verdict": "reject", "summary": "The verify evidence is stale.", "findings": [], "feedback": "Re-run verify." }
            ```
            """;

        var result = ReviewVerdictParser.Parse(output);

        Assert.True(result.Succeeded);
        Assert.Equal(ReviewVerdict.Reject, result.Result!.Verdict);
        Assert.Equal("Re-run verify.", result.Result.Feedback);
    }

    [Fact]
    public void Parse_MissingFeedback_FallsBackToSummary()
    {
        var result = ReviewVerdictParser.Parse(
            """{ "verdict": "approve", "summary": "Looks right.", "findings": [] }""");

        Assert.True(result.Succeeded);
        Assert.Equal("Looks right.", result.Result!.Feedback);
    }

    [Theory]
    [InlineData("", "EmptyVerdict")]
    [InlineData("I approve this change.", "MalformedVerdict")]
    [InlineData("{ \"verdict\": ", "MalformedVerdict")]
    [InlineData("{ \"summary\": \"No verdict.\" }", "MissingVerdict")]
    [InlineData("{ \"verdict\": \"maybe\", \"summary\": \"Unsure.\" }", "InvalidVerdict")]
    [InlineData("{ \"verdict\": \"approve\" }", "MissingSummary")]
    [InlineData("{ \"verdict\": \"approve\", \"summary\": \"ok\", \"findings\": {} }", "InvalidFindings")]
    public void Parse_InvalidOutput_ReturnsTypedFailureWithoutApproval(string output, string expectedCode)
    {
        var result = ReviewVerdictParser.Parse(output);

        Assert.False(result.Succeeded);
        Assert.Null(result.Result);
        Assert.Equal(expectedCode, result.ErrorCode);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
    }

    [Fact]
    public void Parse_InvalidSeverity_IsRejectedInsteadOfApproved()
    {
        var result = ReviewVerdictParser.Parse(
            """
            {
              "verdict": "approve",
              "summary": "ok",
              "findings": [ { "file": "a.cs", "severity": "catastrophic", "message": "bad" } ]
            }
            """);

        Assert.False(result.Succeeded);
        Assert.Equal("InvalidFinding", result.ErrorCode);
    }

    [Fact]
    public void Parse_InvalidLine_IsRejected()
    {
        var result = ReviewVerdictParser.Parse(
            """
            {
              "verdict": "reject",
              "summary": "bad",
              "findings": [ { "file": "a.cs", "line": 0, "severity": "major", "message": "bad" } ]
            }
            """);

        Assert.False(result.Succeeded);
        Assert.Equal("InvalidFinding", result.ErrorCode);
    }

    [Fact]
    public void Parse_TooManyFindings_IsRejected()
    {
        var findings = string.Join(
            ",",
            Enumerable.Range(0, ReviewVerdictParser.MaxFindings + 1)
                .Select(index => $"{{\"file\":\"f{index}.cs\",\"severity\":\"nit\",\"message\":\"m\"}}"));

        var result = ReviewVerdictParser.Parse(
            $"{{\"verdict\":\"reject\",\"summary\":\"many\",\"findings\":[{findings}]}}");

        Assert.False(result.Succeeded);
        Assert.Equal("TooManyFindings", result.ErrorCode);
    }

    [Fact]
    public void Parse_OverLimitOutput_IsRejectedWithoutTruncationIntoAVerdict()
    {
        var output = new string('x', ReviewVerdictParser.MaxOutputBytes + 1);

        var result = ReviewVerdictParser.Parse(output);

        Assert.False(result.Succeeded);
        Assert.Equal("VerdictTooLarge", result.ErrorCode);
    }

    [Fact]
    public void Parse_IsDeterministic()
    {
        const string output =
            """{ "verdict": "reject", "summary": "No tests.", "findings": [], "feedback": "Add a test." }""";

        var first = ReviewVerdictParser.Parse(output);
        var second = ReviewVerdictParser.Parse(output);

        Assert.True(first.Succeeded);
        Assert.Equal(first.Result!.Verdict, second.Result!.Verdict);
        Assert.Equal(first.Result.Summary, second.Result.Summary);
        Assert.Equal(first.Result.Feedback, second.Result.Feedback);
    }
}
