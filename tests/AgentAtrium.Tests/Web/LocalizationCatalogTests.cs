using System.Globalization;
using System.Reflection;
using AgentAtrium.Core.Localization;
using AgentAtrium.Web.Localization;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The EN/CS catalog contract. The Czech catalog derives from the English one and must override
/// every string; a missing translation therefore fails here instead of silently leaking English.
/// </summary>
public sealed class LocalizationCatalogTests
{
    public static TheoryData<PropertyInfo> Groups()
    {
        var data = new TheoryData<PropertyInfo>();
        foreach (var property in typeof(EnglishText).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.PropertyType != typeof(string))
            {
                data.Add(property);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Groups))]
    public void CzechCatalog_OverridesEveryEnglishKey(PropertyInfo groupProperty)
    {
        var english = new EnglishText();
        var czech = new CzechText();
        var englishGroup = groupProperty.GetValue(english)!;
        var czechGroup = groupProperty.GetValue(czech)!;

        Assert.IsAssignableFrom(groupProperty.PropertyType, czechGroup);
        Assert.NotEqual(groupProperty.PropertyType, czechGroup.GetType());

        var missing = new List<string>();
        foreach (var property in groupProperty.PropertyType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.PropertyType != typeof(string))
            {
                continue;
            }

            var czechProperty = czechGroup.GetType().GetProperty(property.Name);
            if (czechProperty is null || czechProperty.DeclaringType == groupProperty.PropertyType)
            {
                missing.Add(property.Name);
                continue;
            }

            var value = (string?)czechProperty.GetValue(czechGroup);
            if (string.IsNullOrWhiteSpace(value))
            {
                missing.Add(property.Name + " (empty)");
            }
        }

        Assert.True(
            missing.Count == 0,
            $"Czech group {groupProperty.Name} is missing: {string.Join(", ", missing)}");
    }

    [Fact]
    public void Catalogs_ExposeTheSameKeys()
    {
        var english = new EnglishText();
        var czech = new CzechText();
        var englishKeys = KeysOf(english);
        var czechKeys = KeysOf(czech);

        Assert.Equal(englishKeys, czechKeys);
        Assert.True(englishKeys.Count > 200, $"The catalog only has {englishKeys.Count} keys.");
    }

    [Fact]
    public void Catalog_ResolvesByCultureWithEnglishFallback()
    {
        Assert.Same(CzechText.Instance, AtriumText.For(new CultureInfo("cs")));
        Assert.Same(EnglishText.Instance, AtriumText.For(new CultureInfo("en")));
        Assert.Same(EnglishText.Instance, AtriumText.For(new CultureInfo("cs-CZ")));
        Assert.Same(EnglishText.Instance, AtriumText.For(new CultureInfo("de-DE")));
        Assert.Same(EnglishText.Instance, AtriumText.For(null));
    }

    [Fact]
    public void CzechCatalog_TranslatesTheVisibleChrome()
    {
        var czech = CzechText.Instance;

        Assert.Equal("Nástěnka", czech.Nav.Board);
        Assert.Equal("Kancelář", czech.Nav.Office);
        Assert.Equal("Běhy", czech.Nav.Runs);
        Assert.Equal("Znalosti", czech.Nav.Knowledge);
        Assert.Equal("Směrnice znalostí", czech.Knowledge.Heading);
        Assert.Equal("Nastavení", czech.Nav.Settings);
        Assert.Equal("Jazyk", czech.Nav.Language);
        Assert.Contains("Vyžaduje pozornost", czech.Task.NeedsAttention);
        Assert.Equal("Programátor", czech.Roles.Display("Programmer"));
        Assert.Equal("Recenzent", czech.Roles.Display("Reviewer"));
        Assert.Equal("Orchestrátor", czech.Roles.Display("Orchestrator"));

        var english = EnglishText.Instance;
        Assert.Equal("Queued", english.Board.QueuedTab);
        Assert.Equal("In progress", english.Board.ProgressTab);
        Assert.Equal("Failed", english.Board.FailedTab);
        Assert.Equal("Done", english.Board.DoneTab);
        Assert.Equal("Ve frontě", czech.Board.QueuedTab);
        Assert.Equal("V průběhu", czech.Board.ProgressTab);
        Assert.Equal("Selhané", czech.Board.FailedTab);
        Assert.Equal("Hotové", czech.Board.DoneTab);
        Assert.Equal("Review first · then running", english.Board.ProgressHint);
        Assert.Equal("Nejprve revize · potom běžící", czech.Board.ProgressHint);
        Assert.Equal("Blocked work · retry or resolve", english.Board.FailedHint);
        Assert.Equal("Zablokovaná práce · zkusit znovu nebo vyřešit", czech.Board.FailedHint);
        Assert.Equal("Nothing is stuck right now.", english.Board.EmptyFailed);
        Assert.Equal("Nic se nezaseklo.", czech.Board.EmptyFailed);

        // Every search string that enumerates the open-work pool names failed work too.
        Assert.Contains("failed", english.Board.SearchTitle, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("failed", english.Search.Title, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("failed", english.Search.Placeholder, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("failed", english.Search.SuggestionsAria, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("failed", english.Search.EmptyHint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("failed", english.Search.NoResults, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("failed", english.Search.NoResultsQuery, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("selhan", czech.Board.SearchTitle, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("selhan", czech.Search.Title, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("selhan", czech.Search.Placeholder, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("selhan", czech.Search.SuggestionsAria, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("selhan", czech.Search.EmptyHint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("selhan", czech.Search.NoResults, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("selhan", czech.Search.NoResultsQuery, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TaskAttemptLabels_HaveEnglishAndCzechCopy()
    {
        var english = EnglishText.Instance;
        var czech = CzechText.Instance;

        Assert.Equal("Agent attempt 2/5", string.Format(english.Task.AgentAttemptLabel, 2, 5));
        Assert.Equal("3 infra retries", string.Format(english.Task.InfraRetriesLabel, 3));
        Assert.Equal("15 total runs", string.Format(english.Task.TotalRunsLabel, 15));
        Assert.Equal("run #15", string.Format(english.Task.RunNumber, 15));
        Assert.Equal("Run #", english.Board.AttemptHash);

        Assert.Equal("Pokus agenta 2/5", string.Format(czech.Task.AgentAttemptLabel, 2, 5));
        Assert.Equal("3 pokusů infrastruktury", string.Format(czech.Task.InfraRetriesLabel, 3));
        Assert.Equal("15 běhů celkem", string.Format(czech.Task.TotalRunsLabel, 15));
        Assert.Equal("běh #15", string.Format(czech.Task.RunNumber, 15));
        Assert.Equal("Běh #", czech.Board.AttemptHash);
    }

    [Fact]
    public void RoleIdentifiers_StayEnglishWhileDisplayNamesTranslate()
    {
        // Stored role names are English identifiers; only display helpers translate.
        Assert.Equal("Programmer", EnglishText.Instance.Roles.Display("Programmer"));
        Assert.Equal("Programátor", CzechText.Instance.Roles.Display("Programmer"));
        Assert.Equal("Unknown role", CzechText.Instance.Roles.Display("Unknown role"));
        Assert.Equal("QA", CzechText.Instance.Roles.Display("QA"));
    }

    [Fact]
    public void TeamCatalog_HasEnglishAndCzechForEveryTeamString()
    {
        var english = EnglishText.Instance.Team;
        var czech = CzechText.Instance.Team;

        Assert.Equal("Teams", english.Title);
        Assert.Equal("Týmy", czech.Title);
        Assert.Equal("New team", english.New);
        Assert.Equal("Nový tým", czech.New);
        Assert.Equal("Team name", english.Name);
        Assert.Equal("Název týmu", czech.Name);
        Assert.Equal("Default", english.DefaultBadge);
        Assert.Equal("Výchozí", czech.DefaultBadge);
        Assert.Equal("Archived", english.ArchivedBadge);
        Assert.Equal("Archivováno", czech.ArchivedBadge);
        Assert.Equal("Team role", english.ScopeTeam);
        Assert.Equal("Role týmu", czech.ScopeTeam);
        Assert.Equal("Shared role", english.ScopeShared);
        Assert.Equal("Sdílená role", czech.ScopeShared);
        Assert.Equal("Team", english.AgentTeam);
        Assert.Equal("Tým", czech.AgentTeam);

        // The count methods own the whole phrase, including the English and Czech plural forms.
        Assert.Equal("1 agent", english.AgentCount(1));
        Assert.Equal("0 agents", english.AgentCount(0));
        Assert.Equal("2 agents", english.AgentCount(2));
        Assert.Equal("1 agent", czech.AgentCount(1));
        Assert.Equal("2 agenti", czech.AgentCount(2));
        Assert.Equal("5 agentů", czech.AgentCount(5));

        Assert.Equal("1 role", english.RoleCount(1));
        Assert.Equal("0 roles", english.RoleCount(0));
        Assert.Equal("2 role", czech.RoleCount(2));
        Assert.Equal("5 rolí", czech.RoleCount(5));

        Assert.Equal("1 active task", english.TaskCount(1));
        Assert.Equal("0 active tasks", english.TaskCount(0));
        Assert.Equal("2 aktivní úkoly", czech.TaskCount(2));
        Assert.Equal("5 aktivních úkolů", czech.TaskCount(5));

        Assert.Equal("0 busy / 1 agent", english.Capacity(0, 1));
        Assert.Equal("2 busy / 3 agents", english.Capacity(2, 3));
        Assert.Equal("0 zaneprázdněno / 1 agent", czech.Capacity(0, 1));
        Assert.Equal("2 zaneprázdněno / 3 agenti", czech.Capacity(2, 3));
        Assert.Equal("2 zaneprázdněno / 5 agentů", czech.Capacity(2, 5));

        Assert.Equal("1 retained temporary agent", english.RetainedAgents(1));
        Assert.Equal("0 retained temporary agents", english.RetainedAgents(0));
        Assert.Equal("2 pozdržení dočasní agenti", czech.RetainedAgents(2));
        Assert.Equal("5 pozdržených dočasných agentů", czech.RetainedAgents(5));

        // The board and office group labels are localized too.
        Assert.Equal("Teams", english.Title);
        Assert.Equal("Teams", EnglishText.Instance.ProjectPanel.Teams);
        Assert.Equal("Týmy", CzechText.Instance.ProjectPanel.Teams);
        Assert.Equal("No agents in this team.", EnglishText.Instance.ProjectPanel.TeamNoAgents);
        Assert.Equal("V tomto týmu nejsou žádní agenti.", CzechText.Instance.ProjectPanel.TeamNoAgents);
        Assert.Equal("1 busy / 2 agents", EnglishText.Instance.Office.TeamCount(1, 2));
        Assert.Equal("1 zaneprázdněno / 2 agenti", CzechText.Instance.Office.TeamCount(1, 2));

        // Every team error carries its own English and Czech copy.
        Assert.Equal("A team with this name already exists in this project.", EnglishText.Instance.Errors.TeamNameTaken);
        Assert.Equal("Tým s tímto názvem už v projektu existuje.", CzechText.Instance.Errors.TeamNameTaken);
        Assert.NotEqual(EnglishText.Instance.Errors.TeamInUse, CzechText.Instance.Errors.TeamInUse);
        Assert.NotEqual(EnglishText.Instance.Errors.RoleNameTaken, CzechText.Instance.Errors.RoleNameTaken);
        Assert.Equal("Team created.", EnglishText.Instance.Messages.TeamCreated);
        Assert.Equal("Tým byl vytvořen.", CzechText.Instance.Messages.TeamCreated);
    }

    [Fact]
    public void TaskDeleteCatalog_HasEnglishAndCzechCopy()
    {
        var english = EnglishText.Instance.Task;
        var czech = CzechText.Instance.Task;

        Assert.Equal("Delete", english.Delete);
        Assert.Equal("Smazat", czech.Delete);
        Assert.Equal("Delete task {0} permanently", english.DeleteAria);
        Assert.Equal("Trvale smazat úkol {0}", czech.DeleteAria);
        Assert.Equal("Delete \"{0}\" permanently?", english.DeleteTitle);
        Assert.Equal("Trvale smazat \"{0}\"?", czech.DeleteTitle);
        Assert.Equal("Type the exact task title to confirm", english.DeleteNameLabel);
        Assert.Equal("Napište přesný název úkolu pro potvrzení", czech.DeleteNameLabel);
        Assert.Equal("The task title does not match. Nothing was deleted.", english.DeleteNameMismatch);
        Assert.Equal("Název úkolu nesouhlasí. Nic se nesmazalo.", czech.DeleteNameMismatch);
        Assert.Equal("Delete task permanently", english.DeleteConfirm);
        Assert.Equal("Trvale smazat úkol", czech.DeleteConfirm);
        Assert.Equal("The task could not be deleted.", english.DeleteError);
        Assert.Equal("Úkol se nepodařilo smazat.", czech.DeleteError);
        Assert.Equal("Task \"{0}\" was permanently deleted.", english.Deleted);
        Assert.Equal("Úkol \"{0}\" byl trvale smazán.", czech.Deleted);
        Assert.Contains("history", english.DeleteWarning, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("atrium/<taskId>", english.DeleteWarning);
        Assert.Contains("historie", czech.DeleteWarning, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("atrium/<taskId>", czech.DeleteWarning);
        Assert.NotEqual(english.DeleteWarning, czech.DeleteWarning);
        Assert.NotEqual(english.DeleteBusy, czech.DeleteBusy);
        Assert.NotEqual(english.DeleteRequestFailed, czech.DeleteRequestFailed);
    }

    private static HashSet<string> KeysOf(AtriumText catalog)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var groupProperty in catalog.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (groupProperty.PropertyType == typeof(string))
            {
                keys.Add(groupProperty.Name);
                continue;
            }

            var group = groupProperty.GetValue(catalog)!;
            foreach (var property in groupProperty.PropertyType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (property.PropertyType == typeof(string))
                {
                    keys.Add(groupProperty.Name + "." + property.Name);
                }
            }
        }

        return keys;
    }
}
