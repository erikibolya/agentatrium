using AgentAtrium.Core.Delegation;

namespace AgentAtrium.Tests.Delegation;

/// <summary>The orchestrator plan is the only input that creates work; it must never be guessed.</summary>
public sealed class TaskDelegationParserTests
{
    private static readonly Guid ProgrammerId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid QaId = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Dictionary<string, Guid> Roles = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Programmer"] = ProgrammerId,
        ["QA"] = QaId
    };

    [Fact]
    public void Parse_AcceptsAFencedPlanAndResolvesRolesCaseInsensitively()
    {
        const string output = """
            Here is the split.
            ```json
            {"summary":"One implementation and one QA pass.","tasks":[{"role":"programmer","title":"Implement the endpoint","description":"Add /healthz.","acceptanceCriteria":"It returns 200.","priority":1,"maxAttempts":4},{"role":"QA","title":"Test the endpoint","description":"Add an integration test.","acceptanceCriteria":"The test fails before the fix and passes after.","priority":2,"maxAttempts":3}]}
            ```
            """;

        var result = TaskDelegationParser.Parse(output, Roles);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("One implementation and one QA pass.", result.Plan!.Summary);
        Assert.Equal(2, result.Plan.Tasks.Count);
        Assert.Equal(ProgrammerId, result.Plan.Tasks[0].RoleId);
        Assert.Equal("Programmer", result.Plan.Tasks[0].RoleName);
        Assert.Equal(1, result.Plan.Tasks[0].Priority);
        Assert.Equal(4, result.Plan.Tasks[0].MaxAttempts);
        Assert.Equal("Test the endpoint", result.Plan.Tasks[1].Title);
    }

    [Fact]
    public void Parse_AcceptsABareObjectWithoutProse()
    {
        const string output = """
            {"tasks":[{"role":"Programmer","title":"One task","description":"Do it.","acceptanceCriteria":"Done."}]}
            """;

        var result = TaskDelegationParser.Parse(output, Roles);

        Assert.True(result.Succeeded, result.Error);
        var task = Assert.Single(result.Plan!.Tasks);
        Assert.Equal(2, task.Priority);
        Assert.Equal(3, task.MaxAttempts);
        Assert.Equal(string.Empty, result.Plan.Summary);
    }

    [Fact]
    public void Parse_AcceptsAlreadyDoneWithoutCreatingTasks()
    {
        const string output = """
            {"disposition":"already_done","summary":"The feature is already implemented.","evidence":"src/AgentAtrium.Web/Program.cs; test ProgramTests.Health; commit abc123","tasks":[]}
            """;

        var result = TaskDelegationParser.Parse(output, Roles);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(DelegationDisposition.AlreadyDone, result.Plan!.Disposition);
        Assert.Empty(result.Plan.Tasks);
        Assert.Contains("Program.cs", result.Plan.Evidence);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("blocked")]
    public void Parse_AcceptsNonWorkDispositionsWithoutTasks(string disposition)
    {
        var output = $$"""
            {"disposition":"{{disposition}}","summary":"No new work.","evidence":"existing task and test","tasks":[]}
            """;

        var result = TaskDelegationParser.Parse(output, Roles);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(disposition, result.Plan!.Disposition.ToString().ToLowerInvariant());
        Assert.Empty(result.Plan.Tasks);
    }

    [Fact]
    public void Parse_RejectsNonWorkDispositionThatCreatesTasks()
    {
        const string output = """
            {"disposition":"already_done","summary":"Already done.","evidence":"src/Foo.cs","tasks":[{"role":"Programmer","title":"Do it again","description":"x","acceptanceCriteria":"x"}]}
            """;

        var result = TaskDelegationParser.Parse(output, Roles);

        Assert.False(result.Succeeded);
        Assert.Contains("must not create tasks", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_RequiresEvidenceForNonWorkDisposition()
    {
        const string output = """
            {"disposition":"already_done","summary":"Already done.","tasks":[]}
            """;

        var result = TaskDelegationParser.Parse(output, Roles);

        Assert.False(result.Succeeded);
        Assert.Contains("evidence", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_RejectsAnUnknownDisposition()
    {
        const string output = """
            {"disposition":"maybe","summary":"x","tasks":[]}
            """;

        var result = TaskDelegationParser.Parse(output, Roles);

        Assert.False(result.Succeeded);
        Assert.Contains("Unknown disposition", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("no json here", "did not return")]
    [InlineData("```json\n{\"tasks\":[]}\n```", "between 1 and")]
    [InlineData("```json\n{\"tasks\":[{\"role\":\"Unknown\",\"title\":\"x\",\"description\":\"x\",\"acceptanceCriteria\":\"x\"}]}\n```", "not available")]
    [InlineData("```json\n{\"tasks\":[{\"role\":\"Programmer\",\"title\":\"\",\"description\":\"x\",\"acceptanceCriteria\":\"x\"}]}\n```", "title")]
    [InlineData("```json\n{\"tasks\":[{\"role\":\"Programmer\",\"title\":\"x\",\"description\":\"x\",\"acceptanceCriteria\":\"x\",\"priority\":9}]}\n```", "priority")]
    public void Parse_RejectsMalformedPlans(string output, string expected)
    {
        var result = TaskDelegationParser.Parse(output, Roles);

        Assert.False(result.Succeeded);
        Assert.Contains(expected, result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_TruncatesOverlongAcceptanceInsteadOfBlockingThePlan()
    {
        var longAcceptance = new string('a', 5000);
        var output = """
            {"tasks":[{"role":"Programmer","title":"Work","description":"Do it.","acceptanceCriteria":"__ACCEPTANCE__"}]}
            """.Replace("__ACCEPTANCE__", longAcceptance);

        var result = TaskDelegationParser.Parse(output, Roles);

        Assert.True(result.Succeeded, result.Error);
        var task = Assert.Single(result.Plan!.Tasks);
        Assert.Equal(TaskDelegationParser.MaxAcceptanceLength, task.AcceptanceCriteria.Length);
    }

    [Fact]
    public void Parse_RejectsDuplicateTitles()
    {
        const string output = """
            {"tasks":[
              {"role":"Programmer","title":"Same","description":"a","acceptanceCriteria":"a"},
              {"role":"QA","title":"same","description":"b","acceptanceCriteria":"b"}
            ]}
            """;

        var result = TaskDelegationParser.Parse(output, Roles);

        Assert.False(result.Succeeded);
        Assert.Contains("more than once", result.Error, StringComparison.OrdinalIgnoreCase);
    }
}
