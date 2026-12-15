using System.Globalization;
using System.Reflection;
using AgentAtrium.Web.Localization;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The explicit EN/CS copy contract for the knowledge pages. The catalog parity test covers every
/// key; this test pins the representative strings a person reads and proves the Czech group does
/// not inherit its neighbours' English text.
/// </summary>
public sealed class KnowledgeCatalogTests
{
    [Fact]
    public void KnowledgeCatalog_EnglishCopyMatchesTheDesignContract()
    {
        var en = EnglishText.Instance.Knowledge;

        Assert.Equal("Project knowledge", en.ProjectHeading);
        Assert.Equal("Role knowledge", en.RoleHeading);
        Assert.Equal("Proposal inbox", en.InboxHeading);
        Assert.Equal(
            "Curated guidance injected into every run in this project. Only approved entries are used.",
            en.ProjectSubtitle);
        Assert.Equal(
            "New entries and edits waiting for a decision. A decision never changes the live entry until it is approved.",
            en.InboxSubtitle);
        Assert.Equal("Floor 01 / Knowledge", en.Floor);
        Assert.Equal("New entry", en.NewEntry);
        Assert.Equal("Submit for review", en.SubmitProposal);
        Assert.Equal("Save and approve", en.SaveAndApprove);
        Assert.Equal("Waiting for review", en.StatusPending);
        Assert.Equal("Review due", en.StatusReviewDue);
        Assert.Equal("Superseded", en.StatusSuperseded);
        Assert.Equal("Results: {0}", en.ResultsCount);
        Assert.Equal("Page {0} of {1}", en.PageOf);
        Assert.Equal("Citations: {0}", en.CitationsCount);
        Assert.Equal("Knowledge", en.SettingsRoleLink);
        Assert.Equal("Open knowledge for role {0}", en.SettingsRoleLinkAria);
        Assert.Equal("Approved: {0}", en.SettingsRoleCount);
        Assert.Equal("Only a reviewer or administrator can decide proposals.", en.ReviewerOnly);
        Assert.Equal("Only an administrator can do that.", en.AdminOnly);
        Assert.Equal(
            "This project is archived. Knowledge is read-only until the project is restored.",
            en.ProjectArchived);
        Assert.Equal("Knowledge", EnglishText.Instance.Nav.Knowledge);
    }

    [Fact]
    public void KnowledgeCatalog_CzechCopyMatchesTheDesignContract()
    {
        var cs = CzechText.Instance.Knowledge;

        Assert.Equal("Znalosti projektu", cs.ProjectHeading);
        Assert.Equal("Znalosti role", cs.RoleHeading);
        Assert.Equal("Schránka návrhů", cs.InboxHeading);
        Assert.Equal(
            "Kurátorovaná doporučení vkládaná do každého běhu v tomto projektu. Používají se jen schválené záznamy.",
            cs.ProjectSubtitle);
        Assert.Equal(
            "Nové záznamy a úpravy čekající na rozhodnutí. Rozhodnutí nezmění živý záznam, dokud není schváleno.",
            cs.InboxSubtitle);
        Assert.Equal("Podlaží 01 / Znalosti", cs.Floor);
        Assert.Equal("Nový záznam", cs.NewEntry);
        Assert.Equal("Odeslat k revizi", cs.SubmitProposal);
        Assert.Equal("Uložit a schválit", cs.SaveAndApprove);
        Assert.Equal("Čeká na revizi", cs.StatusPending);
        Assert.Equal("K revizi", cs.StatusReviewDue);
        Assert.Equal("Nahrazeno", cs.StatusSuperseded);
        Assert.Equal("Výsledky: {0}", cs.ResultsCount);
        Assert.Equal("Strana {0} z {1}", cs.PageOf);
        Assert.Equal("Citace: {0}", cs.CitationsCount);
        Assert.Equal("Znalosti", cs.SettingsRoleLink);
        Assert.Equal("Otevřít znalosti role {0}", cs.SettingsRoleLinkAria);
        Assert.Equal("Schváleno: {0}", cs.SettingsRoleCount);
        Assert.Equal("O návrzích může rozhodnout jen recenzent nebo administrátor.", cs.ReviewerOnly);
        Assert.Equal("Tuto akci může provést jen administrátor.", cs.AdminOnly);
        Assert.Equal(
            "Tento projekt je archivovaný. Znalosti jsou až do obnovení projektu jen pro čtení.",
            cs.ProjectArchived);
        Assert.Equal("Znalosti", CzechText.Instance.Nav.Knowledge);
    }

    [Fact]
    public void CzechKnowledgeGroup_OverridesEveryEnglishProperty()
    {
        var missing = new List<string>();
        foreach (var property in typeof(KnowledgeText).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.PropertyType != typeof(string))
            {
                continue;
            }

            var czechProperty = typeof(CzechKnowledgeText).GetProperty(property.Name);
            if (czechProperty is null || czechProperty.DeclaringType != typeof(CzechKnowledgeText))
            {
                missing.Add(property.Name);
                continue;
            }

            var value = (string?)czechProperty.GetValue(CzechText.Instance.Knowledge);
            if (string.IsNullOrWhiteSpace(value))
            {
                missing.Add(property.Name + " (empty)");
            }
        }

        Assert.True(
            missing.Count == 0,
            $"CzechKnowledgeText is missing: {string.Join(", ", missing)}");
    }

    [Fact]
    public void KnowledgeCatalog_FormatsWithTheInvariantShapeTheTestsAndScreenshotsExpect()
    {
        var en = EnglishText.Instance.Knowledge;
        var cs = CzechText.Instance.Knowledge;
        var culture = CultureInfo.GetCultureInfo("cs");

        Assert.Equal("Results: 3", string.Format(CultureInfo.InvariantCulture, en.ResultsCount, 3));
        Assert.Equal("Výsledky: 3", string.Format(culture, cs.ResultsCount, 3));
        Assert.Equal("Page 2 of 4", string.Format(CultureInfo.InvariantCulture, en.PageOf, 2, 4));
        Assert.Equal("Strana 2 z 4", string.Format(culture, cs.PageOf, 2, 4));
        Assert.Equal("Approved: 7", string.Format(CultureInfo.InvariantCulture, en.SettingsRoleCount, 7));
        Assert.Equal("Schváleno: 7", string.Format(culture, cs.SettingsRoleCount, 7));
    }
}
