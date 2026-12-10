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
