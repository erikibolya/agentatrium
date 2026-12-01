using AgentAtrium.Core.OpenCode;

namespace AgentAtrium.Tests.OpenCode;

public sealed class OpenCodeModelRefParserTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void TryParse_Blank_MeansNoModelOverride(string? value)
    {
        var parsed = OpenCodeModelRefParser.TryParse(value, out var model, out var error);

        Assert.True(parsed);
        Assert.Null(model);
        Assert.Null(error);
    }

    [Theory]
    [InlineData("anthropic/claude-sonnet-5-5", "anthropic", "claude-sonnet-5-5", null)]
    [InlineData("openai/gpt-5.4#high", "openai", "gpt-5.4", "high")]
    [InlineData("openrouter/anthropic/claude-sonnet-4", "openrouter", "anthropic/claude-sonnet-4", null)]
    [InlineData("  provider/model  ", "provider", "model", null)]
    public void TryParse_ValidReference_ReturnsProviderIdAndVariant(
        string value,
        string provider,
        string id,
        string? variant)
    {
        var parsed = OpenCodeModelRefParser.TryParse(value, out var model, out var error);

        Assert.True(parsed);
        Assert.Null(error);
        Assert.NotNull(model);
        Assert.Equal(provider, model!.ProviderId);
        Assert.Equal(id, model.Id);
        Assert.Equal(variant, model.Variant);
    }

    [Theory]
    [InlineData("model-only")]
    [InlineData("/model")]
    [InlineData("provider/")]
    [InlineData("provider/model#")]
    [InlineData("provider/model#   ")]
    public void TryParse_InvalidReference_ReturnsDiagnostic(string value)
    {
        var parsed = OpenCodeModelRefParser.TryParse(value, out var model, out var error);

        Assert.False(parsed);
        Assert.Null(model);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void Parse_InvalidReference_ThrowsFormatException()
    {
        var exception = Assert.Throws<FormatException>(
            () => OpenCodeModelRefParser.Parse("not-a-reference"));

        Assert.Contains("provider/id", exception.Message, StringComparison.Ordinal);
    }
}
