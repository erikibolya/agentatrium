using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Web.Services;

/// <summary>
/// The only write path the knowledge pages use. Every command resolves the server-side access
/// decision first and refuses before it reaches <see cref="IKnowledgeCurationService"/>, so a
/// forged call cannot archive, approve or supersede anything even when the UI never rendered the
/// button. Archive, restore and supersede are administrator-only; pin, review and decisions are
/// reviewer/admin; creating a proposal is open to every project member.
/// </summary>
public sealed class KnowledgeCurationUiService(
    IKnowledgeCurationService curation,
    KnowledgeAccessService accessService,
    IDbContextFactory<AtriumDbContext> factory,
    ICurrentAccount? currentAccount = null)
{
    public Task<KnowledgeAccess> GetAccessAsync(
        Guid projectId,
        CancellationToken cancellationToken = default) =>
        accessService.GetAsync(projectId, cancellationToken);

    public async Task<KnowledgeProposeResult> ProposeAsync(
        Guid projectId,
        KnowledgeScope scope,
        Guid? roleId,
        string title,
        string body,
        IReadOnlyList<string> tags,
        KnowledgeSourceKind sourceKind = KnowledgeSourceKind.Manual,
        Guid? sourceTaskId = null,
        Guid? sourceRunId = null,
        DateTimeOffset? reviewAfter = null,
        Guid? revisionOfEntryId = null,
        CancellationToken cancellationToken = default)
    {
        var access = await RequireCreateAsync(projectId, cancellationToken);
        var actor = await ResolveActorAsync(access, cancellationToken);
        return await curation.ProposeAsync(
            new KnowledgeProposeRequest
            {
                ProjectId = projectId,
                Scope = scope,
                RoleId = scope == KnowledgeScope.Role ? roleId : null,
                Title = title,
                Body = body,
                Tags = tags,
                SourceKind = sourceKind,
                SourceTaskId = sourceTaskId,
                SourceRunId = sourceRunId,
                ReviewAfter = reviewAfter,
                RevisionOfEntryId = revisionOfEntryId,
                Actor = actor
            },
            cancellationToken);
    }

    /// <summary>
    /// Proposes and approves in one user action. The access check runs once for the proposal and
    /// once more for the decision; an editor opened by a demoted reviewer cannot save and approve.
    /// </summary>
    public async Task<KnowledgeEntry> SaveAndApproveAsync(
        Guid projectId,
        KnowledgeScope scope,
        Guid? roleId,
        string title,
        string body,
        IReadOnlyList<string> tags,
        KnowledgeSourceKind sourceKind = KnowledgeSourceKind.Manual,
        Guid? sourceTaskId = null,
        Guid? sourceRunId = null,
        DateTimeOffset? reviewAfter = null,
        Guid? revisionOfEntryId = null,
        CancellationToken cancellationToken = default)
    {
        var proposed = await ProposeAsync(
            projectId,
            scope,
            roleId,
            title,
            body,
            tags,
            sourceKind,
            sourceTaskId,
            sourceRunId,
            reviewAfter,
            revisionOfEntryId,
            cancellationToken);
        return await ApproveAsync(projectId, proposed.Entry.Id, cancellationToken);
    }

    public async Task<KnowledgeEntry> ApproveAsync(
        Guid projectId,
        Guid proposalId,
        CancellationToken cancellationToken = default)
    {
        var access = await RequireDecisionAsync(projectId, proposalId, cancellationToken);
        var actor = await ResolveActorAsync(access, cancellationToken);
        return await curation.ApproveAsync(projectId, proposalId, actor, cancellationToken);
    }

    public async Task<KnowledgeEntry> RejectAsync(
        Guid projectId,
        Guid proposalId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        var trimmed = (reason ?? string.Empty).Trim();
        if (trimmed.Length is < 3 or > 500)
        {
            throw new KnowledgeValidationException(
                "Enter a reason of 3–500 characters.");
        }

        var access = await RequireDecisionAsync(projectId, proposalId, cancellationToken);
        var actor = await ResolveActorAsync(access, cancellationToken);
        return await curation.RejectAsync(projectId, proposalId, actor, trimmed, cancellationToken);
    }

    public async Task<KnowledgeEntry> PinAsync(
        Guid projectId,
        Guid entryId,
        bool pinned,
        CancellationToken cancellationToken = default)
    {
        var access = await accessService.GetAsync(projectId, cancellationToken);
        RequireRead(access);
        if (!access.CanCurate)
        {
            throw new KnowledgeAccessDeniedException(
                "Only a reviewer or administrator can pin knowledge.");
        }

        var actor = await ResolveActorAsync(access, cancellationToken);
        return await curation.PinAsync(projectId, entryId, pinned, actor, cancellationToken);
    }

    public async Task<KnowledgeEntry> ConfirmReviewAsync(
        Guid projectId,
        Guid entryId,
        DateTimeOffset? reviewAfter,
        string? note,
        CancellationToken cancellationToken = default)
    {
        var access = await accessService.GetAsync(projectId, cancellationToken);
        RequireRead(access);
        if (!access.CanCurate)
        {
            throw new KnowledgeAccessDeniedException(
                "Only a reviewer or administrator can confirm a review.");
        }

        var actor = await ResolveActorAsync(access, cancellationToken);
        return await curation.ConfirmReviewAsync(
            projectId,
            entryId,
            reviewAfter,
            note,
            actor,
            cancellationToken);
    }

    public async Task<KnowledgeEntry> ArchiveAsync(
        Guid projectId,
        Guid entryId,
        CancellationToken cancellationToken = default)
    {
        var access = await RequireAdminAsync(projectId, cancellationToken);
        var actor = await ResolveActorAsync(access, cancellationToken);
        return await curation.ArchiveAsync(projectId, entryId, actor, cancellationToken);
    }

    public async Task<KnowledgeEntry> RestoreAsync(
        Guid projectId,
        Guid entryId,
        CancellationToken cancellationToken = default)
    {
        var access = await RequireAdminAsync(projectId, cancellationToken);
        var actor = await ResolveActorAsync(access, cancellationToken);
        return await curation.RestoreAsync(projectId, entryId, actor, cancellationToken);
    }

    public async Task<KnowledgeEntry> SupersedeAsync(
        Guid projectId,
        Guid entryId,
        Guid successorEntryId,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        var access = await RequireAdminAsync(projectId, cancellationToken);
        var actor = await ResolveActorAsync(access, cancellationToken);
        return await curation.SupersedeAsync(
            projectId,
            entryId,
            successorEntryId,
            actor,
            reason,
            cancellationToken);
    }

    /// <summary>Updates a submitted proposal. The submitter or an administrator may edit it.</summary>
    public async Task<KnowledgeEntry> UpdateProposalAsync(
        Guid projectId,
        Guid proposalId,
        string title,
        string body,
        IReadOnlyList<string> tags,
        DateTimeOffset? reviewAfter,
        CancellationToken cancellationToken = default)
    {
        var access = await accessService.GetAsync(projectId, cancellationToken);
        RequireRead(access);
        if (!access.CanCreate)
        {
            throw new KnowledgeAccessDeniedException(
                "This project is read-only for knowledge.");
        }

        var proposal = await curation.GetAsync(projectId, proposalId, cancellationToken)
            ?? throw new KnowledgeNotFoundException($"Proposal {proposalId} was not found.");
        if (proposal.Status != KnowledgeStatus.Proposed)
        {
            throw new KnowledgeConflictException("Only a submitted proposal can be edited.");
        }

        var isAuthor = !string.IsNullOrEmpty(access.ActorName) &&
                       string.Equals(proposal.Author, access.ActorName, StringComparison.OrdinalIgnoreCase);
        if (!access.IsAdmin && !isAuthor)
        {
            throw new KnowledgeAccessDeniedException(
                "Only the proposer or an administrator can edit this proposal.");
        }

        var actor = await ResolveActorAsync(access, cancellationToken);
        return await curation.EditAsync(
            new KnowledgeEditRequest
            {
                ProjectId = projectId,
                EntryId = proposalId,
                Title = title,
                Body = body,
                Tags = tags,
                ReviewAfter = reviewAfter,
                Actor = actor
            },
            cancellationToken);
    }

    private async Task<KnowledgeAccess> RequireCreateAsync(
        Guid projectId,
        CancellationToken cancellationToken)
    {
        var access = await accessService.GetAsync(projectId, cancellationToken);
        RequireRead(access);
        if (!access.CanCreate)
        {
            throw new KnowledgeAccessDeniedException(
                "Knowledge is read-only for this project.");
        }

        return access;
    }

    private async Task<KnowledgeAccess> RequireDecisionAsync(
        Guid projectId,
        Guid proposalId,
        CancellationToken cancellationToken)
    {
        var access = await accessService.GetAsync(projectId, cancellationToken);
        RequireRead(access);
        if (!access.CanDecide)
        {
            throw new KnowledgeAccessDeniedException(
                "Only a reviewer or administrator can decide proposals.");
        }

        var proposal = await curation.GetAsync(projectId, proposalId, cancellationToken)
            ?? throw new KnowledgeNotFoundException($"Proposal {proposalId} was not found.");
        if (!access.CanDecideProposal(proposal.Scope, proposal.Author))
        {
            throw new KnowledgeAccessDeniedException(
                "The author of a project knowledge entry cannot decide it.");
        }

        return access;
    }

    private async Task<KnowledgeAccess> RequireAdminAsync(
        Guid projectId,
        CancellationToken cancellationToken)
    {
        var access = await accessService.GetAsync(projectId, cancellationToken);
        RequireRead(access);
        if (!access.CanAdminister)
        {
            throw new KnowledgeAccessDeniedException(
                "Only an administrator can archive, restore or supersede knowledge.");
        }

        return access;
    }

    private static void RequireRead(KnowledgeAccess access)
    {
        if (!access.CanRead)
        {
            throw access.DeniedCode switch
            {
                "knowledge.project_not_found" => new KnowledgeNotFoundException(
                    "The knowledge project was not found."),
                _ => new KnowledgeAccessDeniedException(
                    "You do not have access to this project.")
            };
        }
    }

    private async Task<KnowledgeActor> ResolveActorAsync(
        KnowledgeAccess access,
        CancellationToken cancellationToken)
    {
        if (currentAccount is not null)
        {
            var identity = await currentAccount.GetAsync(cancellationToken);
            if (identity is null || identity.IsMachine)
            {
                throw new KnowledgeAccessDeniedException(
                    "Knowledge writes require an authenticated human account.");
            }

            if (identity.AccountId is { } accountId)
            {
                await using var db = await factory.CreateDbContextAsync(cancellationToken);
                var name = await db.Accounts
                    .AsNoTracking()
                    .Where(row => row.Id == accountId)
                    .Select(row => row.DisplayName)
                    .SingleOrDefaultAsync(cancellationToken);
                return new KnowledgeActor(name ?? access.ActorName ?? "web", accountId);
            }
        }

        return new KnowledgeActor(
            string.IsNullOrWhiteSpace(access.ActorName) ? "web" : access.ActorName,
            access.ActorAccountId);
    }
}
