using System.Net;
using System.Text.RegularExpressions;

namespace AgentAtrium.Tests.Web;

/// <summary>Reads the real rendered antiforgery field and posts a real browser-style form.</summary>
internal static class AuthFormHelpers
{
    private static readonly Regex TokenInput = new(
        "<input[^>]*__RequestVerificationToken[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex ValueAttribute = new(
        "value=\"([^\"]+)\"",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static async Task<string> GetTokenAsync(HttpClient client, string path)
    {
        var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return ExtractToken(await response.Content.ReadAsStringAsync());
    }

    public static string ExtractToken(string html)
    {
        var input = TokenInput.Match(html);
        Assert.True(input.Success, "The page did not render an antiforgery input.");
        var value = ValueAttribute.Match(input.Value);
        Assert.True(value.Success, "The antiforgery input has no value.");
        return WebUtility.HtmlDecode(value.Groups[1].Value);
    }

    public static FormUrlEncodedContent Form(
        string? token,
        params (string Key, string Value)[] fields)
    {
        var values = new List<KeyValuePair<string, string>>();
        if (token is not null)
        {
            values.Add(new KeyValuePair<string, string>("__RequestVerificationToken", token));
        }

        values.AddRange(fields.Select(field =>
            new KeyValuePair<string, string>(field.Key, field.Value)));
        return new FormUrlEncodedContent(values);
    }
}
