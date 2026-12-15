using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Knowledge;
using AgentAtrium.Tests.Knowledge;
using AgentAtrium.Tests.Web;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// Exercises the real UI service path: the server-side access decision, the curation service and
/// PostgreSQL. Every action is read back from the persisted row, its immutable versions and its
/// audit trail; a normal member is refused destructive and decision actions even when the call is
/// made directly instead of through a hidden button.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class KnowledgeCurationUiServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task CreateEditApprovePinReviewArchiveAndRestore_PersistAndAreAudited_AndMemberCannotDecideOrArchive()
    {
        KnowledgeGraph graph;
        await using (var seed = Database.CreateDbContext())
        {
            graph = await KnowledgeTestSupport.SeedGraphAsync(seed);
        }

        var factory = Database.CreateFactory();
        var admin = await KnowledgeUiTestSupport.AddAccountAsync(factory, AccountRole.Admin, "Ui Admin");
        var member = await KnowledgeUiTestSupport.AddAccountAsync(factory, AccountRole.User, "Ui Member");
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.ProjectMemberships.Add(new ProjectMembership
            {
                ProjectId = graph.ProjectId,
                AccountId = member.Id,
                CanReview = false
            });
            await db.SaveChangesAsync();
        }

        var access = new StubKnowledgeAccess
        {
            IsAdmin = false,
            CanReview = false,
            AccountId = member.Id
        };
        var current = new StubCurrentAccount(member.Id);
        var curation = new KnowledgeCurationService(factory, TimeProvider.System);
        var service = new KnowledgeCurationUiService(
            curation,
            new KnowledgeAccessService(factory, access),
            factory,
            current);

        // 1. A member creates a proposal. Only a Proposed row exists.
        var proposed = await service.ProposeAsync(
            graph.ProjectId,
            KnowledgeScope.Project,
            roleId: null,
            "Create the release lesson",
            "Run the smoke suite before merging.",
            ["release", "smoke"]);
        Assert.Equal(KnowledgeStatus.Proposed, proposed.Entry.Status);

        await using (var db = await factory.CreateDbContextAsync())
        {
            var row = await db.KnowledgeEntries
                .AsNoTracking()
                .Include(entry => entry.Audits)
                .SingleAsync(entry => entry.Id == proposed.Entry.Id);
            Assert.Equal(KnowledgeStatus.Proposed, row.Status);
            Assert.Contains(row.Audits, audit => audit.Action == KnowledgeAuditAction.Proposed && audit.Actor == "Ui Member");
        }

        // 2. A member without CanReview is refused at the server, not only in the markup.
        await Assert.ThrowsAsync<KnowledgeAccessDeniedException>(
            () => service.ApproveAsync(graph.ProjectId, proposed.Entry.Id));
        await Assert.ThrowsAsync<KnowledgeAccessDeniedException>(
            () => service.ArchiveAsync(graph.ProjectId, proposed.Entry.Id));

        // 3. An administrator approves, pins and confirms a review.
        access.IsAdmin = true;
        access.CanReview = true;
        access.AccountId = admin.Id;
        current.AccountId = admin.Id;

        var approved = await service.ApproveAsync(graph.ProjectId, proposed.Entry.Id);
        Assert.Equal(KnowledgeStatus.Active, approved.Status);
        Assert.Equal("Ui Admin", approved.ApprovedBy);

        var pinned = await service.PinAsync(graph.ProjectId, approved.Id, pinned: true);
        Assert.True(pinned.Pinned);

        var reviewed = await service.ConfirmReviewAsync(
            graph.ProjectId,
            approved.Id,
            DateTimeOffset.UtcNow.AddDays(90),
            "Still accurate.");
        Assert.NotNull(reviewed.ReviewAfter);

        // 4. A member proposes an edit; an administrator approves it. The old row is superseded and
        //    the new row keeps its own immutable version and audit trail.
        access.IsAdmin = false;
        access.CanReview = false;
        access.AccountId = member.Id;
        current.AccountId = member.Id;
        var edit = await service.ProposeAsync(
            graph.ProjectId,
            KnowledgeScope.Project,
            roleId: null,
            "Create the release lesson",
            "Run the smoke suite and the deploy gate before merging.",
            ["release", "smoke", "deploy"],
            revisionOfEntryId: approved.Id);
        Assert.Equal(KnowledgeStatus.Proposed, edit.Entry.Status);
        Assert.Equal(approved.Id, edit.Entry.RevisionOfEntryId);

        var updatedProposal = await service.UpdateProposalAsync(
            graph.ProjectId,
            edit.Entry.Id,
            "Create the release lesson",
            "Run the smoke suite and the deploy gate, then attach the run.",
            ["release", "smoke", "deploy"],
            DateTimeOffset.UtcNow.AddDays(45));
        Assert.Equal("Run the smoke suite and the deploy gate, then attach the run.", updatedProposal.Body);

        access.IsAdmin = true;
        access.CanReview = true;
        access.AccountId = admin.Id;
        current.AccountId = admin.Id;
        var replaced = await service.ApproveAsync(graph.ProjectId, edit.Entry.Id);
        Assert.Equal(KnowledgeStatus.Active, replaced.Status);

        await using (var db = await factory.CreateDbContextAsync())
        {
            var old = await db.KnowledgeEntries
                .AsNoTracking()
                .Include(entry => entry.Audits)
                .SingleAsync(entry => entry.Id == approved.Id);
            Assert.Equal(KnowledgeStatus.Superseded, old.Status);
            Assert.Equal(replaced.Id, old.SupersededById);
            Assert.Contains(old.Audits, audit => audit.Action == KnowledgeAuditAction.Superseded);

            var audits = await db.KnowledgeEntryAudits
                .AsNoTracking()
                .Where(audit => audit.KnowledgeEntryId == approved.Id)
                .Select(audit => audit.Action)
                .ToListAsync();
            Assert.Contains(KnowledgeAuditAction.Pinned, audits);
            Assert.Contains(KnowledgeAuditAction.ReviewConfirmed, audits);

            var version = await db.KnowledgeEntries
                .AsNoTracking()
                .Include(entry => entry.Versions)
                .SingleAsync(entry => entry.Id == replaced.Id);
            Assert.Contains(version.Versions, row => row.Kind == KnowledgeVersionKind.Created);
            Assert.Contains(version.Versions, row => row.Kind == KnowledgeVersionKind.Approved);
        }

        // 5. Archive and restore are admin-only and audited.
        var archived = await service.ArchiveAsync(graph.ProjectId, replaced.Id);
        Assert.Equal(KnowledgeStatus.Archived, archived.Status);

        access.IsAdmin = false;
        access.AccountId = member.Id;
        current.AccountId = member.Id;
        await Assert.ThrowsAsync<KnowledgeAccessDeniedException>(
            () => service.RestoreAsync(graph.ProjectId, replaced.Id));

        access.IsAdmin = true;
        access.AccountId = admin.Id;
        current.AccountId = admin.Id;
        var restored = await service.RestoreAsync(graph.ProjectId, replaced.Id);
        Assert.Equal(KnowledgeStatus.Active, restored.Status);

        await using (var db = await factory.CreateDbContextAsync())
        {
            var actions = await db.KnowledgeEntryAudits
                .AsNoTracking()
                .Where(audit => audit.KnowledgeEntryId == replaced.Id)
                .Select(audit => audit.Action)
                .ToListAsync();
            Assert.Contains(KnowledgeAuditAction.Archived, actions);
            Assert.Contains(KnowledgeAuditAction.Restored, actions);
        }
    }

    [Fact]
    public async Task SupersedeWithReason_PersistsTheReasonOnTheAuditedSupersedeRow()
    {
        KnowledgeGraph graph;
        await using (var seed = Database.CreateDbContext())
        {
            graph = await KnowledgeTestSupport.SeedGraphAsync(seed);
        }

        var factory = Database.CreateFactory();
        var admin = await KnowledgeUiTestSupport.AddAccountAsync(factory, AccountRole.Admin, "Ui Supersede Admin");
        var proposer = await KnowledgeUiTestSupport.AddAccountAsync(factory, AccountRole.User, "Ui Supersede Proposer");
        await using (var seedMembership = await factory.CreateDbContextAsync())
        {
            seedMembership.ProjectMemberships.Add(new ProjectMembership
            {
                ProjectId = graph.ProjectId,
                AccountId = proposer.Id,
                CanReview = false
            });
            await seedMembership.SaveChangesAsync();
        }

        var access = new StubKnowledgeAccess
        {
            IsAdmin = false,
            CanReview = false,
            AccountId = proposer.Id
        };
        var current = new StubCurrentAccount(proposer.Id);
        var service = new KnowledgeCurationUiService(
            new KnowledgeCurationService(factory, TimeProvider.System),
            new KnowledgeAccessService(factory, access),
            factory,
            current);

        var oldEntry = await service.ProposeAsync(
            graph.ProjectId,
            KnowledgeScope.Project,
            roleId: null,
            "Old supersede target",
            "The old body.",
            ["old"]);
        var replacement = await service.ProposeAsync(
            graph.ProjectId,
            KnowledgeScope.Project,
            roleId: null,
            "Supersede replacement",
            "The replacement body.",
            ["new"]);

        access.IsAdmin = true;
        access.CanReview = true;
        access.AccountId = admin.Id;
        current.AccountId = admin.Id;
        var approvedOld = await service.ApproveAsync(graph.ProjectId, oldEntry.Entry.Id);
        var approvedReplacement = await service.ApproveAsync(graph.ProjectId, replacement.Entry.Id);

        await service.SupersedeAsync(
            graph.ProjectId,
            approvedOld.Id,
            approvedReplacement.Id,
            "The release process changed.");

        await using var db = await factory.CreateDbContextAsync();
        var supersededRow = await db.KnowledgeEntries
            .AsNoTracking()
            .Include(entry => entry.Audits)
            .SingleAsync(entry => entry.Id == approvedOld.Id);

        Assert.Equal(KnowledgeStatus.Superseded, supersededRow.Status);
        var audit = Assert.Single(
            supersededRow.Audits,
            row => row.Action == KnowledgeAuditAction.Superseded);
        Assert.Contains("The release process changed.", audit.Detail);
        Assert.Equal("Ui Supersede Admin", audit.Actor);
    }

    [Fact]
    public async Task ReviewerAuthor_SaveAndApproveProjectEntry_PersistsTheVersionAndAuditsTheReviewer()
    {
        KnowledgeGraph graph;
        await using (var seed = Database.CreateDbContext())
        {
            graph = await KnowledgeTestSupport.SeedGraphAsync(seed);
        }

        var factory = Database.CreateFactory();
        var reviewer = await KnowledgeUiTestSupport.AddAccountAsync(
            factory,
            AccountRole.User,
            "Ui Reviewer Author");
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.ProjectMemberships.Add(new ProjectMembership
            {
                ProjectId = graph.ProjectId,
                AccountId = reviewer.Id,
                CanReview = true
            });
            await db.SaveChangesAsync();
        }

        var access = new StubKnowledgeAccess
        {
            IsAdmin = false,
            CanReview = true,
            AccountId = reviewer.Id
        };
        var current = new StubCurrentAccount(reviewer.Id);
        var service = new KnowledgeCurationUiService(
            new KnowledgeCurationService(factory, TimeProvider.System),
            new KnowledgeAccessService(factory, access),
            factory,
            current);

        // The editor's Save and approve control is driven by this server-side decision. A reviewer
        // author is offered it and the intended path succeeds instead of failing with Forbidden.
        var decision = await service.GetAccessAsync(graph.ProjectId);
        Assert.True(decision.CanDecideProposal(KnowledgeScope.Project, "Ui Reviewer Author"));

        var approved = await service.SaveAndApproveAsync(
            graph.ProjectId,
            KnowledgeScope.Project,
            roleId: null,
            "Reviewer authored runbook",
            "A reviewer may approve their own project entry.",
            ["reviewer"]);

        Assert.Equal(KnowledgeStatus.Active, approved.Status);
        Assert.Equal("Ui Reviewer Author", approved.ApprovedBy);

        await using (var db = await factory.CreateDbContextAsync())
        {
            var row = await db.KnowledgeEntries
                .AsNoTracking()
                .Include(entry => entry.Audits)
                .Include(entry => entry.Versions)
                .SingleAsync(entry => entry.Id == approved.Id);

            Assert.Equal(KnowledgeStatus.Active, row.Status);
            Assert.Equal("Ui Reviewer Author", row.ApprovedBy);
            Assert.Contains(row.Audits, audit =>
                audit.Action == KnowledgeAuditAction.Approved && audit.Actor == "Ui Reviewer Author");
            Assert.Contains(row.Versions, version => version.Kind == KnowledgeVersionKind.Created);
            Assert.Contains(row.Versions, version => version.Kind == KnowledgeVersionKind.Approved);
        }
    }

    [Fact]
    public async Task MemberWithoutReviewCannotSeeProposalsAsDecidable_AndReviewerCanDecideRoleKnowledge()
    {
        KnowledgeGraph graph;
        await using (var seed = Database.CreateDbContext())
        {
            graph = await KnowledgeTestSupport.SeedGraphAsync(seed);
        }

        var factory = Database.CreateFactory();
        var reviewer = await KnowledgeUiTestSupport.AddAccountAsync(factory, AccountRole.User, "Ui Reviewer");
        var member = await KnowledgeUiTestSupport.AddAccountAsync(factory, AccountRole.User, "Ui Plain Member");
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.ProjectMemberships.AddRange(
                new ProjectMembership { ProjectId = graph.ProjectId, AccountId = reviewer.Id, CanReview = true },
                new ProjectMembership { ProjectId = graph.ProjectId, AccountId = member.Id, CanReview = false });
            await db.SaveChangesAsync();
        }

        var access = new StubKnowledgeAccess
        {
            IsAdmin = false,
            CanReview = false,
            AccountId = member.Id
        };
        var current = new StubCurrentAccount(member.Id);
        var curation = new KnowledgeCurationService(factory, TimeProvider.System);
        var service = new KnowledgeCurationUiService(
            curation,
            new KnowledgeAccessService(factory, access),
            factory,
            current);

        var proposal = await service.ProposeAsync(
            graph.ProjectId,
            KnowledgeScope.Role,
            graph.BuilderRoleId,
            "Role release checklist",
            "The role guideline waits for the reviewer.",
            ["role"]);

        await Assert.ThrowsAsync<KnowledgeAccessDeniedException>(
            () => service.ApproveAsync(graph.ProjectId, proposal.Entry.Id));

        access.CanReview = true;
        access.AccountId = reviewer.Id;
        current.AccountId = reviewer.Id;
        var approved = await service.ApproveAsync(graph.ProjectId, proposal.Entry.Id);
        Assert.Equal(KnowledgeStatus.Active, approved.Status);

        // The reviewer of this project owns the decision; an admin-only archive is still refused.
        await Assert.ThrowsAsync<KnowledgeAccessDeniedException>(
            () => service.ArchiveAsync(graph.ProjectId, approved.Id));
    }
}
