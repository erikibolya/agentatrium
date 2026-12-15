namespace AgentAtrium.Tests.Design;

/// <summary>
/// Process-isolation renders from the test suite share the repository renderer project and run
/// <c>dotnet run --project</c> through its source build tree. Keep those classes serialized so
/// two concurrent test classes cannot lock the renderer project's output files.
/// </summary>
[CollectionDefinition(Name)]
public sealed class DesignRendererProcessCollection
{
    public const string Name = "design-renderer-process";
}
