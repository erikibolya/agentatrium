using System.ComponentModel;
using System.Text.Json;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AgentAtrium.Web.Mcp;

/// <summary>
/// MCP resources. They mirror the same query services as the tools, so a client cannot use a
/// resource to reach a state the board does not have. The guarantee resource names the single
/// deliberate knowledge-proposal write exception.
/// </summary>
[McpServerResourceType]
public sealed class AtriumMcpResources(IProjectDirectory projects)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [McpServerResource(
        UriTemplate = "atrium://read-only",
        Name = "Read-only guarantee",
        MimeType = "application/json")]
    [Description("The Atrium MCP read-only guarantee, the one knowledge proposal write exception and the closed tool catalog.")]
    public static string ReadOnlyGuarantee() =>
        JsonSerializer.Serialize(
            new
            {
                readOnly = true,
                writer = "supervisor",
                mutations = new[] { "knowledge.propose" },
                mutationsNote = "The only write tool stores a Proposed knowledge entry. It can never activate, approve, reject or edit anything.",
                note = "This server exposes persisted Atrium state only. Apart from knowledge.propose it has no create, update, delete, approve, start, pause, resume, stop, retry, merge or loop-control tool.",
                tools = new[]
                {
                    "atrium_list_projects",
                    "atrium_get_project",
                    "atrium_list_tasks",
                    "atrium_get_task",
                    "atrium_get_board",
                    "atrium_get_queue",
                    "atrium_list_runs",
                    "atrium_get_run",
                    "atrium_list_run_events",
                    "atrium_list_agents",
                    "atrium_get_agent",
                    "atrium_get_loop",
                    "atrium_list_task_transitions",
                    "atrium_get_metrics",
                    "knowledge.list",
                    "knowledge.search",
                    "knowledge.get",
                    "knowledge.propose"
                }
            },
            JsonOptions);

    [McpServerResource(
        UriTemplate = "atrium://projects",
        Name = "Projects",
        MimeType = "application/json")]
    [Description("All active and archived projects, ordered oldest first.")]
    public async Task<TextResourceContents> GetProjects(CancellationToken cancellationToken = default)
    {
        var rows = await projects.ListAllAsync(includeArchived: true, cancellationToken);
        return new TextResourceContents
        {
            Uri = "atrium://projects",
            MimeType = "application/json",
            Text = JsonSerializer.Serialize(rows.Select(project => project.ToRead()), JsonOptions)
        };
    }

    [McpServerResource(
        UriTemplate = "atrium://projects/{projectId}",
        Name = "Project",
        MimeType = "application/json")]
    [Description("One project by GUID, including its archive state and review mode.")]
    public async Task<TextResourceContents> GetProject(
        string projectId,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(projectId, out var id))
        {
            throw new McpException($"'{projectId}' is not a valid project id.");
        }

        var project = await projects.GetBasicAsync(id, cancellationToken)
            ?? throw new McpException($"Project '{id}' was not found.");

        return new TextResourceContents
        {
            Uri = $"atrium://projects/{id}",
            MimeType = "application/json",
            Text = JsonSerializer.Serialize(project.ToRead(), JsonOptions)
        };
    }
}
