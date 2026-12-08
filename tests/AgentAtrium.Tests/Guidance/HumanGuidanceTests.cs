using AgentAtrium.Core.Guidance;

namespace AgentAtrium.Tests.Guidance;

/// <summary>
/// Direct contract tests for the validation and redaction that run before a retry note is stored
/// and again before it is rendered into a run prompt.
/// </summary>
public sealed class HumanGuidanceTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \n\t ")]
    public void Normalize_BlankInput_ReturnsNullSoARetryWithoutANoteIsUnchanged(string? note)
    {
        Assert.Null(HumanGuidance.Normalize(note));
        Assert.False(HumanGuidance.IsUnusable(note));
        Assert.False(HumanGuidance.IsTooLong(note));
    }

    [Theory]
    [InlineData("\u0000\u0001\u0002\u0003")]
    [InlineData("\u0007")]
    [InlineData("\u0000 \u0001")]
    public void Unusable_NoteWithoutReadableText_IsRejectedInsteadOfSilentlyDropped(string note)
    {
        Assert.Null(HumanGuidance.Normalize(note));
        Assert.True(HumanGuidance.IsUnusable(note));
        Assert.False(HumanGuidance.IsTooLong(note));
    }

    [Fact]
    public void IsUnusable_ReadableNoteWithControlCharacters_IsUsable()
    {
        const string note = "Retry the empty-state branch.\u0000";

        Assert.Equal("Retry the empty-state branch.", HumanGuidance.Normalize(note));
        Assert.False(HumanGuidance.IsUnusable(note));
    }

    [Fact]
    public void IsTooLong_IsMeasuredAfterTrimming()
    {
        var atLimit = new string('x', HumanGuidance.MaxLength);
        var overLimit = new string('x', HumanGuidance.MaxLength + 1);

        Assert.False(HumanGuidance.IsTooLong(atLimit));
        Assert.True(HumanGuidance.IsTooLong(overLimit));
        Assert.False(HumanGuidance.IsTooLong("  " + atLimit + "  "));
    }

    [Fact]
    public void Normalize_TrimsAndKeepsReadableWhitespace()
    {
        var result = HumanGuidance.Normalize(" \r\nFirst line\nSecond\tline\r\n ");

        Assert.Equal("First line\nSecond\tline", result);
    }

    [Fact]
    public void Normalize_CapsInputThatReachesItWithoutTheServiceLengthCheck()
    {
        var note = new string('x', HumanGuidance.MaxLength + 500);

        var result = HumanGuidance.Normalize(note);

        Assert.NotNull(result);
        Assert.EndsWith("…", result, StringComparison.Ordinal);
        Assert.Equal(HumanGuidance.MaxLength + 1, result.Length);
    }

    [Fact]
    public void Normalize_RedactsCommonCredentialShapes()
    {
        const string note = """
            token=super-secret-value
            password: hunter2
            Authorization: Basic dXNlcjpwYXNz
            Bearer abc.def.ghi
            api_key = sk-abcdefghijklmnopqrst
            AKIAIOSFODNN7EXAMPLE
            ghp_abcdefghijklmnopqrstuvwxyz0123456789
            -----BEGIN RSA PRIVATE KEY-----
            MIIEowIBAAKCAQEA
            -----END RSA PRIVATE KEY-----
            """;

        var result = HumanGuidance.Normalize(note);

        Assert.NotNull(result);
        Assert.DoesNotContain("super-secret-value", result);
        Assert.DoesNotContain("hunter2", result);
        Assert.DoesNotContain("dXNlcjpwYXNz", result);
        Assert.DoesNotContain("abc.def.ghi", result);
        Assert.DoesNotContain("abcdefghijklmnopqrst", result);
        Assert.DoesNotContain("AKIAIOSFODNN7EXAMPLE", result);
        Assert.DoesNotContain("ghp_abcdefghijklmnopqrstuvwxyz0123456789", result);
        Assert.DoesNotContain("MIIEowIBAAKCAQEA", result);
        Assert.Contains(HumanGuidance.Redacted, result);
    }

    [Fact]
    public void Normalize_KeepsOrdinaryDiagnosisTextIntact()
    {
        const string note =
            "The review failed because the empty-state test only asserts the handler ran. " +
            "Assert the rendered empty text and keep the existing verify command.";

        Assert.Equal(note, HumanGuidance.Normalize(note));
    }
}
