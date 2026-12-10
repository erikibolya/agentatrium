using AgentAtrium.Core.Domain;
using System.Globalization;

namespace AgentAtrium.Web.Models;

/// <summary>
/// The server-side capabilities for one project knowledge surface. The page renders from this
/// decision; every command re-checks it in <see cref="Services.KnowledgeCurationUiService"/> before
/// it reaches the curation service, so hiding a button is never the only defence.
/// </summary>
public sealed record KnowledgeAccess(
    bool CanRead,
    bool IsAdmin,
    bool CanReview,
    bool ProjectArchived,
    string? DeniedCode = null,
    string? ActorName = null,
    Guid? ActorAccountId = null)
{
    public static KnowledgeAccess Denied(string code) => new(false, false, false, false, code);

    public static KnowledgeAccess ReadOnly(
        bool isAdmin,
        bool canReview,
        bool projectArchived,
        string? actorName = null,
        Guid? actorAccountId = null) =>
        new(true, isAdmin, canReview, projectArchived, null, actorName, actorAccountId);

    /// <summary>Members, reviewers and admins may propose while the project is writable.</summary>
    public bool CanCreate => CanRead && !ProjectArchived;

    /// <summary>Reviewers and admins decide proposals while the project is writable.</summary>
    public bool CanDecide => CanRead && !ProjectArchived && CanReview;

    /// <summary>Pin and review confirmation are reviewer capabilities, not destructive.</summary>
    public bool CanCurate => CanRead && !ProjectArchived && CanReview;

    /// <summary>Archive, restore and supersede are administrator-only destructive actions.</summary>
    public bool CanAdminister => CanRead && !ProjectArchived && IsAdmin;

    /// <summary>
    /// Project-scope approval refuses the author (the curation service enforces the same rule), so
    /// the page hides the decision for that proposal even when the account can review.
    /// </summary>
    public bool CanDecideProposal(KnowledgeScope scope, string? author) =>
        CanDecide &&
        !(scope == KnowledgeScope.Project &&
          !string.IsNullOrEmpty(author) &&
          string.Equals(author, ActorName, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Filters and paging for the project, role and inbox lists. Values mirror the URL.</summary>
public sealed record KnowledgeQuery(
    string? Search = null,
    string Status = "approved",
    string Scope = "all",
    Guid? RoleId = null,
    string Sort = "default",
    int Page = 1,
    int PageSize = 20)
{
    public KnowledgeQuery Normalize(bool inbox)
    {
        var status = string.IsNullOrWhiteSpace(Status)
            ? (inbox ? "pending" : "approved")
            : Status.Trim().ToLowerInvariant();
        var scope = string.IsNullOrWhiteSpace(Scope) ? "all" : Scope.Trim().ToLowerInvariant();
        var sort = string.IsNullOrWhiteSpace(Sort)
            ? (inbox ? "oldest" : "default")
            : Sort.Trim().ToLowerInvariant();
        var page = Page < 1 ? 1 : Page;
        var search = Search?.Trim() ?? string.Empty;
        if (search.Length > 200)
        {
            search = search[..200];
        }

        return this with
        {
            Search = search,
            Status = status,
            Scope = scope,
            Sort = sort,
            Page = page
        };
    }

    public bool HasFilters =>
        !string.IsNullOrEmpty(Search) ||
        (Status is not "approved" && Status is not "pending") ||
        Scope != "all" ||
        RoleId is not null ||
        (Sort is not "default" && Sort is not "oldest");
}

/// <summary>Counts shown above the project and role lists.</summary>
public sealed record KnowledgeStats(int Approved, int ReviewDue, int Pinned, int Pending);

/// <summary>Counts shown above the proposal inbox.</summary>
public sealed record KnowledgeInboxStats(int Pending, int NewEntries, int Edits, int Stale);

/// <summary>One project row as the knowledge pages need it.</summary>
public sealed record KnowledgeProject(Guid Id, string Name, bool IsArchived);

/// <summary>One entry or proposal row, shaped for the list card and the detail page.</summary>
public sealed record KnowledgeEntryView(
    Guid Id,
    Guid ProjectId,
    KnowledgeScope Scope,
    Guid? RoleId,
    string? RoleName,
    string Title,
    string Body,
    string Excerpt,
    KnowledgeStatus Status,
    bool IsRejected,
    bool IsStale,
    bool Pinned,
    IReadOnlyList<string> Tags,
    KnowledgeSourceKind SourceKind,
    Guid? SourceTaskId,
    string? SourceTaskTitle,
    Guid? SourceRunId,
    int Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ReviewAfter,
    string Author,
    string? ApprovedBy,
    DateTimeOffset? ApprovedAt,
    Guid? SupersededById,
    string? SupersededByTitle,
    Guid? RevisionOfEntryId,
    string? RevisionOfTitle)
{
    public bool IsProposal => Status == KnowledgeStatus.Proposed;

    public bool IsArchived => Status == KnowledgeStatus.Archived;

    public bool IsSuperseded => Status == KnowledgeStatus.Superseded;

    public bool IsApproved => Status == KnowledgeStatus.Active;

    /// <summary>The read-only status label used by chips and rows.</summary>
    public string DisplayStatus =>
        Status switch
        {
            KnowledgeStatus.Archived => "archived",
            KnowledgeStatus.Superseded => "superseded",
            KnowledgeStatus.Proposed => "pending",
            KnowledgeStatus.Rejected => "rejected",
            _ => IsStale ? "review-due" : "approved"
        };

    public string ScopeValue => Scope == KnowledgeScope.Role ? "role" : "project";
}

/// <summary>One immutable approved version in the entry history.</summary>
public sealed record KnowledgeVersionView(
    int Version,
    string Kind,
    string Title,
    string Body,
    IReadOnlyList<string> Tags,
    string Author,
    DateTimeOffset CreatedAt);

/// <summary>One audited curation event, rendered in the proposal history and entry audit trail.</summary>
public sealed record KnowledgeAuditView(
    string Action,
    string Actor,
    string? Detail,
    Guid? RelatedEntryId,
    DateTimeOffset CreatedAt);

/// <summary>One proposal row linked to an entry, newest first.</summary>
public sealed record KnowledgeProposalView(
    Guid Id,
    string Title,
    KnowledgeStatus Status,
    bool IsRejected,
    bool IsStale,
    string Author,
    DateTimeOffset SubmittedAt,
    DateTimeOffset? DecidedAt,
    string? DecisionNote,
    Guid? CreatedEntryId);

/// <summary>A page of list rows plus the unfiltered workload counts.</summary>
public sealed record KnowledgeListResult(
    IReadOnlyList<KnowledgeEntryView> Items,
    int Total,
    int Page,
    int PageCount,
    KnowledgeStats Stats)
{
    public static KnowledgeListResult Empty(KnowledgeStats stats) =>
        new([], 0, 1, 1, stats);
}

/// <summary>A page of the proposal inbox plus the project-wide inbox counts.</summary>
public sealed record KnowledgeInboxResult(
    IReadOnlyList<KnowledgeEntryView> Items,
    int Total,
    int Page,
    int PageCount,
    KnowledgeInboxStats Stats)
{
    public static KnowledgeInboxResult Empty(KnowledgeInboxStats stats) =>
        new([], 0, 1, 1, stats);
}

/// <summary>The entry detail: current row, the selected (possibly historical) version, versions,
/// proposal history and the audit trail.</summary>
public sealed record KnowledgeEntryDetail(
    KnowledgeEntryView Entry,
    KnowledgeVersionView? SelectedVersion,
    int? SelectedVersionNumber,
    IReadOnlyList<KnowledgeVersionView> Versions,
    IReadOnlyList<KnowledgeProposalView> Proposals,
    IReadOnlyList<KnowledgeAuditView> Audits,
    KnowledgeEntryView? Successor,
    KnowledgeEntryView? Predecessor,
    DateTimeOffset? LastReviewedAt,
    string? LastReviewedBy);

/// <summary>A role in the project role library with its knowledge counts.</summary>
public sealed record KnowledgeRoleOption(
    Guid Id,
    string Name,
    string DisplayName,
    int AgentCount,
    int Approved,
    int Pending);

/// <summary>One candidate successor entry for the supersede dialog.</summary>
public sealed record KnowledgeSuccessorOption(Guid Id, string Title, int Version);

/// <summary>One task option for the editor's source field.</summary>
public sealed record KnowledgeTaskOption(Guid Id, string Title, string Status, int Priority);

/// <summary>One run option for the editor's source field.</summary>
public sealed record KnowledgeRunOption(Guid Id, Guid TaskId, string Label);

/// <summary>The editor's submit payload; the page passes it to the curation UI service.</summary>
public sealed record KnowledgeEditorRequest(
    string Title,
    string Body,
    IReadOnlyList<string> Tags,
    KnowledgeScope Scope,
    Guid? RoleId,
    KnowledgeSourceKind SourceKind,
    Guid? SourceTaskId,
    Guid? SourceRunId,
    DateTimeOffset? ReviewAfter);

/// <summary>A compact entry row used by the board task card.</summary>
public sealed record KnowledgeTaskEntry(Guid Id, string Title);

/// <summary>The board task card content: up to three approved entries and the total count.</summary>
public sealed record KnowledgeTaskKnowledge(int Total, IReadOnlyList<KnowledgeTaskEntry> Entries);

/// <summary>Deterministic date formatting shared by the knowledge pages and their tests.</summary>
public static class KnowledgeDisplay
{
    public static string Date(DateTimeOffset? value) =>
        value is { } stamp
            ? stamp.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : string.Empty;

    public static string Timestamp(DateTimeOffset? value) =>
        value is { } stamp
            ? stamp.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)
            : string.Empty;

    public static string Text(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "—" : value;
}
