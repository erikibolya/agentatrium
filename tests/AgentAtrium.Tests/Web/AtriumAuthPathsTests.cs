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
    [InlineData("/api/health/ready", true)]
    [InlineData("/api/loop/00000000-0000-0000-0000-000000000000", false)]
    [InlineData("/app.css", true)]
    [InlineData("/_framework/blazor.web.js", true)]
    [InlineData("/js/theme.js", true)]
    public void Allowlist_AllowsOnlyAuthHealthMachineRoutesAndStaticFiles(string path, bool allowed)
    {
        Assert.Equal(allowed, AtriumAuthPaths.AllowsAnonymous(new PathString(path), HttpMethods.Get));
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public void StaticAssetExtension_DoesNotAdmitStateChangingMethods(string method)
    {
        // A future API route that happens to end in a static asset extension must not become
        // anonymous because of its file name. Only a real read (GET/HEAD) may use the extension
        // rule; auth and machine prefixes keep their own method policy.
        Assert.False(AtriumAuthPaths.AllowsAnonymous(new PathString("/office/office-assets.json"), method));
        Assert.False(AtriumAuthPaths.AllowsAnonymous(new PathString("/some/report.css"), method));
        // /_framework is a prefix entry on purpose (framework files, including fingerprints); the
        // extension rule itself no longer admits a write.
        Assert.True(AtriumAuthPaths.AllowsAnonymous(new PathString("/_framework/blazor.web.js"), method));
    }

    [Fact]
    public void StaticAssetExtension_AllowsHead()
    {
        Assert.True(AtriumAuthPaths.AllowsAnonymous(new PathString("/app.css"), HttpMethods.Head));
    }

    [Fact]
    public void MissingMethod_FailsClosedForStaticExtensions()
    {
        // The method argument is required so a caller cannot fall back to an implicit GET. A null
        // that reaches the method at runtime must also stay closed, never act as a read.
        Assert.False(AtriumAuthPaths.AllowsAnonymous(new PathString("/app.css"), null!));
        Assert.False(AtriumAuthPaths.AllowsAnonymous(new PathString("/office/office-assets.json"), null!));
    }

    [Fact]
    public void AuthAndMachinePrefixes_KeepTheirVerbs()
    {
        Assert.True(AtriumAuthPaths.AllowsAnonymous(new PathString("/auth/login"), HttpMethods.Post));
        Assert.True(AtriumAuthPaths.AllowsAnonymous(new PathString("/api/maintenance/drain"), HttpMethods.Post));
        Assert.True(AtriumAuthPaths.AllowsAnonymous(
            new PathString("/api/worker/workers/abc/runs"), HttpMethods.Post));
    }
}
