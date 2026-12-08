using AgentAtrium.Web.Infrastructure;
using Microsoft.AspNetCore.Http;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The path allowlist is the first authorization layer. These cases fence the rule that made an
/// anonymous visitor able to render the Office: "/office/" is also the "/office" page route
/// (Blazor ignores the trailing slash), so a directory prefix is not allowed — only real static
/// file names are.
/// </summary>
public sealed class AtriumAuthPathsTests
{
    [Theory]
    [InlineData("", false)]
    [InlineData("/", false)]
    [InlineData("/office", false)]
    [InlineData("/office/", false)]
    [InlineData("/office/index.html", false)]
    [InlineData("/office/office-assets.json", true)]
    [InlineData("/office/desk.png", true)]
    [InlineData("/projects", false)]
    [InlineData("/projects/", false)]
    [InlineData("/login", true)]
    [InlineData("/login/", true)]
    [InlineData("/register", true)]
    [InlineData("/auth/login", true)]
    [InlineData("/auth/logout", true)]
    [InlineData("/api/health", true)]
    [InlineData("/api/loop/00000000-0000-0000-0000-000000000000", false)]
    [InlineData("/app.css", true)]
    [InlineData("/_framework/blazor.web.js", true)]
    [InlineData("/js/theme.js", true)]
    public void Allowlist_AllowsOnlyAuthHealthMachineRoutesAndStaticFiles(string path, bool allowed)
    {
        Assert.Equal(allowed, AtriumAuthPaths.AllowsAnonymous(new PathString(path)));
    }
}
