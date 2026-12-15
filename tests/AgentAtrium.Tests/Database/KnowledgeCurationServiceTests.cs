using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Knowledge;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AgentAtrium.Tests.Database;

[Collection(DatabaseCollection.Name)]
public sealed class KnowledgeCurationServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private KnowledgeCurationService NewService() => new(Database.CreateFactory(), TimeProvider.System);

    [Fact]
    public async Task Propose_PersistsProposedAndActiveLookupsExcludeIt()
    {
        var project = await NewProjectAsync();
        var service = NewService();
        var author = KnowledgeActor.System("agent-writer");

        var result = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Project,
            Title = "Deployment checklist",
            Body = "Use blue-green deploys and verify the health endpoint.",
            Tags = ["deploy", "operations"],
            SourceKind = KnowledgeSourceKind.Run,
            SourceTaskId = Guid.NewGuid(),
            SourceRunId = Guid.NewGuid(),
            ReviewAfter = DateTimeOffset.UtcNow.AddDays(30),
            Actor = author
        });

        Assert.False(result.IsRevisionProposal);
        Assert.Null(result.RevisionOfEntryId);
        Assert.Equal(KnowledgeStatus.Proposed, result.Entry.Status);
        Assert.Equal(1, result.Entry.Version);
        Assert.Single(result.Entry.Versions);
        Assert.Single(result.Entry.Audits);
        Assert.Equal(KnowledgeAuditAction.Proposed, result.Entry.Audits[0].Action);
        Assert.Equal(64, result.Entry.ContentHash.Length);
        Assert.Equal(["deploy", "operations"], result.Entry.Tags);

        Assert.Empty(await service.ListActiveAsync(project.Id));
        Assert.Empty(await service.SearchAsync(new KnowledgeSearchRequest
        {
            ProjectId = project.Id,
            Query = "deployment"
        }));
        Assert.Null(await service.GetActiveAsync(project.Id, result.Entry.Id));

        var stored = await service.GetAsync(project.Id, result.Entry.Id);
        Assert.NotNull(stored);
        Assert.Equal(KnowledgeStatus.Proposed, stored.Status);

        await using var db = Database.CreateDbContext();
        var row = await db.KnowledgeEntries.AsNoTracking().SingleAsync();
        Assert.Equal(KnowledgeStatus.Proposed, row.Status);
        Assert.Equal(KnowledgeSourceKind.Run, row.SourceKind);
        Assert.NotNull(row.SourceTaskId);
        Assert.NotNull(row.SourceRunId);
        Assert.NotNull(row.ReviewAfter);
        Assert.Equal(1, await db.KnowledgeEntryVersions.CountAsync());
        Assert.Equal(1, await db.KnowledgeEntryAudits.CountAsync());
    }

    [Fact]
    public async Task ProjectA_CannotReadWriteOrListProjectBEntries()
    {
        var admin = await NewAccountAsync(AccountRole.Admin, "instance-admin");
        var userA = await NewAccountAsync(AccountRole.User, "project-a-user");
        var userB = await NewAccountAsync(AccountRole.User, "project-b-user");
        var projectA = await NewProjectAsync(owner: userA);
        var projectB = await NewProjectAsync(owner: userB);
        await AddMembershipAsync(projectA, userA, canReview: false);
        await AddMembershipAsync(projectB, userB, canReview: false);

        var service = NewService();
        var proposed = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = projectB.Id,
            Scope = KnowledgeScope.Project,
            Title = "Project B runbook",
            Body = "Only project B may read this operational runbook.",
            Actor = ActorFor(userB)
        });
        await service.ApproveAsync(projectB.Id, proposed.Entry.Id, ActorFor(admin));

        Assert.Empty(await service.ListActiveAsync(projectA.Id));
        Assert.Empty(await service.SearchAsync(new KnowledgeSearchRequest
        {
            ProjectId = projectA.Id,
            Query = "runbook"
        }));
        Assert.Null(await service.GetAsync(projectA.Id, proposed.Entry.Id));
        Assert.Null(await service.GetActiveAsync(projectA.Id, proposed.Entry.Id));

        await Assert.ThrowsAsync<KnowledgeNotFoundException>(() => service.EditAsync(new KnowledgeEditRequest
        {
            ProjectId = projectA.Id,
            EntryId = proposed.Entry.Id,
            Title = "Hijacked",
            Body = "This must never be written.",
            Actor = ActorFor(userA)
        }));
        await Assert.ThrowsAsync<KnowledgeNotFoundException>(
            () => service.ApproveAsync(projectA.Id, proposed.Entry.Id, ActorFor(admin)));
        await Assert.ThrowsAsync<KnowledgeNotFoundException>(
            () => service.GetHistoryAsync(projectA.Id, proposed.Entry.Id));

        // A member of project A cannot write into project B through the service either.
        await Assert.ThrowsAsync<KnowledgeAccessDeniedException>(() => service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = projectB.Id,
            Scope = KnowledgeScope.Project,
            Title = "Cross-project write",
            Body = "This write must be refused.",
            Actor = ActorFor(userA)
        }));

        Assert.Single(await service.ListActiveAsync(projectB.Id));
        var history = await service.GetHistoryAsync(projectB.Id, proposed.Entry.Id);
        Assert.Equal(KnowledgeStatus.Active, history.Entry.Status);
    }

    [Fact]
    public async Task RoleEntry_RequiresRoleId_AndIsUniquePerProjectAndRole()
    {
        var admin = await NewAccountAsync(AccountRole.Admin, "role-admin");
        var project = await NewProjectAsync();
        var role = await NewRoleAsync();
        var service = NewService();

        await Assert.ThrowsAsync<KnowledgeValidationException>(() => service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Role,
            Title = "Role without a role",
            Body = "invalid",
            Actor = KnowledgeActor.System("agent-writer")
        }));

        await Assert.ThrowsAsync<KnowledgeValidationException>(() => service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Project,
            RoleId = role.Id,
            Title = "Project with a role",
            Body = "invalid",
            Actor = KnowledgeActor.System("agent-writer")
        }));

        var first = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Role,
            RoleId = role.Id,
            Title = "Reviewer checklist",
            Body = "Check the verify command before approving.",
            Actor = KnowledgeActor.System("agent-writer")
        });
        Assert.Equal(KnowledgeStatus.Proposed, first.Entry.Status);
        await service.ApproveAsync(project.Id, first.Entry.Id, ActorFor(admin));

        var second = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Role,
            RoleId = role.Id,
            Title = "Reviewer checklist v2",
            Body = "Check the verify command and the diff before approving.",
            Actor = KnowledgeActor.System("agent-writer")
        });
        Assert.True(second.IsRevisionProposal);
        Assert.Equal(first.Entry.Id, second.RevisionOfEntryId);
        Assert.Equal(KnowledgeStatus.Proposed, second.Entry.Status);

        var activeRoleEntries = await service.ListActiveAsync(
            project.Id,
            KnowledgeScope.Role,
            role.Id);
        Assert.Single(activeRoleEntries);
        Assert.Equal(first.Entry.Id, activeRoleEntries[0].Id);

        // The database is the last fence: a second active row for the same project/role fails.
        await using (var db = Database.CreateDbContext())
        {
            db.KnowledgeEntries.Add(new KnowledgeEntry
            {
                ProjectId = project.Id,
                Scope = KnowledgeScope.Role,
                RoleId = role.Id,
                Title = "Direct duplicate",
                NormalizedTitle = "direct duplicate",
                Body = "body",
                Status = KnowledgeStatus.Active,
                Author = "test",
                ContentHash = new string('a', 64)
            });

            var exception = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            var postgres = Assert.IsType<PostgresException>(exception.InnerException);
            Assert.Equal(PostgresErrorCodes.UniqueViolation, postgres.SqlState);
            Assert.Equal("ux_knowledge_entries_project_role_active", postgres.ConstraintName);
        }
    }

    [Fact]
    public async Task EditActiveEntry_AppendsVersionAndUpdatesAuditFields()
    {
        var admin = await NewAccountAsync(AccountRole.Admin, "edit-admin");
        var project = await NewProjectAsync();
        var service = NewService();

        var proposed = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Project,
            Title = "Release checklist",
            Body = "Tag the release and publish the image.",
            Actor = KnowledgeActor.System("agent-writer")
        });
        var approved = await service.ApproveAsync(project.Id, proposed.Entry.Id, ActorFor(admin));
        var approvedVersion = approved.Version;
        var approvedHash = approved.ContentHash;
        var approvedUpdatedAt = approved.UpdatedAt;

        var edited = await service.EditAsync(new KnowledgeEditRequest
        {
            ProjectId = project.Id,
            EntryId = approved.Id,
            Title = "Release checklist and rollback",
            Body = "Tag the release, publish the image and record the rollback command.",
            Tags = ["release", "rollback"],
            Actor = ActorFor(admin)
        });

        Assert.Equal(KnowledgeStatus.Active, edited.Status);
        Assert.True(edited.Version > approvedVersion);
        Assert.NotEqual(approvedHash, edited.ContentHash);
        Assert.True(edited.UpdatedAt >= approvedUpdatedAt);
        Assert.Equal(edited.Version, edited.Versions.Count);
        Assert.Equal(KnowledgeVersionKind.Edited, edited.Versions[^1].Kind);
        Assert.Equal("Release checklist and rollback", edited.Versions[^1].Title);
        Assert.Equal(KnowledgeAuditAction.Edited, edited.Audits[^1].Action);
        Assert.Equal("edit-admin", edited.Audits[^1].Actor);

        await using var db = Database.CreateDbContext();
        var entry = await db.KnowledgeEntries.AsNoTracking().SingleAsync();
        Assert.Equal(KnowledgeStatus.Active, entry.Status);
        Assert.Equal(edited.Version, entry.Version);
        Assert.Equal(
            3,
            await db.KnowledgeEntryVersions.CountAsync(version => version.KnowledgeEntryId == entry.Id));
    }

    [Fact]
    public async Task RoleApproval_ReviewerCapableMemberSucceeds_NonReviewerIsRefused()
    {
        var reviewer = await NewAccountAsync(AccountRole.User, "role-reviewer");
        var nonReviewer = await NewAccountAsync(AccountRole.User, "role-non-reviewer");
        var project = await NewProjectAsync(owner: nonReviewer);
        var role = await NewRoleAsync();
        await AddMembershipAsync(project, reviewer, canReview: true);
        await AddMembershipAsync(project, nonReviewer, canReview: false);

        var service = NewService();
        var first = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Role,
            RoleId = role.Id,
            Title = "Reviewer playbook",
            Body = "Read the acceptance criteria before starting.",
            Actor = KnowledgeActor.System("agent-writer")
        });

        await Assert.ThrowsAsync<KnowledgeAccessDeniedException>(
            () => service.ApproveAsync(project.Id, first.Entry.Id, ActorFor(nonReviewer)));

        var approved = await service.ApproveAsync(project.Id, first.Entry.Id, ActorFor(reviewer));
        Assert.Equal(KnowledgeStatus.Active, approved.Status);
        Assert.Equal("role-reviewer", approved.ApprovedBy);
        Assert.NotNull(approved.ApprovedAt);
        Assert.Contains(approved.Versions, version => version.Kind == KnowledgeVersionKind.Approved);
        Assert.Contains(approved.Audits, audit =>
            audit.Action == KnowledgeAuditAction.Approved && audit.Actor == "role-reviewer");
    }

    [Fact]
    public async Task ProjectApproval_RequiresReviewerOrAdmin_AndAllowsHumanSelfApproval()
    {
        var admin = await NewAccountAsync(AccountRole.Admin, "project-admin");
        var owner = await NewAccountAsync(AccountRole.User, "project-owner");
        var reviewer = await NewAccountAsync(AccountRole.User, "project-reviewer");
        var member = await NewAccountAsync(AccountRole.User, "project-member");
        var project = await NewProjectAsync(owner: owner);
        await AddMembershipAsync(project, owner, canReview: true);
        await AddMembershipAsync(project, reviewer, canReview: true);
        await AddMembershipAsync(project, member, canReview: false);

        var service = NewService();

        var owned = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Project,
            Title = "Owner runbook",
            Body = "How the project owner operates this project.",
            Actor = ActorFor(owner)
        });

        // A member without CanReview is not a reviewer, even for their own project entry.
        await Assert.ThrowsAsync<KnowledgeAccessDeniedException>(
            () => service.ApproveAsync(project.Id, owned.Entry.Id, ActorFor(member)));

        // A human reviewer may approve their own project-scope proposal; four-eyes is not required.
        var selfApproved = await service.ApproveAsync(project.Id, owned.Entry.Id, ActorFor(owner));
        Assert.Equal(KnowledgeStatus.Active, selfApproved.Status);
        Assert.Equal("project-owner", selfApproved.ApprovedBy);
        Assert.Contains(selfApproved.Audits, audit =>
            audit.Action == KnowledgeAuditAction.Approved && audit.Actor == "project-owner");

        // A project reviewer can approve a proposal written by somebody else.
        var authoredByAdmin = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Project,
            Title = "Admin runbook",
            Body = "How the administrator operates this project.",
            Actor = ActorFor(admin)
        });

        var approvedByReviewer = await service.ApproveAsync(
            project.Id,
            authoredByAdmin.Entry.Id,
            ActorFor(reviewer));
        Assert.Equal(KnowledgeStatus.Active, approvedByReviewer.Status);
        Assert.Equal("project-reviewer", approvedByReviewer.ApprovedBy);

        // An administrator may approve their own proposal too.
        var authoredByAdminToo = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Project,
            Title = "Admin deployment runbook",
            Body = "How the administrator deploys this project.",
            Actor = ActorFor(admin)
        });

        var approvedByAdmin = await service.ApproveAsync(
            project.Id,
            authoredByAdminToo.Entry.Id,
            ActorFor(admin));
        Assert.Equal(KnowledgeStatus.Active, approvedByAdmin.Status);
        Assert.Equal("project-admin", approvedByAdmin.ApprovedBy);
    }

    [Fact]
    public async Task ArchiveAndSupersede_RetainRowsHistoryAndSupersededById()
    {
        var admin = await NewAccountAsync(AccountRole.Admin, "lifecycle-admin");
        var project = await NewProjectAsync();
        var service = NewService();

        var oldEntry = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Project,
            Title = "Old deploy process",
            Body = "Use the old deploy script.",
            Actor = KnowledgeActor.System("agent-writer")
        });
        var newEntry = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Project,
            Title = "New deploy process",
            Body = "Use the new deploy pipeline.",
            Actor = KnowledgeActor.System("agent-writer")
        });
        await service.ApproveAsync(project.Id, oldEntry.Entry.Id, ActorFor(admin));
        await service.ApproveAsync(project.Id, newEntry.Entry.Id, ActorFor(admin));

        var superseded = await service.SupersedeAsync(
            project.Id,
            oldEntry.Entry.Id,
            newEntry.Entry.Id,
            ActorFor(admin));

        Assert.Equal(KnowledgeStatus.Superseded, superseded.Status);
        Assert.Equal(newEntry.Entry.Id, superseded.SupersededById);
        var oldHistory = await service.GetHistoryAsync(project.Id, oldEntry.Entry.Id);
        Assert.Equal(KnowledgeStatus.Superseded, oldHistory.Entry.Status);
        Assert.Contains(oldHistory.Versions, version => version.Kind == KnowledgeVersionKind.Superseded);
        Assert.Contains(oldHistory.Audits, audit => audit.Action == KnowledgeAuditAction.Superseded);

        var active = await service.ListActiveAsync(project.Id);
        Assert.Single(active);
        Assert.Equal(newEntry.Entry.Id, active[0].Id);

        var archived = await service.ArchiveAsync(project.Id, newEntry.Entry.Id, ActorFor(admin));
        Assert.Equal(KnowledgeStatus.Archived, archived.Status);
        var archivedHistory = await service.GetHistoryAsync(project.Id, newEntry.Entry.Id);
        Assert.Contains(archivedHistory.Versions, version => version.Kind == KnowledgeVersionKind.Archived);
        Assert.Contains(archivedHistory.Audits, audit => audit.Action == KnowledgeAuditAction.Archived);
        Assert.Empty(await service.ListActiveAsync(project.Id));

        await using var db = Database.CreateDbContext();
        Assert.Equal(2, await db.KnowledgeEntries.CountAsync());
        var storedOld = await db.KnowledgeEntries.AsNoTracking().SingleAsync(entry => entry.Id == oldEntry.Entry.Id);
        Assert.Equal(KnowledgeStatus.Superseded, storedOld.Status);
        Assert.Equal(newEntry.Entry.Id, storedOld.SupersededById);
        var storedNew = await db.KnowledgeEntries.AsNoTracking().SingleAsync(entry => entry.Id == newEntry.Entry.Id);
        Assert.Equal(KnowledgeStatus.Archived, storedNew.Status);
    }

    [Fact]
    public async Task NearDuplicateTitle_ReturnsRevisionProposal_AndApprovalSupersedesTheOriginal()
    {
        var admin = await NewAccountAsync(AccountRole.Admin, "dedupe-admin");
        var project = await NewProjectAsync();
        var service = NewService();

        var original = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Project,
            Title = "Database migration checklist",
            Body = "Run the migration and verify the schema.",
            Actor = KnowledgeActor.System("agent-writer")
        });
        await service.ApproveAsync(project.Id, original.Entry.Id, ActorFor(admin));

        var revision = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Project,
            Title = "Database migrations checklist",
            Body = "Run the migration, verify the schema and check the indexes.",
            Actor = KnowledgeActor.System("agent-writer")
        });

        Assert.True(revision.IsRevisionProposal);
        Assert.Equal(original.Entry.Id, revision.RevisionOfEntryId);
        Assert.Equal(KnowledgeStatus.Proposed, revision.Entry.Status);
        Assert.Single(await service.ListActiveAsync(project.Id));

        var approved = await service.ApproveAsync(project.Id, revision.Entry.Id, ActorFor(admin));
        Assert.Equal(KnowledgeStatus.Active, approved.Status);

        var active = await service.ListActiveAsync(project.Id);
        Assert.Single(active);
        Assert.Equal(revision.Entry.Id, active[0].Id);

        var originalHistory = await service.GetHistoryAsync(project.Id, original.Entry.Id);
        Assert.Equal(KnowledgeStatus.Superseded, originalHistory.Entry.Status);
        Assert.Equal(revision.Entry.Id, originalHistory.Entry.SupersededById);
    }

    [Fact]
    public async Task BodyWithTokenOrPrivateUrl_IsRejected()
    {
        var project = await NewProjectAsync();
        var service = NewService();

        await Assert.ThrowsAsync<KnowledgeSecretException>(() => service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Project,
            Title = "Token leak",
            Body = "Use ghp_abcdefghijklmnopqrstuvwxyz0123456789 for the API.",
            Actor = KnowledgeActor.System("agent-writer")
        }));

        await Assert.ThrowsAsync<KnowledgeSecretException>(() => service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Project,
            Title = "Private URL leak",
            Body = "The admin UI is at http://192.168.1.20:8080/admin.",
            Actor = KnowledgeActor.System("agent-writer")
        }));

        await using var db = Database.CreateDbContext();
        Assert.Equal(0, await db.KnowledgeEntries.CountAsync());
    }

    [Fact]
    public async Task Propose_SanitizesMarkdownBeforeStorage()
    {
        var project = await NewProjectAsync();
        var service = NewService();

        var result = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Project,
            Title = "Safe markdown",
            Body = "<script>alert('x')</script>\n# Heading\n\n[jump](javascript:alert('x'))",
            Actor = KnowledgeActor.System("agent-writer")
        });

        Assert.DoesNotContain("<script", result.Entry.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("javascript:", result.Entry.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("# Heading", result.Entry.Body);

        await using var db = Database.CreateDbContext();
        var stored = await db.KnowledgeEntryVersions.AsNoTracking().SingleAsync();
        Assert.DoesNotContain("<script", stored.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("javascript:", stored.Body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SameTitleRoleEntries_ForDifferentRoles_BothBecomeActive()
    {
        var admin = await NewAccountAsync(AccountRole.Admin, "role-title-admin");
        var project = await NewProjectAsync();
        var firstRole = await NewRoleAsync();
        var secondRole = await NewRoleAsync();
        var service = NewService();

        var first = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Role,
            RoleId = firstRole.Id,
            Title = "Shared role handbook",
            Body = "Read the shared handbook before starting work.",
            Actor = KnowledgeActor.System("agent-writer")
        });
        var second = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Role,
            RoleId = secondRole.Id,
            Title = "Shared role handbook",
            Body = "Read the shared handbook before starting work.",
            Actor = KnowledgeActor.System("agent-writer")
        });

        // Dedupe is per project and role, so the second role's entry is not a revision.
        Assert.False(first.IsRevisionProposal);
        Assert.False(second.IsRevisionProposal);

        await service.ApproveAsync(project.Id, first.Entry.Id, ActorFor(admin));
        var approvedSecond = await service.ApproveAsync(project.Id, second.Entry.Id, ActorFor(admin));
        Assert.Equal(KnowledgeStatus.Active, approvedSecond.Status);

        var activeRoleEntries = await service.ListActiveAsync(
            project.Id,
            KnowledgeScope.Role);
        Assert.Equal(2, activeRoleEntries.Count);
        Assert.Contains(activeRoleEntries, entry => entry.Id == first.Entry.Id && entry.RoleId == firstRole.Id);
        Assert.Contains(activeRoleEntries, entry => entry.Id == second.Entry.Id && entry.RoleId == secondRole.Id);
        Assert.Equal("shared role handbook", activeRoleEntries[0].NormalizedTitle);
        Assert.Equal("shared role handbook", activeRoleEntries[1].NormalizedTitle);

        await using var db = Database.CreateDbContext();
        Assert.Equal(
            2,
            await db.KnowledgeEntries.CountAsync(entry =>
                entry.Status == KnowledgeStatus.Active &&
                entry.Scope == KnowledgeScope.Role &&
                entry.NormalizedTitle == "shared role handbook"));
    }

    [Fact]
    public async Task Search_ReturnsOnlyMatchingActiveEntries_AndAppliesScopeAndRoleFilters()
    {
        var admin = await NewAccountAsync(AccountRole.Admin, "search-admin");
        var project = await NewProjectAsync();
        var firstRole = await NewRoleAsync();
        var secondRole = await NewRoleAsync();
        var service = NewService();

        var projectEntry = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Project,
            Title = "Deployment runbook",
            Body = "Blue-green deployment steps for the production service.",
            Actor = KnowledgeActor.System("agent-writer")
        });
        await service.ApproveAsync(project.Id, projectEntry.Entry.Id, ActorFor(admin));

        var roleEntry = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Role,
            RoleId = firstRole.Id,
            Title = "Reviewer checklist",
            Body = "Check acceptance criteria and the diff before approving.",
            Actor = KnowledgeActor.System("agent-writer")
        });
        await service.ApproveAsync(project.Id, roleEntry.Entry.Id, ActorFor(admin));

        var archivedEntry = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Project,
            Title = "Obsolete retention notice",
            Body = "An archived deployment note that must not be searchable.",
            Actor = KnowledgeActor.System("agent-writer")
        });
        await service.ApproveAsync(project.Id, archivedEntry.Entry.Id, ActorFor(admin));
        await service.ArchiveAsync(project.Id, archivedEntry.Entry.Id, ActorFor(admin));

        var supersededEntry = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Project,
            Title = "Former release memo",
            Body = "A legacy deployment guide that has been replaced.",
            Actor = KnowledgeActor.System("agent-writer")
        });
        await service.ApproveAsync(project.Id, supersededEntry.Entry.Id, ActorFor(admin));
        var replacement = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Project,
            Title = "Current runbook supplement",
            Body = "The current deployment guide supplement is the replacement.",
            Actor = KnowledgeActor.System("agent-writer")
        });
        await service.ApproveAsync(project.Id, replacement.Entry.Id, ActorFor(admin));
        await service.SupersedeAsync(
            project.Id,
            supersededEntry.Entry.Id,
            replacement.Entry.Id,
            ActorFor(admin));

        var proposedEntry = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Project,
            Title = "Pending policy draft",
            Body = "A planned deployment policy that is not active yet.",
            Actor = KnowledgeActor.System("agent-writer")
        });
        Assert.Equal(KnowledgeStatus.Proposed, proposedEntry.Entry.Status);

        var deploymentResults = await service.SearchAsync(new KnowledgeSearchRequest
        {
            ProjectId = project.Id,
            Query = "deployment"
        });
        var expectedIds = new[] { projectEntry.Entry.Id, replacement.Entry.Id }
            .OrderBy(id => id)
            .ToArray();
        Assert.Equal(
            expectedIds,
            deploymentResults.Select(entry => entry.Id).OrderBy(id => id).ToArray());
        Assert.DoesNotContain(deploymentResults, entry => entry.Id == archivedEntry.Entry.Id);
        Assert.DoesNotContain(deploymentResults, entry => entry.Id == supersededEntry.Entry.Id);
        Assert.DoesNotContain(deploymentResults, entry => entry.Id == proposedEntry.Entry.Id);

        var firstRoleResults = await service.SearchAsync(new KnowledgeSearchRequest
        {
            ProjectId = project.Id,
            Query = "checklist",
            Scope = KnowledgeScope.Role,
            RoleId = firstRole.Id
        });
        Assert.Single(firstRoleResults);
        Assert.Equal(roleEntry.Entry.Id, firstRoleResults[0].Id);

        var secondRoleResults = await service.SearchAsync(new KnowledgeSearchRequest
        {
            ProjectId = project.Id,
            Query = "checklist",
            Scope = KnowledgeScope.Role,
            RoleId = secondRole.Id
        });
        Assert.Empty(secondRoleResults);

        var projectScopeResults = await service.SearchAsync(new KnowledgeSearchRequest
        {
            ProjectId = project.Id,
            Query = "checklist",
            Scope = KnowledgeScope.Project
        });
        Assert.Empty(projectScopeResults);

        var archivedResults = await service.SearchAsync(new KnowledgeSearchRequest
        {
            ProjectId = project.Id,
            Query = "archived"
        });
        Assert.Empty(archivedResults);

        var supersededResults = await service.SearchAsync(new KnowledgeSearchRequest
        {
            ProjectId = project.Id,
            Query = "legacy"
        });
        Assert.Empty(supersededResults);
    }

    [Fact]
    public async Task Supersede_RequiresAnActiveReplacement()
    {
        var admin = await NewAccountAsync(AccountRole.Admin, "supersede-admin");
        var project = await NewProjectAsync();
        var service = NewService();

        var current = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Project,
            Title = "Current release process",
            Body = "Publish from the current release branch.",
            Actor = KnowledgeActor.System("agent-writer")
        });
        await service.ApproveAsync(project.Id, current.Entry.Id, ActorFor(admin));

        var proposedReplacement = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Project,
            Title = "Planned release process",
            Body = "This plan is not approved yet.",
            Actor = KnowledgeActor.System("agent-writer")
        });

        await Assert.ThrowsAsync<KnowledgeConflictException>(() => service.SupersedeAsync(
            project.Id,
            current.Entry.Id,
            proposedReplacement.Entry.Id,
            ActorFor(admin)));

        var history = await service.GetHistoryAsync(project.Id, current.Entry.Id);
        Assert.Equal(KnowledgeStatus.Active, history.Entry.Status);
        Assert.Null(history.Entry.SupersededById);
        Assert.DoesNotContain(history.Versions, version => version.Kind == KnowledgeVersionKind.Superseded);
        Assert.Single(await service.ListActiveAsync(project.Id));
    }

    [Fact]
    public async Task IdenticalProposal_IsIdempotent_ButChangedContentCreatesRevisionProposal()
    {
        var project = await NewProjectAsync();
        var service = NewService();

        var first = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Project,
            Title = "Cache invalidation rule",
            Body = "Evict cached entries after five minutes.",
            Tags = ["cache"],
            Actor = KnowledgeActor.System("agent-writer")
        });

        var repeated = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Project,
            Title = "Cache invalidation rule",
            Body = "Evict cached entries after five minutes.",
            Tags = ["cache"],
            Actor = KnowledgeActor.System("agent-writer")
        });

        Assert.True(repeated.IsRevisionProposal);
        Assert.Equal(first.Entry.Id, repeated.Entry.Id);
        Assert.Equal(first.Entry.Id, repeated.RevisionOfEntryId);

        var changed = await service.ProposeAsync(new KnowledgeProposeRequest
        {
            ProjectId = project.Id,
            Scope = KnowledgeScope.Project,
            Title = "Cache invalidation rule",
            Body = "Evict cached entries after ten minutes.",
            Tags = ["cache", "ttl"],
            Actor = KnowledgeActor.System("agent-writer")
        });

        Assert.True(changed.IsRevisionProposal);
        Assert.NotEqual(first.Entry.Id, changed.Entry.Id);
        Assert.Equal(first.Entry.Id, changed.RevisionOfEntryId);
        Assert.Equal(KnowledgeStatus.Proposed, changed.Entry.Status);
        Assert.Contains("ten minutes", changed.Entry.Body);
        Assert.Equal(["cache", "ttl"], changed.Entry.Tags);

        await using var db = Database.CreateDbContext();
        Assert.Equal(2, await db.KnowledgeEntries.CountAsync());
        var storedRevision = await db.KnowledgeEntries
            .AsNoTracking()
            .SingleAsync(entry => entry.Id == changed.Entry.Id);
        Assert.Equal(first.Entry.Id, storedRevision.RevisionOfEntryId);
        Assert.NotEqual(first.Entry.ContentHash, storedRevision.ContentHash);
    }

    private static KnowledgeActor ActorFor(Account account) =>
        new(account.DisplayName, account.Id);

    private async Task<Project> NewProjectAsync(Account? owner = null)
    {
        var project = TestData.NewProject($"knowledge-{Guid.NewGuid():N}");
        project.OwnerAccountId = owner?.Id;

        await using var db = Database.CreateDbContext();
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        return project;
    }

    private async Task<Account> NewAccountAsync(AccountRole role, string displayName)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var account = new Account
        {
            DisplayName = displayName,
            Email = $"{displayName}-{suffix}@example.com",
            NormalizedEmail = $"{displayName}-{suffix}@example.com".ToLowerInvariant(),
            PasswordHash = "test-hash",
            SecurityStamp = suffix,
            Role = role
        };

        await using var db = Database.CreateDbContext();
        db.Accounts.Add(account);
        await db.SaveChangesAsync();
        return account;
    }

    private async Task AddMembershipAsync(Project project, Account account, bool canReview)
    {
        await using var db = Database.CreateDbContext();
        db.ProjectMemberships.Add(new ProjectMembership
        {
            ProjectId = project.Id,
            AccountId = account.Id,
            CanReview = canReview
        });
        await db.SaveChangesAsync();
    }

    private async Task<Role> NewRoleAsync()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var role = new Role
        {
            Name = $"knowledge-role-{suffix}",
            AgentName = $"knowledge-agent-{suffix}",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };

        await using var db = Database.CreateDbContext();
        db.Roles.Add(role);
        await db.SaveChangesAsync();
        return role;
    }
}
