using System.Globalization;
using System.Runtime.CompilerServices;

namespace AgentAtrium.Tests;

/// <summary>
/// Pins the test process to English so a developer machine or CI image with a Czech (or any
/// other) UI language renders the same deterministic copy in every assertion. Tests that verify
/// the localization stack switch culture explicitly and restore it.
/// </summary>
internal static class TestCulture
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        var english = CultureInfo.GetCultureInfo("en");
        CultureInfo.DefaultThreadCurrentCulture = english;
        CultureInfo.DefaultThreadCurrentUICulture = english;
        CultureInfo.CurrentCulture = english;
        CultureInfo.CurrentUICulture = english;
    }
}
