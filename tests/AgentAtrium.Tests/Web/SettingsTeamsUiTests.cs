#pragma warning disable BL0006 // The interaction harness uses the renderer test utility.
using System.Globalization;
using AgentAtrium.Core.Domain;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Localization;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// The rendered <c>/settings/{projectId}</c> Teams section drives the real
/// <see cref="TeamSettingsService"/> against PostgreSQL. Every write is asserted twice: through the
/// rendered cards and through the persisted rows, so an optimistic component state cannot pass.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class SettingsTeamsUiTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task RenderedSettings_CreateCustomTeamAndRole_MoveAgent_ArchiveTeam_AndPersistEveryRow()
    {
        var seed = await SeedAsync();
        var js = new FakeJSRuntime();
        await using var provider = CreateProvider(js);
        await using var renderer = new ComponentTestRenderer(provider);

        var page = await renderer.RenderAsync<ProjectSettings>(Parameters(seed.Project.Id));
        await BoundedWait.UntilAsync(() => page.Component.TeamsLoaded, "the teams read");
        await page.Component.RefreshUiAsync();

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"settings-teams\"", html);
        Assert.Contains("data-testid=\"team-list\"", html);
        Assert.Contains("data-testid=\"team-card\"", html);
        Assert.Contains("data-testid=\"team-name\"", html);
        Assert.Contains(Team.DefaultName, html);
        Assert.Contains("1 agent", html);

        // Create a custom team through the real dialog handler.
        await page.Component.OpenTeamCreateAsync();
        await page.Component.RefreshUiAsync();
        page.Component.TeamDraft.Name = "Marketing";
        page.Component.TeamDraft.Color = "#f472b6";
        page.Component.TeamDraft.Description = "Demand generation";
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId,
            "data-testid",
            "team-save",
            "onclick",
            new MouseEventArgs()));

        await BoundedWait.UntilAsync(
            () => page.Component.Teams.Any(team => team.Name == "Marketing"),
            "the created team");

        Guid marketingId;
        await using (var db = Database.CreateDbContext())
        {
            var persisted = await db.Teams.AsNoTracking()
                .SingleAsync(team => team.Name == "Marketing" && team.ProjectId == seed.Project.Id);
            marketingId = persisted.Id;
            Assert.Equal("#f472b6", persisted.Color);
            Assert.Equal("Demand generation", persisted.Description);
            Assert.False(persisted.IsDefault);
        }

        // A brand new service instance reads the same persisted team, so the assertion does not
        // depend on the page's in-memory card state.
        var freshTeams = await new TeamSettingsService(Database.CreateFactory(), TimeProvider.System)
            .GetTeamsAsync(seed.Project.Id);
        Assert.True(freshTeams.Succeeded, freshTeams.Error);
        var freshMarketing = Assert.Single(freshTeams.Teams!, team => team.Id == marketingId);
        Assert.Equal("Marketing", freshMarketing.Name);
        Assert.Equal("#f472b6", freshMarketing.Color);
        Assert.Equal("Demand generation", freshMarketing.Description);
        Assert.False(freshMarketing.IsDefault);

        await page.Component.RefreshUiAsync();
        html = renderer.GetHtml(page.ComponentId);
        Assert.Equal(2, CountOccurrences(html, "data-testid=\"team-card\""));
        Assert.Contains("data-team-id=\"" + marketingId + "\"", html);
        Assert.Contains("Marketing", html);
        Assert.Contains("data-testid=\"team-message\"", html);
        Assert.Contains(UiText.Messages.TeamCreated, html);

        // Open the per-team role editor from the rendered team card and create a team role.
        page.Component.OpenTeamRoleEditor(marketingId, null);
        await page.Component.RefreshUiAsync();
        page.Component.NewRoleDraft.Name = "Copywriter";
        page.Component.NewRoleDraft.AgentName = "copywriter";
        page.Component.NewRoleDraft.Model = "openai/gpt-5";
        page.Component.NewRoleDraft.SystemPrompt = "Write product copy.";
        page.Component.NewRoleDraft.PermissionsJson = "{\"edit\":\"deny\"}";
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId,
            "data-testid",
            "role-save",
            "onclick",
            new MouseEventArgs()));

        Guid roleId;
        await using (var db = Database.CreateDbContext())
        {
            var role = await db.Roles.AsNoTracking()
                .SingleAsync(row => row.Name == "Copywriter");
            roleId = role.Id;
            Assert.Equal(marketingId, role.TeamId);
            Assert.Equal("copywriter", role.AgentName);
            Assert.Equal("openai/gpt-5", role.Model);
            Assert.Equal("Write product copy.", role.SystemPrompt);
        }

        // A fresh service read exposes the new team-scoped role under its team and counts it on
        // the persisted team row before the rendered card is asserted.
        var freshRoleOptions = await new TeamSettingsService(Database.CreateFactory(), TimeProvider.System)
            .GetRoleOptionsAsync(seed.Project.Id, marketingId);
        Assert.True(freshRoleOptions.Succeeded, freshRoleOptions.Error);
        Assert.Contains(
            freshRoleOptions.Roles!,
            option => option.Id == roleId
                && option.TeamId == marketingId
                && option.Name == "Copywriter"
                && option.AgentName == "copywriter");
        Assert.Equal(1, Assert.Single(freshRoleOptions.Teams!, team => team.Id == marketingId).RoleCount);

        await BoundedWait.UntilAsync(
            () => page.Component.Teams.Any(team => team.Id == marketingId && team.RoleCount == 1),
            "the created team role");
        await page.Component.RefreshUiAsync();
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"team-role\"", html);
        Assert.Contains("data-role-id=\"" + roleId + "\"", html);
        Assert.Contains("data-scope=\"team\"", html);
        Assert.Contains("Copywriter", html);
        Assert.Contains(UiText.Team.ScopeTeam, html);

        // Move the seeded agent into the new team through the rendered row handler.
        page.Component.SetMoveTargetForTest(seed.Agent.Id, marketingId);
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId,
            "data-move-agent-id",
            seed.Agent.Id.ToString(),
            "onclick",
            new MouseEventArgs()));

        await BoundedWait.UntilAsync(
            () => page.Component.Teams.Any(team => team.Id == marketingId && team.AgentCount == 1),
            "the moved agent");
        await using (var db = Database.CreateDbContext())
        {
            var persistedAgent = await db.Agents.AsNoTracking().SingleAsync(agent => agent.Id == seed.Agent.Id);
            Assert.Equal(marketingId, persistedAgent.TeamId);
            Assert.Equal(seed.DeveloperRole.Id, persistedAgent.RoleId);
        }

        await page.Component.RefreshUiAsync();
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains(string.Format(CultureInfo.CurrentCulture, UiText.Messages.AgentMoved, "Marketing"), html);
        Assert.Contains("data-testid=\"team-agent\"", html);

        // Archive the (non-default) team; the row keeps its history and shows the archived badge.
        var marketing = page.Component.Teams.Single(team => team.Id == marketingId);
        await page.Component.ArchiveTeamAsync(marketing);
        await BoundedWait.UntilAsync(
            () => page.Component.Teams.Any(team => team.Id == marketingId && team.Archived),
            "the archived team");

        await using (var db = Database.CreateDbContext())
        {
            var archived = await db.Teams.AsNoTracking().SingleAsync(team => team.Id == marketingId);
            Assert.NotNull(archived.ArchivedAt);
        }

        await page.Component.RefreshUiAsync();
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-archived=\"true\"", html);
        Assert.Contains("data-testid=\"team-archived-badge\"", html);
        Assert.Contains("data-testid=\"team-restore\"", html);
        Assert.Contains(UiText.Messages.TeamArchived, html);
    }

    [Fact]
    public async Task RenderedSettings_DuplicateTeamNameKeepsTheDialogOpenWithATypedError()
    {
        var seed = await SeedAsync();
        await using var provider = CreateProvider(new FakeJSRuntime());
        await using var renderer = new ComponentTestRenderer(provider);

        var page = await renderer.RenderAsync<ProjectSettings>(Parameters(seed.Project.Id));
        await BoundedWait.UntilAsync(() => page.Component.TeamsLoaded, "the teams read");
        await page.Component.RefreshUiAsync();

        await page.Component.OpenTeamCreateAsync();
        await page.Component.RefreshUiAsync();
        page.Component.TeamDraft.Name = Team.DefaultName;
        page.Component.TeamDraft.Color = Team.DefaultColor;
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId,
            "data-testid",
            "team-save",
            "onclick",
            new MouseEventArgs()));
        await page.Component.RefreshUiAsync();

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"team-dialog\"", html);
        Assert.Contains("data-testid=\"team-dialog-error\"", html);
        Assert.Contains("data-reason=\"" + TeamErrorCodes.TeamNameTaken + "\"", html);
        Assert.Contains(UiText.Errors.TeamNameTaken, html);

        await using var db = Database.CreateDbContext();
        Assert.Equal(1, await db.Teams.CountAsync(team => team.ProjectId == seed.Project.Id));
    }

    [Fact]
    public async Task RenderedSettings_InCzech_RendersEveryTeamLabelFromTheCatalog()
    {
        var seed = await SeedAsync();
        var previousCulture = CultureInfo.CurrentCulture;
        var previousUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("cs");
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("cs");

            await using var provider = CreateProvider(new FakeJSRuntime());
            await using var renderer = new ComponentTestRenderer(provider);

            var page = await renderer.RenderAsync<ProjectSettings>(Parameters(seed.Project.Id));
            await BoundedWait.UntilAsync(() => page.Component.TeamsLoaded, "the teams read");
            await page.Component.RefreshUiAsync();
            var html = renderer.GetHtml(page.ComponentId);

            Assert.Contains("Týmy", html);
            Assert.Contains("Nový tým", html);
            Assert.Contains("Role týmu", html);
            Assert.Contains("Sdílená knihovna", html);
            Assert.Contains("1 agent", html);
            Assert.DoesNotContain("New team", html);
            Assert.DoesNotContain("Shared library", html);
            Assert.DoesNotContain("Team roles", html);

            await page.Component.OpenTeamCreateAsync();
            await page.Component.RefreshUiAsync();
            page.Component.TeamDraft.Name = Team.DefaultName;
            await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
                page.ComponentId,
                "data-testid",
                "team-save",
                "onclick",
                new MouseEventArgs()));
            await page.Component.RefreshUiAsync();
            html = renderer.GetHtml(page.ComponentId);
            Assert.Contains("Tým s tímto názvem už v projektu existuje.", html);
            Assert.DoesNotContain("A team with this name already exists in this project.", html);
            Assert.DoesNotContain("Team name", html);
            Assert.DoesNotContain("No agents in this team.", html);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    [Fact]
    public async Task RenderedSettings_InEnglish_UsesTheEnglishCatalogForTeamChrome()
    {
        var seed = await SeedAsync();
        var previousCulture = CultureInfo.CurrentCulture;
        var previousUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");

            await using var provider = CreateProvider(new FakeJSRuntime());
            await using var renderer = new ComponentTestRenderer(provider);

            var page = await renderer.RenderAsync<ProjectSettings>(Parameters(seed.Project.Id));
            await BoundedWait.UntilAsync(() => page.Component.TeamsLoaded, "the teams read");
            await page.Component.RefreshUiAsync();
            var html = renderer.GetHtml(page.ComponentId);

            Assert.Contains(EnglishText.Instance.Team.Title, html);
            Assert.Contains(EnglishText.Instance.Team.New, html);
            Assert.Contains(EnglishText.Instance.Team.Roles, html);
            Assert.Contains(EnglishText.Instance.Team.SharedLibrary, html);
            Assert.Contains(EnglishText.Instance.Team.AgentCount(1), html);
            Assert.Contains(EnglishText.Instance.Team.RoleCount(0), html);
            Assert.Contains(EnglishText.Instance.Team.TaskCount(0), html);
            Assert.Contains(EnglishText.Instance.Team.DefaultBadge, html);
            Assert.Contains(EnglishText.Instance.Team.AgentsHeader, html);
            Assert.DoesNotContain("Týmy", html);
            Assert.DoesNotContain("Nový tým", html);
            Assert.DoesNotContain("Role týmu", html);
            Assert.DoesNotContain("Sdílená knihovna", html);

            await page.Component.OpenTeamCreateAsync();
            await page.Component.RefreshUiAsync();
            page.Component.TeamDraft.Name = Team.DefaultName;
            await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
                page.ComponentId,
                "data-testid",
                "team-save",
                "onclick",
                new MouseEventArgs()));
            await page.Component.RefreshUiAsync();
            html = renderer.GetHtml(page.ComponentId);
            Assert.Contains(EnglishText.Instance.Errors.TeamNameTaken, html);
            Assert.DoesNotContain("Tým s tímto názvem už v projektu existuje.", html);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    [Fact]
    public async Task RenderedSettings_RoleReadDrivesTypedLoadingAndErrorHooks()
    {
        var seed = await SeedAsync();
        var access = new GatedProjectAccess();
        await using var provider = CreateProvider(new FakeJSRuntime(), access);
        await using var renderer = new ComponentTestRenderer(provider);

        var page = await renderer.RenderAsync<ProjectSettings>(Parameters(seed.Project.Id));
        await BoundedWait.UntilAsync(
            () => page.Component.TeamsLoaded && page.Component.RolesLoaded,
            "the initial team and role reads");
        await page.Component.RefreshUiAsync();

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"team-roles-empty\"", html);
        Assert.DoesNotContain("data-testid=\"team-roles-loading\"", html);
        Assert.DoesNotContain("data-testid=\"team-roles-error\"", html);
        Assert.DoesNotContain("data-testid=\"settings-roles-error\"", html);

        // Hold the next team/role read and render while the role list is still loading.
        access.HoldReads = true;
        var reload = page.Component.LoadTeamsAsync();
        await access.GateEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await page.Component.RefreshUiAsync();
        html = renderer.GetHtml(page.ComponentId);
        Assert.False(page.Component.RolesLoaded);
        Assert.Contains("data-testid=\"team-roles-loading\"", html);
        Assert.Contains(UiText.Team.RolesLoading, html);

        access.HoldReads = false;
        access.Gate.TrySetResult();
        await reload;
        await page.Component.RefreshUiAsync();
        html = renderer.GetHtml(page.ComponentId);
        Assert.True(page.Component.RolesLoaded);
        Assert.DoesNotContain("data-testid=\"team-roles-loading\"", html);

        // A failed team/role read keeps the last good cards and switches the typed hooks on; it
        // must never surface as the generic page read failure.
        access.DenyReads = true;
        await page.Component.LoadTeamsAsync();
        await page.Component.RefreshUiAsync();
        html = renderer.GetHtml(page.ComponentId);

        Assert.True(page.Component.RolesLoaded);
        Assert.Equal(TeamErrorCodes.ProjectGone, page.Component.RolesErrorCode);
        Assert.Contains("data-testid=\"team-list-error\"", html);
        Assert.Contains("data-testid=\"team-card\"", html);
        Assert.Contains("data-testid=\"team-roles-error\" role=\"alert\" data-reason=\"ProjectGone\"", html);
        Assert.Contains("data-testid=\"settings-roles-error\" role=\"alert\" data-reason=\"ProjectGone\"", html);
        Assert.Contains("data-reason=\"ProjectGone\"", html);
        Assert.Contains("role=\"alert\"", html);
        Assert.DoesNotContain("data-testid=\"settings-error\"", html);
    }

    [Fact]
    public async Task RenderedSettings_TeamCreateAndAgentMoveKeepEveryDirtyDraft()
    {
        var seed = await SeedAsync();
        await using var provider = CreateProvider(new FakeJSRuntime());
        await using var renderer = new ComponentTestRenderer(provider);

        var page = await renderer.RenderAsync<ProjectSettings>(Parameters(seed.Project.Id));
        await BoundedWait.UntilAsync(
            () => page.Component.TeamsLoaded && page.Component.RolesLoaded,
            "the initial team and role reads");
        await page.Component.RefreshUiAsync();

        SetDirtyDrafts(page, seed);
        await page.Component.RefreshUiAsync();

        await page.Component.OpenTeamCreateAsync();
        await page.Component.RefreshUiAsync();
        page.Component.TeamDraft.Name = "Marketing";
        page.Component.TeamDraft.Color = "#f472b6";
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId,
            "data-testid",
            "team-save",
            "onclick",
            new MouseEventArgs()));

        await BoundedWait.UntilAsync(
            () => page.Component.Teams.Any(team => team.Name == "Marketing"),
            "the created team");
        await page.Component.RefreshUiAsync();

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Equal(2, CountOccurrences(html, "data-testid=\"team-card\""));
        Assert.Contains("Marketing", html);
        var marketing = page.Component.Teams.Single(team => team.Name == "Marketing");
        var marketingCard = TeamCardHtml(html, marketing.Id);
        Assert.Contains(UiText.Team.AgentCount(0), marketingCard);
        Assert.Contains(UiText.Team.RoleCount(0), marketingCard);
        AssertDirtyDrafts(html);

        page.Component.SetMoveTargetForTest(seed.Agent.Id, marketing.Id);
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId,
            "data-move-agent-id",
            seed.Agent.Id.ToString(),
            "onclick",
            new MouseEventArgs()));

        await BoundedWait.UntilAsync(
            () => page.Component.Teams.Any(team => team.Id == marketing.Id && team.AgentCount == 1),
            "the moved agent");
        await page.Component.RefreshUiAsync();

        html = renderer.GetHtml(page.ComponentId);
        Assert.Equal(2, CountOccurrences(html, "data-testid=\"team-card\""));
        Assert.Contains("data-agent-id=\"" + seed.Agent.Id + "\"", html);
        Assert.Contains("data-team-id=\"" + marketing.Id + "\"", html);
        Assert.Contains(UiText.Team.AgentCount(0), TeamCardHtml(html, seed.DefaultTeam.Id));
        Assert.Contains(UiText.Team.AgentCount(1), TeamCardHtml(html, marketing.Id));
        AssertDirtyDrafts(html);
    }

    [Fact]
    public async Task RenderedSettings_TeamRoleAndLifecycleWritesKeepEveryDirtyDraft()
    {
        var seed = await SeedAsync();
        await using var provider = CreateProvider(new FakeJSRuntime());
        await using var renderer = new ComponentTestRenderer(provider);

        var page = await renderer.RenderAsync<ProjectSettings>(Parameters(seed.Project.Id));
        await BoundedWait.UntilAsync(
            () => page.Component.TeamsLoaded && page.Component.RolesLoaded,
            "the initial team and role reads");
        await page.Component.RefreshUiAsync();

        SetDirtyDrafts(page, seed);
        await page.Component.RefreshUiAsync();

        // Create the team through the real dialog handler.
        await page.Component.OpenTeamCreateAsync();
        await page.Component.RefreshUiAsync();
        page.Component.TeamDraft.Name = "Studio";
        page.Component.TeamDraft.Color = "#a3e635";
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId,
            "data-testid",
            "team-save",
            "onclick",
            new MouseEventArgs()));
        await BoundedWait.UntilAsync(
            () => page.Component.Teams.Any(team => team.Name == "Studio"),
            "the created team");

        var studio = page.Component.Teams.Single(team => team.Name == "Studio");

        // Rename the team through the edit dialog.
        await page.Component.OpenTeamEditAsync(studio);
        await page.Component.RefreshUiAsync();
        page.Component.TeamDraft.Name = "Studio Labs";
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId,
            "data-testid",
            "team-save",
            "onclick",
            new MouseEventArgs()));
        await BoundedWait.UntilAsync(
            () => page.Component.Teams.Any(team => team.Id == studio.Id && team.Name == "Studio Labs"),
            "the renamed team");
        await page.Component.RefreshUiAsync();
        AssertDirtyDrafts(renderer.GetHtml(page.ComponentId));

        // Create and then delete a team role.
        page.Component.OpenTeamRoleEditor(studio.Id, null);
        await page.Component.RefreshUiAsync();
        page.Component.NewRoleDraft.Name = "Writer";
        page.Component.NewRoleDraft.AgentName = "writer";
        page.Component.NewRoleDraft.Model = "openai/gpt-5";
        page.Component.NewRoleDraft.SystemPrompt = "Write the copy.";
        page.Component.NewRoleDraft.PermissionsJson = "{}";
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId,
            "data-testid",
            "role-save",
            "onclick",
            new MouseEventArgs()));
        await BoundedWait.UntilAsync(
            () => page.Component.Teams.Any(team => team.Id == studio.Id && team.RoleCount == 1),
            "the created team role");
        await page.Component.RefreshUiAsync();
        var html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-testid=\"team-role\"", html);
        AssertDirtyDrafts(html);

        Guid writerRoleId;
        await using (var db = Database.CreateDbContext())
        {
            writerRoleId = (await db.Roles.AsNoTracking()
                .SingleAsync(role => role.Name == "Writer" && role.TeamId == studio.Id)).Id;
        }

        page.Component.OpenTeamRoleEditor(studio.Id, writerRoleId);
        await page.Component.RefreshUiAsync();
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId,
            "data-testid",
            "role-delete",
            "onclick",
            new MouseEventArgs()));
        await BoundedWait.UntilAsync(
            () => page.Component.Teams.Any(team => team.Id == studio.Id && team.RoleCount == 0),
            "the deleted team role");
        await page.Component.RefreshUiAsync();
        html = renderer.GetHtml(page.ComponentId);
        Assert.DoesNotContain("data-role-id=\"" + writerRoleId + "\"", html);
        AssertDirtyDrafts(html);

        // Archive and restore the team.
        var current = page.Component.Teams.Single(team => team.Id == studio.Id);
        await page.Component.ArchiveTeamAsync(current);
        await BoundedWait.UntilAsync(
            () => page.Component.Teams.Any(team => team.Id == studio.Id && team.Archived),
            "the archived team");
        await page.Component.RefreshUiAsync();
        html = renderer.GetHtml(page.ComponentId);
        Assert.Contains("data-archived=\"true\"", html);
        AssertDirtyDrafts(html);

        current = page.Component.Teams.Single(team => team.Id == studio.Id);
        await page.Component.RestoreTeamAsync(current);
        await BoundedWait.UntilAsync(
            () => page.Component.Teams.Any(team => team.Id == studio.Id && !team.Archived),
            "the restored team");
        await page.Component.RefreshUiAsync();
        AssertDirtyDrafts(renderer.GetHtml(page.ComponentId));

        // Delete the empty team through the typed-name confirmation.
        await page.Component.OpenTeamDeleteAsync(current);
        await page.Component.RefreshUiAsync();
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId,
            "data-testid",
            "team-delete-name",
            "onchange",
            new ChangeEventArgs { Value = "Studio Labs" }));
        await page.Component.RefreshUiAsync();
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId,
            "data-testid",
            "team-delete-confirm",
            "onclick",
            new MouseEventArgs()));
        await BoundedWait.UntilAsync(
            () => page.Component.Teams.All(team => team.Id != studio.Id),
            "the deleted team");
        await page.Component.RefreshUiAsync();
        html = renderer.GetHtml(page.ComponentId);
        Assert.Equal(1, CountOccurrences(html, "data-testid=\"team-card\""));
        Assert.DoesNotContain("Studio Labs", html);
        AssertDirtyDrafts(html);
    }

    [Fact]
    public async Task RenderedSettings_HireKeepsEveryDirtyDraftAndRefreshesTeamCounts()
    {
        var seed = await SeedAsync();
        await using var provider = CreateProvider(new FakeJSRuntime());
        await using var renderer = new ComponentTestRenderer(provider);

        var page = await renderer.RenderAsync<ProjectSettings>(Parameters(seed.Project.Id));
        await BoundedWait.UntilAsync(
            () => page.Component.TeamsLoaded && page.Component.RolesLoaded,
            "the initial team and role reads");
        await page.Component.RefreshUiAsync();

        SetDirtyDrafts(page, seed);
        await page.Component.RefreshUiAsync();

        page.Component.NewAgentDraft.DisplayName = "Nova";
        page.Component.NewAgentDraft.Initials = "NV";
        page.Component.NewAgentDraft.RoleId = seed.DeveloperRole.Id;
        page.Component.NewAgentDraft.TeamId = seed.DefaultTeam.Id;
        page.Component.NewAgentDraft.DeskIndex = 1;
        await renderer.Dispatcher.InvokeAsync(() => renderer.DispatchEventAsync(
            page.ComponentId,
            "data-testid",
            "settings-add-agent-form",
            "onsubmit",
            EventArgs.Empty));

        await BoundedWait.UntilAsync(
            () => page.Component.Teams.Any(team => team.Id == seed.DefaultTeam.Id && team.AgentCount == 2),
            "the hired agent on the default team card");
        await page.Component.RefreshUiAsync();

        var html = renderer.GetHtml(page.ComponentId);
        Assert.Equal(2, CountOccurrences(html, "data-testid=\"team-agent\""));
        var defaultCard = TeamCardHtml(html, seed.DefaultTeam.Id);
        Assert.Contains(UiText.Team.AgentCount(2), defaultCard);
        Assert.Contains("Nova", defaultCard);
        Assert.Contains(UiText.Settings.AgentAdded, html);
        AssertDirtyDrafts(html);

        await using var db = Database.CreateDbContext();
        var persisted = await db.Agents.AsNoTracking()
            .SingleAsync(agent => agent.ProjectId == seed.Project.Id && agent.DisplayName == "Nova");
        Assert.Equal(seed.DeveloperRole.Id, persisted.RoleId);
        Assert.Equal(seed.DefaultTeam.Id, persisted.TeamId);
        Assert.Equal(1, persisted.DeskIndex);
    }

    private static void SetDirtyDrafts(RenderedComponent<ProjectSettings> page, SeededTeamSettings seed)
    {
        page.Component.ProjectDraft.Name = "Draft project name";
        var agentInput = page.Component.AgentInputFor(seed.Agent.Id);
        Assert.NotNull(agentInput);
        agentInput!.DisplayName = "Draft Milo";
        var roleInput = page.Component.SharedRoleInputFor(seed.DeveloperRole.Id);
        Assert.NotNull(roleInput);
        roleInput!.SystemPrompt = "Draft shared prompt";
        page.Component.MetricsDraft.MinCompletedTasks = 37;
    }

    private static void AssertDirtyDrafts(string html)
    {
        Assert.Contains("value=\"Draft project name\"", html);
        Assert.Contains("value=\"Draft Milo\"", html);
        Assert.Contains("Draft shared prompt", html);
        Assert.Contains("data-testid=\"settings-metrics-sample\"", html);
        Assert.Contains("value=\"37\"", html);
    }

    /// <summary>The rendered markup of one team card, so counts are asserted on that card only.</summary>
    private static string TeamCardHtml(string html, Guid teamId)
    {
        var marker = "data-team-id=\"" + teamId + "\"";
        var start = html.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"The team card for {teamId} was not rendered.");
        var end = html.IndexOf("</article>", start, StringComparison.Ordinal);
        Assert.True(end > start, $"The team card for {teamId} was not closed.");
        return html[start..end];
    }

    private static ParameterView Parameters(Guid projectId) =>
        ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            ["ProjectId"] = projectId
        });

    private static int CountOccurrences(string html, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = html.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    private ServiceProvider CreateProvider(FakeJSRuntime js, IProjectAccess? access = null)
    {
        var factory = Database.CreateFactory();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDbContextFactory<AtriumDbContext>>(factory);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(new SupervisorSignal(TimeProvider.System));
        services.AddSingleton(new SupervisorEvents(NullLogger<SupervisorEvents>.Instance));
        services.AddSingleton<IProjectDirectory, ProjectDirectory>();
        services.AddSingleton(access ?? new AllowingProjectAccess());
        services.AddSingleton<IProjectLifecycleService>(new UnavailableLifecycleService());
        services.AddSingleton<ProjectSettingsService>();
        services.AddSingleton<TeamSettingsService>();
        services.AddSingleton(new MetricsSettingsStore(factory, TimeProvider.System));
        services.AddSingleton<IMetricsService>(provider =>
            new MetricsService(
                factory,
                provider.GetRequiredService<MetricsSettingsStore>(),
                TimeProvider.System));
        services.AddSingleton<IOptions<SupervisorOptions>>(
            Options.Create(new SupervisorOptions { ReviewerRoleName = "Reviewer" }));
        services.AddSingleton<NavigationManager>(new StubNavigationManager());
        services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(js);
        return services.BuildServiceProvider();
    }

    private async Task<SeededTeamSettings> SeedAsync()
    {
        await using var db = Database.CreateDbContext();
        var project = TestData.NewProject($"settings-teams-{Guid.NewGuid():N}");
        var now = DateTimeOffset.UtcNow;
        var defaultTeam = new Team
        {
            Project = project,
            Name = Team.DefaultName,
            Slug = Team.DefaultSlug,
            Color = Team.DefaultColor,
            IsDefault = true,
            CreatedAt = now.AddDays(-2),
            UpdatedAt = now.AddDays(-2)
        };
        var developerRole = new Role
        {
            Name = "Programmer",
            AgentName = "programmer",
            Model = "openai/gpt-5",
            SystemPrompt = "Build the product.",
            PermissionsJson = "{}"
        };
        var agent = new AgentInstance
        {
            Project = project,
            Team = defaultTeam,
            Role = developerRole,
            DisplayName = "Milo",
            Initials = "MI",
            Color = "#67e8f9",
            DeskIndex = 0
        };

        db.Projects.Add(project);
        db.Teams.Add(defaultTeam);
        db.Roles.Add(developerRole);
        db.Agents.Add(agent);
        await db.SaveChangesAsync();

        return new SeededTeamSettings(project, defaultTeam, developerRole, agent);
    }

    private sealed record SeededTeamSettings(
        Project Project,
        Team DefaultTeam,
        Role DeveloperRole,
        AgentInstance Agent);

    /// <summary>A first-party administrator for the settings page and the team service.</summary>
    private sealed class AllowingProjectAccess : IProjectAccess
    {
        public Task<ProjectAccessDecision> CheckAsync(
            Guid projectId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ProjectAccessDecision.AllowedAccess(projectId, isAdmin: true, canReview: true));

        public Task<ProjectAccessDecision> CheckRunAsync(
            Guid runId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ProjectAccessDecision.AllowedAccess(Guid.Empty, isAdmin: true, canReview: true));

        public Task<ProjectAccessDecision> CheckAutonomySessionAsync(
            Guid sessionId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ProjectAccessDecision.AllowedAccess(Guid.Empty, isAdmin: true, canReview: true));

        public Task<bool> IsAdminAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<Guid?> GetAccountIdAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<Guid?>(Guid.NewGuid());

        public Task<IReadOnlySet<Guid>?> GetVisibleProjectIdsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<Guid>?>(null);
    }

    /// <summary>
    /// Lets a test hold or refuse the project read behind the team/role hooks after the initial
    /// render. It never changes persisted state, so the last good cards stay observable.
    /// </summary>
    private sealed class GatedProjectAccess : IProjectAccess
    {
        public bool HoldReads { get; set; }

        public bool DenyReads { get; set; }

        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource GateEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<ProjectAccessDecision> CheckAsync(
            Guid projectId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default)
        {
            if (DenyReads)
            {
                return ProjectAccessDecision.Denied(ProjectAccessError.ProjectNotFound, projectId);
            }

            if (HoldReads)
            {
                GateEntered.TrySetResult();
                await Gate.Task;
            }

            return ProjectAccessDecision.AllowedAccess(projectId, isAdmin: true, canReview: true);
        }

        public Task<ProjectAccessDecision> CheckRunAsync(
            Guid runId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ProjectAccessDecision.AllowedAccess(Guid.Empty, isAdmin: true, canReview: true));

        public Task<ProjectAccessDecision> CheckAutonomySessionAsync(
            Guid sessionId,
            ProjectCapability capability,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ProjectAccessDecision.AllowedAccess(Guid.Empty, isAdmin: true, canReview: true));

        public Task<bool> IsAdminAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<Guid?> GetAccountIdAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<Guid?>(Guid.NewGuid());

        public Task<IReadOnlySet<Guid>?> GetVisibleProjectIdsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<Guid>?>(null);
    }
}
