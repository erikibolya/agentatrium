# Knowledge curation UI — project knowledge, role knowledge, proposals and citations

Status: **design contract with a pragmatic implemented subset**. The project knowledge page
(`/knowledge/{projectId}`) implements the four guideline tabs (Project, Programmer, Reviewer,
Orchestrator), the active document card with author/time/source/citation count, human edit and
disable, a recent-revision list and a read-only proposal list. The richer routes, filters,
pagination, proposal inbox decisions and Markdown renderer described below remain the target
contract. See `docs/KNOWLEDGE.md` §6.4 and §16 for the exact current boundary.

Cross-references:

- `docs/UI_POLISH.md` — palette, type scale, card language, 64 px header and navigation contract.
- `docs/BOARD_TABS.md` and `docs/BOARD_PRIORITY_SEARCH.md` — board tabs, ordering and search
  conventions that the board entry points must not break.
- `docs/PROJECT_ACCESS.md` — account roles, project membership, `CanReview`, 403/404 rules.
- `docs/LOCALIZATION.md` — the `AtriumText`/`UiText` catalog and the EN/CS parity test.
- `docs/TESTING.md` — the test inventory that gains the rows listed in §19.
- `docs/AUTONOMY.md` — the proposal/decision vocabulary already used by autonomy sessions.

The palette, typography, rounded cards and the one fixed header are inherited unchanged from
`UI_POLISH.md`. This document adds no second design system.

---

## 0. Decisions at a glance

These decisions are normative. "Not specified" is not an option for the implementer.

| Question | Decision |
| --- | --- |
| Knowledge scopes | `Project` and `Role`. Both are owned by a project. Role knowledge is **per project and per role**, not global: the same global role in two projects has two independent knowledge sets. |
| Entry visibility | Any account that can read the project can read its knowledge, its proposals and its citations. A non-member or unknown project gets **404**, never a confirmation that the project exists. |
| What is injected | Only `Approved` entries. `Archived` and `Superseded` entries stay readable and citable historically but are never injected into new runs. Stale approved entries stay injected until a human acts. |
| Proposal model | A **proposal** is a first-class row, separate from an approved entry. A proposal is either a *new entry* or an *edit of an existing entry*. The inbox is the single queue for both. |
| Entry model | An entry has approved content plus immutable `KnowledgeVersion` snapshots. It is `Approved`, `Archived` or `Superseded`. It is never `Proposed` or `Rejected`; those are proposal states. |
| Project approval | A **human reviewer** (`CanReview` on the project) or an **Admin**. Never an agent principal; never a member without `CanReview`. |
| Role approval | A **human reviewer** (`CanReview` on the project) or an **Admin**. Never an agent principal; never a member without `CanReview`. Because role knowledge is project-scoped, a reviewer of another project cannot decide it. |
| Agent self-approval | An agent principal can never approve or reject any proposal. There is no auto-approval path for project-scope proposals. Only a human reviewer or Admin decides. |
| Human self-approval | A human reviewer may approve their own proposal; an Admin may approve any proposal. Four-eyes is not required by this spec. |
| Pin | A non-destructive curation flag. Admin and reviewers may pin/unpin. Only `Approved` entries can be pinned. |
| Archive | Admin only. Reversible. A destructive-looking action that requires a typed-title confirmation. |
| Restore | Admin only. Reversible; returns an archived entry to `Approved`. |
| Supersede | Admin only. Reversible only by audit, not by a button: the old entry stays `Superseded` forever. Requires an approved successor in the same scope. Requires a typed-title confirmation. |
| Permanent delete | **Not offered in the UI.** Rejected proposals, archived entries and superseded entries stay in history. A database administrator may delete rows outside the product; the product never promises it. |
| ReviewAfter | A UTC date, not a status. A stale entry is `Approved` with `ReviewAfter <= today`. No background job changes the status. A human confirms the review or proposes an edit. |
| Scope/role changes | Immutable after approval. To move knowledge to another scope or role, create a new entry and supersede the old one. |
| Markdown | Sanitized server-side render. Raw HTML is escaped as text; images and embedded content are not rendered. No `MarkupString` of unsanitized input. |
| Search/filter state | URL query parameters, so a filtered view is shareable and survives reload. Server-side filtering and pagination; the UI never filters a partial page. |
| Page size | 20 entries or 20 proposals per page. |
| Live refresh | No polling on knowledge pages. Re-read after a mutation and on an explicit Refresh. The board keeps its existing 3 s snapshot loop. |
| Entry points | ProjectSettings role rows, the board header + selected-task card, the run detail citations block, and a new `Knowledge` primary nav item. |
| Citations | A citation is a snapshot of the entry id, version, marker and title at injection time. Later edits, archives or supersedes do not rewrite the run. |
| Global navigation | Add `Knowledge` after `Runs` in `AppNavigation`. Update `UI_POLISH.md` §Navigation and `UiPolishContractTests` in the implementation task. |

### 0.1 User decisions carried into this spec

The goal and the user decisions map to this document as follows. Every row is normative.

| User decision | Where it is specified |
| --- | --- |
| Project knowledge is curated per project | §2.1, §4 |
| Role knowledge is curated per role with a role selector | §2.1, §5 |
| The proposal inbox is the single place for new entries and edits | §2.2, §6 |
| Project-scope approval is human/Admin only | §2.4, §8.3 |
| Role approval is reviewer/Admin | §2.4, §8.3 |
| Agents cannot self-approve project entries | §2.4, §8.3 |
| Destructive actions are Admin-only | §2.4, §10 |
| ReviewAfter is a human reminder, not an automatic status | §2.3, §7.4, §12.4 |
| Superseded entries stay in history | §2.2, §10.4, §7.6 |
| The run detail shows injected-knowledge citations | §13.3 |
| Every action is visible in the UI and mapped to a test id | §15, §18 |
| EN and CS copy comes from the `UiText` catalog | §14 |

### 0.2 Deliverables mapped to sections

| Deliverable | Section |
| --- | --- |
| Project knowledge page | §4 |
| Role knowledge page with role selector | §5 |
| Proposal inbox | §6 |
| Entry detail: Markdown body, source, version history | §7 |
| Proposal detail and decisions | §8 |
| Create and edit forms | §9 |
| Approve, reject, pin, archive, restore, supersede, confirm review and withdraw flows | §8.3, §10 |
| Search, filters (status, scope, role), sorting and pagination | §11 |
| Loading, empty, error, stale/ReviewAfter, superseded and archived-project states | §12 |
| ProjectSettings role rows, board and run detail entry points | §13 |
| Primary and local navigation | §3.3, §3.4 |
| Exact EN/CS copy and `UiText` keys | §14 |
| `data-testid` registry | §15 |
| Responsive layout | §16 |
| Focus, keyboard, ARIA and reduced motion | §17 |
| End-to-end requirement trace | §18 |

---

## 1. Scope and non-goals

### 1.1 In scope

- `/knowledge/{projectId}` — the project knowledge page.
- `/knowledge/{projectId}/roles/{roleId}` — the role knowledge page with a role selector.
- `/knowledge/{projectId}/proposals` — the proposal inbox.
- `/knowledge/{projectId}/proposals/{proposalId}` — proposal detail and decisions.
- `/knowledge/{projectId}/entries/{entryId}` — entry detail, markdown body, source and version
  history.
- Create and edit forms for entries and proposals.
- Approve, reject, pin, archive, restore, supersede, confirm-review and withdraw flows.
- Search and filters by status, scope and role.
- Loading, empty, error, stale (`ReviewAfter`) and superseded states.
- The ProjectSettings role-row entry point.
- The board header entry point and the selected-task knowledge card.
- The run detail injected-knowledge citations block.
- The `Knowledge` primary navigation item and the local knowledge section nav.
- The EN/CS catalog additions, test ids and focus behavior.

### 1.2 Out of scope

- Editing the stored `Role` library itself. Role rows still live in ProjectSettings.
- Agent-side prompt construction. The executor/injection service is a separate task; this spec
  consumes its persisted citations.
- Global search across projects.
- Bulk import/export, file attachments in knowledge bodies, images in Markdown.
- Permanent deletion, restore of superseded entries, or un-archive of a superseded entry.
- Real-time collaborative editing, comments or mentions.
- Localization into languages other than EN and CS.

---

## 2. Domain contract consumed by this UI

The UI must be built against one explicit model. The names below are the canonical names used in
this document; implementation types may add suffixes, but the fields, values and transitions must
match.

### 2.1 Entities

#### `KnowledgeEntry`

| Field | Type | Meaning |
| --- | --- | --- |
| `Id` | `Guid` | UUIDv7 row id. |
| `ProjectId` | `Guid` | Owner project. Always set, for both scopes. |
| `Scope` | `KnowledgeScope` | `Project` or `Role`. |
| `RoleId` | `Guid?` | Set when `Scope = Role`; null for project scope. References the global role library. |
| `Title` | `string` | Current approved title, 1–120 characters. |
| `BodyMarkdown` | `string` | Current approved body, 1–20,000 characters. |
| `Tags` | `string[]` | Normalized lowercase tags. |
| `Status` | `KnowledgeEntryStatus` | `Approved`, `Archived` or `Superseded`. |
| `Pinned` | `bool` | Only meaningful when `Status = Approved`. |
| `ReviewAfter` | `DateOnly?` | UTC date of the next human review. Null means no schedule. |
| `LastReviewedAt` | `DateTimeOffset?` | Last human review confirmation. |
| `LastReviewedByAccountId` | `Guid?` | Human who confirmed the last review. |
| `SourceKind` | `KnowledgeSourceKind` | `Manual`, `Task` or `Run`. |
| `SourceTaskId` | `Guid?` | Required for `Task` and `Run`; null for `Manual`. |
| `SourceRunId` | `Guid?` | Required for `Run`; null otherwise. |
| `CurrentVersion` | `int` | Starts at 1. Increments on every approved proposal. |
| `SupersededByEntryId` | `Guid?` | Set when `Status = Superseded`. |
| `SupersededAt` | `DateTimeOffset?` | When the supersede was recorded. |
| `SupersededByAccountId` | `Guid?` | Admin who superseded it. |
| `SupersededReason` | `string?` | Optional 0–500 characters. |
| `CreatedAt` / `UpdatedAt` | `DateTimeOffset` | Audit timestamps. |
| `CreatedByAccountId` / `CreatedByAgentId` | `Guid?` | One is set. |
| `ArchivedAt` / `ArchivedByAccountId` | `DateTimeOffset?` / `Guid?` | Set while archived. |

`IsStale` is computed, never stored: `Status == Approved && ReviewAfter is not null &&
ReviewAfter.Value <= UtcToday`.

`DisplayStatus` is computed for chips:

```text
if Status = Archived            -> "Archived"
if Status = Superseded          -> "Superseded"
if Status = Approved && IsStale -> "Approved" + "Review due"
if Status = Approved            -> "Approved"
```

#### `KnowledgeVersion`

Immutable snapshot written only when a proposal is approved.

| Field | Type | Meaning |
| --- | --- | --- |
| `Id` | `Guid` | Row id. |
| `EntryId` | `Guid` | Parent entry. |
| `Version` | `int` | 1-based, unique per entry. |
| `Title`, `BodyMarkdown`, `Tags` | same as entry | The approved snapshot. |
| `SourceKind`, `SourceTaskId`, `SourceRunId` | same as entry | The source at approval time. |
| `ReviewAfter` | `DateOnly?` | The review date at approval time. |
| `ApprovedAt` | `DateTimeOffset` | Approval time. |
| `ApprovedByAccountId` | `Guid?` | Human reviewer/Admin who approved. |
| `ProposalId` | `Guid` | Proposal that produced this version. |

A review confirmation updates the entry's `ReviewAfter` and `LastReviewedAt` but does **not**
create a version. The version's `ReviewAfter` remains the value at approval time. Version history
therefore answers "what was live then", and the audit timeline answers "when was it reviewed".

#### `KnowledgeProposal`

| Field | Type | Meaning |
| --- | --- | --- |
| `Id` | `Guid` | Row id. |
| `ProjectId` | `Guid` | Owner project. |
| `EntryId` | `Guid?` | Null for a new entry; set for an edit. |
| `BaseVersion` | `int?` | The entry version the edit was written against; null for a new entry. |
| `Scope` | `KnowledgeScope` | For a new entry; for an edit it must equal the entry scope. |
| `RoleId` | `Guid?` | For role scope. For an edit it must equal the entry role. |
| `Title`, `BodyMarkdown`, `Tags` | same as entry | Proposed content. |
| `SourceKind`, `SourceTaskId`, `SourceRunId`, `ReviewAfter` | same as entry | Proposed metadata. |
| `Status` | `KnowledgeProposalStatus` | `Submitted`, `Approved`, `Rejected` or `Withdrawn`. |
| `SubmittedByKind` | `KnowledgeActorKind` | `Human` or `Agent`. |
| `SubmittedByAccountId` / `SubmittedByAgentId` | `Guid?` | Exactly one is set. |
| `SubmittedAt` | `DateTimeOffset` | First submission. Editing a pending proposal keeps this value. |
| `UpdatedAt` | `DateTimeOffset` | Last content update. |
| `DecidedByAccountId` | `Guid?` | Human reviewer/Admin who decided. |
| `DecidedAt` | `DateTimeOffset?` | Decision time. |
| `DecisionNote` | `string?` | Optional approval note; required rejection reason 3–500 characters. |
| `CreatedEntryId` | `Guid?` | Set when a new-entry proposal is approved. |
| `CreatedVersion` | `int?` | Set when approved. |
| `IsStale` | computed | `EntryId != null && BaseVersion < entry.CurrentVersion`. |

`KnowledgeProposalStatus` has no `Draft`. A saved proposal is a submitted proposal. The only way to
avoid submitting is to close the editor without saving.

#### `KnowledgeCitation`

| Field | Type | Meaning |
| --- | --- | --- |
| `RunId` | `Guid` | The run that used the knowledge. |
| `EntryId` | `Guid` | The entry cited. |
| `EntryVersion` | `int` | The version used at injection time. |
| `Marker` | `string` | The prompt marker, for example `K1`. The UI renders `[K1]`. |
| `InjectedAt` | `DateTimeOffset` | When the prompt was assembled. |
| `TitleSnapshot` | `string` | The title at injection time. |
| `ScopeSnapshot` | `KnowledgeScope` | The scope at injection time. |
| `RoleNameSnapshot` | `string?` | The role display name at injection time, for role scope. |
| `ReviewAfterSnapshot` | `DateOnly?` | The review date at injection time. |
| `WasStaleAtInjection` | `bool` | Whether the entry was already stale when injected. |

`Run.KnowledgeCitationsRecorded` is a boolean set when a run starts. It lets the run detail
distinguish "no knowledge was injected" from "this run predates citation recording".

#### `KnowledgeAuditEvent`

One append-only row per curation event: `Created`, `ProposalSubmitted`, `ProposalUpdated`,
`ProposalApproved`, `ProposalRejected`, `ProposalWithdrawn`, `Pinned`, `Unpinned`,
`ReviewConfirmed`, `Archived`, `Restored`, `Superseded`. Fields: `Id`, `EntryId?`, `ProposalId?`,
`Type`, `ActorKind`, `ActorId`, `At`, `Note?`, `PayloadJson?`.

### 2.2 State machines

#### Entry

```text
Approved  --archive (Admin)-------------------------> Archived
Archived  --restore (Admin)-------------------------> Approved
Approved  --supersede (Admin, successor required)--> Superseded   (terminal)
```

Rules:

- Only `Approved` can be pinned, archived or superseded.
- Only `Archived` can be restored.
- `Superseded` has no outgoing transition. Its history is permanent.
- Archive, restore and supersede are audited with the human actor.
- An archived or superseded entry cannot be edited. An Admin must restore an archived entry first;
  a superseded entry is final and a new entry must be created instead.
- Archiving or superseding does not delete versions, proposals or citations.
- `Pinned` is preserved across archive/restore but is only displayed and ranked while `Approved`.

#### Proposal

```text
Submitted --approve (reviewer/Admin)--> Approved   (terminal)
Submitted --reject  (reviewer/Admin)--> Rejected   (terminal, reason required)
Submitted --withdraw (author/Admin)---> Withdrawn  (terminal)
Submitted --edit content-------------> Submitted   (same row, UpdatedAt moves)
```

Rules:

- Approving a new-entry proposal creates the entry and version 1 in one transaction.
- Approving an edit proposal applies the content, increments `CurrentVersion`, writes the version
  and marks the proposal `Approved` in one transaction.
- Approving an edit whose `BaseVersion` is no longer the current version returns **409**. The UI
  shows the stale-proposal banner and offers **Update proposal**, never a silent merge.
- Rejecting or withdrawing never changes the live entry. The proposal remains in history.
- A terminal proposal cannot be approved later. **Create new proposal** prefills a fresh proposal
  from it.
- A human reviewer may approve their own proposal; an agent principal may approve none.
- Editing a submitted proposal is allowed for the submitter or an Admin. Editing keeps
  `SubmittedAt` and moves `UpdatedAt`.

#### ReviewAfter

- `ReviewAfter` is a UTC date. The stale check uses the server's UTC date so every client agrees.
- The create/edit form prefills `ReviewAfter` with today + 90 days. The user can clear it or set
  another date.
- The form rejects a date earlier than today. An entry can still become stale later naturally.
- A stale entry is still `Approved`, still injected, and still appears under the default
  `approved` filter. It gains an amber `Review due` chip and banner.
- **Confirm review** (reviewer/Admin) records `LastReviewedAt` and optionally sets the next
  `ReviewAfter`. It does not create a version and does not change the body.
- No timer, supervisor or background job changes an entry because of `ReviewAfter`.

### 2.3 Injection and citation semantics

This section defines what the UI may claim; the executor owns the actual prompt assembly.

- Project-scope entries are eligible for every run in the project.
- Role-scope entries are eligible only for agents whose role id matches.
- Eligibility requires `Status = Approved`. Pinned approved entries are injected before unpinned
  entries within the same scope; the exact prompt order is the executor's contract.
- `Archived` and `Superseded` entries are never injected into new runs.
- A stale approved entry is still injected. The citation records `WasStaleAtInjection`.
- The executor writes one `KnowledgeCitation` per injected entry, with the marker, entry version
  and title snapshot. If the prompt omits an entry, there is no citation.
- A run that started before citation recording has `KnowledgeCitationsRecorded = false`.
- Citations survive entry edits, archive and supersede. The UI must never join only to the current
  entry and hide a historical citation because the entry moved.

### 2.4 Permissions

Actors:

| Actor | Definition |
| --- | --- |
| **Admin** | Global account role `Admin`. Sees every project. |
| **Reviewer** | An account with a `ProjectMemberships` row for this project and `CanReview = true`. |
| **Member** | An account with a membership row but `CanReview = false`. |
| **Agent principal** | A worker/agent token or MCP-style machine principal. Never a human web session. |
| **Non-member** | No membership row and not Admin. Treated as an unknown project. |
| **Anonymous** | No authenticated account; redirected to login. |

Capability matrix:

| Action | Admin | Reviewer | Member | Agent principal | Non-member |
| --- | --- | --- | --- | --- | --- |
| Read project knowledge, role knowledge, inbox, entry, proposal, citations | ✅ | ✅ | ✅ | ✅ read-only | ❌ 404 |
| Create a new-entry proposal | ✅ | ✅ | ✅ | ✅ (proposal only) | ❌ 404 |
| Edit own submitted proposal | ✅ | ✅ | ✅ | ✅ (own only) | ❌ 404 |
| Propose an edit to an approved entry | ✅ | ✅ | ✅ | ✅ (proposal only) | ❌ 404 |
| Approve/reject a **project-scope** proposal | ✅ | ✅ | ❌ 403 | ❌ 403 | ❌ 404 |
| Approve/reject a **role-scope** proposal | ✅ | ✅ | ❌ 403 | ❌ 403 | ❌ 404 |
| Pin/unpin an approved entry | ✅ | ✅ | ❌ hidden | ❌ hidden | ❌ 404 |
| Confirm a review (clear stale) | ✅ | ✅ | ❌ hidden | ❌ hidden | ❌ 404 |
| Archive / restore / supersede | ✅ | ❌ hidden | ❌ hidden | ❌ hidden | ❌ 404 |
| Permanently delete | not offered | not offered | not offered | not offered | not offered |

Rules that the server must enforce, not only the UI:

1. **Project scope approval is human/Admin only.** A human reviewer with `CanReview` or an Admin
   may decide. A member without `CanReview` gets 403. An agent principal gets 403, even if it
   authored the proposal or has an internal "reviewer" role. There is no auto-approval path for
   project-scope proposals. "Human/Admin" here means a human account that holds the project's
   review trust bit or is an Admin; it is not "any human member" and it is never an agent.
2. **Role scope approval is reviewer/Admin.** The reviewer must have `CanReview` on the project
   that owns the role knowledge. A reviewer of another project gets 404 for that project.
3. **Agents cannot self-approve project entries.** The API checks the principal kind before the
   author check. An agent that submits a project proposal and then calls approve/reject receives
   403 `knowledge.agent_cannot_decide`; the proposal stays `Submitted` for a human.
4. **Admin-only destructive actions.** Archive, restore and supersede are Admin-only. Reject is a
   review decision, not a destructive action, and is reviewer/Admin. Pin is non-destructive and
   reviewer/Admin.
5. **No permanent delete in the UI.** There is no delete button, no `DELETE` endpoint used by the
   UI, and no "delete forever" confirmation. History is preserved.
6. **Hidden is not security.** The UI hides controls by capability, but every command re-checks
   the actor and returns 403/404. A forged request never changes state.
7. **Project archived.** When the project is archived, knowledge is read-only for every actor,
   including Admin. The project must be restored first. This mirrors `docs/PROJECT_LIFECYCLE.md`.
8. **Anonymous.** The page redirects to `/login?returnUrl=...`; it never renders an empty list as
   if the project had no knowledge.

### 2.5 UI-facing API surface

The exact controllers are an implementation choice, but the UI needs these reads and commands.
All responses use `ProblemDetails` with a stable `code` for localized error mapping.

| Method | Path | Purpose |
| --- | --- | --- |
| `GET` | `/api/projects/{projectId}/knowledge?status=&scope=&role=&q=&sort=&page=` | Paged entry list plus stats. |
| `GET` | `/api/projects/{projectId}/knowledge/roles/{roleId}?status=&q=&sort=&page=` | Paged role knowledge list plus stats. |
| `GET` | `/api/projects/{projectId}/knowledge/roles` | Role summaries: `{roleId, roleName, approved, pending}` for ProjectSettings. |
| `GET` | `/api/projects/{projectId}/knowledge/entries/{entryId}?version=` | Entry, current version or a historical version, source, versions, proposal history. |
| `GET` | `/api/projects/{projectId}/knowledge/proposals?status=&scope=&role=&q=&sort=&page=` | Paged inbox plus counts. |
| `GET` | `/api/projects/{projectId}/knowledge/proposals/{proposalId}` | Proposal with current content for the diff. |
| `POST` | `/api/projects/{projectId}/knowledge/proposals` | Create a new-entry or edit proposal. `approveNow=true` is honoured only for a permitted reviewer/Admin and is atomic. |
| `PUT` | `/api/projects/{projectId}/knowledge/proposals/{proposalId}` | Update a submitted proposal (author/Admin), with `baseVersion`. |
| `POST` | `/api/projects/{projectId}/knowledge/proposals/{proposalId}/approve` | Approve; applies content and writes a version. |
| `POST` | `/api/projects/{projectId}/knowledge/proposals/{proposalId}/reject` | Reject with a reason. |
| `POST` | `/api/projects/{projectId}/knowledge/proposals/{proposalId}/withdraw` | Withdraw a submitted proposal. |
| `POST` | `/api/projects/{projectId}/knowledge/entries/{entryId}/pin` | `{ "pinned": true }` or `false`. |
| `POST` | `/api/projects/{projectId}/knowledge/entries/{entryId}/review` | `{ "reviewAfter": "yyyy-MM-dd" | null, "note": "..." }`. |
| `POST` | `/api/projects/{projectId}/knowledge/entries/{entryId}/archive` | Admin archive. |
| `POST` | `/api/projects/{projectId}/knowledge/entries/{entryId}/restore` | Admin restore. |
| `POST` | `/api/projects/{projectId}/knowledge/entries/{entryId}/supersede` | `{ "successorEntryId": "...", "reason": "..." }`. |
| `GET` | `/api/runs/{runId}/knowledge` | Citations for the run detail block. |
| `GET` | `/api/projects/{projectId}/tasks/{taskId}/knowledge?limit=3` | Board selected-task entries and counts. |

Error codes the UI maps:

| `code` | HTTP | UI copy |
| --- | --- | --- |
| `knowledge.project_not_found` | 404 | `Knowledge.ProjectNotFound` |
| `knowledge.entry_not_found` | 404 | `Knowledge.EntryNotFound` |
| `knowledge.proposal_not_found` | 404 | `Knowledge.ProposalNotFound` |
| `knowledge.role_not_found` | 404 | `Knowledge.RoleNotFound` |
| `knowledge.reviewer_required` | 403 | `Knowledge.ReviewerOnly` |
| `knowledge.admin_required` | 403 | `Knowledge.AdminOnly` |
| `knowledge.agent_cannot_decide` | 403 | `Knowledge.AgentNoDecision` |
| `knowledge.forbidden` | 403 | `Knowledge.Forbidden` |
| `knowledge.conflict` | 409 | `Knowledge.ConflictReload` |
| `knowledge.stale_proposal` | 409 | `Knowledge.StaleProposal` |
| `knowledge.invalid_transition` | 409 | `Knowledge.ActionFailed` |
| `knowledge.validation` | 400 | Field errors and `Knowledge.SaveFailed` |
| `knowledge.read_failed` | 500 | `Knowledge.LoadFailed` |

---

## 3. Routes, shell and visual language

### 3.1 Routes

| Route | Page |
| --- | --- |
| `/knowledge` | Project knowledge for the default project (same default rule as `/settings`). |
| `/knowledge/{ProjectId:guid}` | Project knowledge. |
| `/knowledge/{ProjectId:guid}/roles` | Role knowledge with the default role selected. |
| `/knowledge/{ProjectId:guid}/roles/{RoleId:guid}` | Role knowledge for one role. |
| `/knowledge/{ProjectId:guid}/proposals` | Proposal inbox. |
| `/knowledge/{ProjectId:guid}/proposals/{ProposalId:guid}` | Proposal detail and decision. |
| `/knowledge/{ProjectId:guid}/entries/{EntryId:guid}` | Entry detail. Optional `?version=N`. |

Route rules:

- The project id is in the path, like `/settings/{ProjectId:guid}`. The project switcher writes
  `/knowledge/{id}` and preserves the current section (project, role, inbox) where possible. If
  the selected project does not contain the current role, the role page falls back to the
  project's default role.
- `/knowledge` renders the default project without a redirect. The project switcher then navigates
  to `/knowledge/{id}`.
- A non-member project id returns the 404 panel, not an empty list and not a 403 confirmation.
- Unknown paths under a project render `NotFound` or the 404 panel.
- The entry detail route is deep-linkable. `?version=N` shows a historical version read-only.
- The version parameter is a positive integer. An unknown version shows the entry's not-found
  panel with a link back to the current entry.

Query parameters:

| Page | Parameters | Defaults |
| --- | --- | --- |
| Project knowledge | `q`, `status`, `scope`, `role`, `sort`, `page` | `status=approved`, `scope=all`, `sort=default`, `page=1` |
| Role knowledge | `q`, `status`, `sort`, `page` | `status=approved`, `sort=default`, `page=1`; scope is fixed to `role`, role is the route |
| Proposal inbox | `q`, `status`, `scope`, `role`, `sort`, `page` | `status=pending`, `scope=all`, `sort=oldest`, `page=1` |

Canonical values:

- Entry status: `all`, `approved`, `review-due`, `archived`, `superseded`.
- Inbox status: `pending`, `approved`, `rejected`, `withdrawn`, `all`.
- Scope: `all`, `project`, `role`.
- Entry sort: `default`, `review-due`, `updated`, `title`.
- Inbox sort: `oldest`, `newest`, `review-due`.
- `page` is 1-based. A page past the end clamps to the last page. A missing or unknown value falls
  back to the default; no error page.
- Query values are lowercase ASCII. Stored role identifiers and tags are never localized.

### 3.2 Shell

Every knowledge page uses the shared `AppHeader` with `Current="knowledge"` and the project id so
the project switcher stays on the same selection. The header remains the fixed 64 px row from
`UI_POLISH.md`; knowledge pages add no second header.

```razor
@* Shape, not final parameter names. *@
<AppHeader Current="knowledge" ProjectId="ProjectId" />

<main class="mx-auto w-full max-w-[1500px] flex-1 overflow-y-auto px-4 py-6 scrollbar-thin lg:px-6">
    <KnowledgeNav ProjectId="ProjectId" Section="@Section" PendingCount="@PendingCount" />
    @* page content *@
</main>
```

- The page root is `min-h-screen bg-[#0b1120] text-[#e2e8f0] antialiased`.
- The shell uses `AppHeader` on all knowledge pages. Do not build a knowledge-only header.
- `PageTitle` uses `Knowledge.ProjectPageTitle`, `Knowledge.RolePageTitle`,
  `Knowledge.InboxPageTitle`, `Knowledge.EntryPageTitle` or `Knowledge.ProposalPageTitle`.
- The main column is `max-w-[1500px]` on list pages and `max-w-[1200px]` on detail pages.
- The page heading is the first focus target on route load (`tabindex="-1"`), with a visible focus
  ring only for keyboard users.

### 3.3 Primary navigation

Add one item to `Components/Layout/AppNavigation.razor` after **Runs** and before the existing
Metrics link:

```razor
<a href="@KnowledgeHref"
   data-testid="nav-knowledge"
   aria-current="@(Current == "knowledge" ? "page" : null)"
   class="@ItemClass(Current == "knowledge")">@UiText.Nav.Knowledge</a>
```

`KnowledgeHref` carries `?project=` exactly like Board/Office/Runs. The active item uses the same
cyan tint and `aria-current="page"` as the other items. The anchors keep their real hrefs; there is
no in-place switch for Knowledge. The navigation row still scrolls horizontally below `md`.

Update `docs/UI_POLISH.md` §Navigation and `UiPolishContractTests` to include:

- `Knowledge` → `/knowledge` (with `?project=` when a project is selected).

The header height, order and project switcher position do not change.

### 3.4 Local knowledge navigation

Every knowledge page renders a section nav below the page heading. It switches sections, not tabs
inside one page, so it uses links and `aria-current="page"`, not `role="tablist"`.

```razor
<nav data-testid="knowledge-nav" aria-label="@UiText.Knowledge.NavAria"
     class="mt-4 flex flex-wrap items-center gap-1 rounded-2xl border border-[#334155] bg-[#0f172a] p-1">
    <a data-testid="knowledge-nav-project" href="@ProjectUrl"
       aria-current="@(IsProject ? "page" : null)" class="@NavItemClass(IsProject)">@UiText.Knowledge.NavProject</a>
    <a data-testid="knowledge-nav-roles" href="@RolesUrl"
       aria-current="@(IsRole ? "page" : null)" class="@NavItemClass(IsRole)">@UiText.Knowledge.NavRoles</a>
    <a data-testid="knowledge-nav-proposals" href="@InboxUrl"
       aria-current="@(IsInbox ? "page" : null)" class="@NavItemClass(IsInbox)">
        @UiText.Knowledge.NavInbox
        @if (PendingCount > 0)
        {
            <span data-testid="knowledge-nav-proposal-count" class="...">@PendingCount</span>
        }
    </a>
</nav>
```

- Selected item: cyan tint `bg-[#38bdf8]/15 text-[#7dd3fc]` with the inset cyan ring used by the
  primary nav.
- Unselected: muted text, hover raised.
- The pending count is a small mono badge. It is omitted when zero. If the count read fails, omit
  the badge; never block the nav.
- On the proposal detail and entry detail pages, the section nav still renders; the active section
  is **Proposal inbox** for a proposal and **Project knowledge** or **Role knowledge** for an
  entry, based on the entry scope.
- The role nav href goes to `/knowledge/{projectId}/roles` (the default-role route) unless the user
  is already on a role page, in which case it keeps that role id.

### 3.5 Palette, type and cards

Use the existing tokens. Do not add a new palette.

| Role | Token / hex | Use here |
| --- | --- | --- |
| App background | `#0b1120` | Page background. |
| Panel | `#111827` | Page sections, dialogs. |
| Card | `#172033` | Entry and proposal cards, metadata cards. |
| Raised | `#1e293b` | Hover, skeleton blocks. |
| Border | `#334155` | Cards, dialogs, inputs. |
| Soft border | `#243044` | Inner dividers. |
| Text | `#e2e8f0` | Titles and values. |
| Muted | `#94a3b8` | Metadata. |
| Faint | `#64748b` | Hints and disabled labels. |
| Cyan | `#38bdf8` | Selection, links, focus, project scope dot. |
| Pink | `#f472b6` | Superseded state, role scope dot. |
| Amber | `#fbbf24` | Review due, proposals, stale/conflict banners. |
| Lime | `#a3e635` | **Not used**; reserved for working/healthy. |
| Emerald | `#34d399` | Approved. |
| Danger | `#f87171` | Rejected, destructive actions, errors. |

Rules:

- Cards are `rounded-2xl` with a 1 px `#334155` border and `#172033` fill. Page sections are
  `rounded-2xl`/`rounded-3xl` with `#111827`.
- Section labels are mono, 10–11 px, uppercase, tracking `0.16–0.24em`, muted.
- Body copy is 13–14 px with `leading-6`; metadata is 11–12 px. Nothing readable is below 11 px,
  except the icon-only pin glyph which is decorative and has an accessible label.
- Buttons are 12 px, `rounded-xl`, and use the existing `.atrium-button` or the exact recipes in
  §3.6.
- Status is never conveyed by colour alone. Every chip includes text.
- Use `@media (prefers-reduced-motion: reduce)` to disable skeleton pulse and toast transitions.

### 3.6 Button and chip recipes

| Purpose | Classes |
| --- | --- |
| Primary (New entry, Submit) | `inline-flex items-center gap-2 rounded-xl border border-[#38bdf8]/40 bg-[#38bdf8]/10 px-3.5 py-2 text-[12px] font-semibold text-[#7dd3fc] transition hover:border-[#38bdf8]/70 hover:bg-[#38bdf8]/15` |
| Neutral (Open, Cancel) | `inline-flex items-center gap-2 rounded-xl border border-[#334155] bg-[#172033] px-3.5 py-2 text-[12px] font-medium text-[#cbd5e1] transition hover:border-[#475569] hover:text-white` |
| Quiet (Pin, Clear) | `inline-flex items-center gap-1.5 rounded-lg border border-transparent px-2 py-1 text-[11px] font-medium text-[#94a3b8] transition hover:border-[#334155] hover:bg-[#1e293b] hover:text-white` |
| Danger (Archive, Reject) | `inline-flex items-center gap-2 rounded-xl border border-[#f87171]/40 bg-[#f87171]/10 px-3.5 py-2 text-[12px] font-semibold text-[#fecaca] transition hover:border-[#f87171]/70 hover:bg-[#f87171]/15` |
| Danger confirm | Same as Danger, but disabled adds `disabled:cursor-not-allowed disabled:opacity-40`. |

Status chips:

| State | Classes | Label key |
| --- | --- | --- |
| Approved | `border-[#34d399]/30 bg-[#34d399]/10 text-[#a7f3d0]` | `Knowledge.StatusApproved` |
| Review due | `border-[#fbbf24]/30 bg-[#fbbf24]/10 text-[#fde68a]` | `Knowledge.StatusReviewDue` |
| Archived | `border-[#64748b]/40 bg-[#1e293b] text-[#cbd5e1]` | `Knowledge.StatusArchived` |
| Superseded | `border-[#f472b6]/30 bg-[#f472b6]/10 text-[#fbcfe8]` | `Knowledge.StatusSuperseded` |
| Pinned | `border-[#38bdf8]/30 bg-[#38bdf8]/10 text-[#7dd3fc]` | `Knowledge.StatusPinned` |
| Pending | `border-[#fbbf24]/30 bg-[#fbbf24]/10 text-[#fde68a]` | `Knowledge.StatusPending` |
| Rejected | `border-[#f87171]/30 bg-[#f87171]/10 text-[#fecaca]` | `Knowledge.StatusRejected` |
| Withdrawn | `border-[#64748b]/40 bg-[#1e293b] text-[#cbd5e1]` | `Knowledge.StatusWithdrawn` |
| Stale proposal | `border-[#f87171]/30 bg-[#f87171]/10 text-[#fecaca]` | `Knowledge.StatusStale` |

All chips are `rounded-full border px-2 py-0.5 font-mono text-[10px] font-semibold uppercase
tracking-[0.12em]`. A chip never truncates its label; wrap the row if needed.

Scope chip: neutral `border-[#334155] bg-[#0f172a] text-[#cbd5e1]`, with a 6 px dot:
cyan for `Project`, pink for `Role`. The role display name follows the dot for role scope.

### 3.7 Markdown body styles

Add a `.atrium-prose` component utility in `web/src/app.css` (no new dependency). Exact rules:

- `h1`/`h2`: 20–22 px, semibold, white, margin-top 1.25 rem.
- `h3`/`h4`: 15–16 px, semibold, `#e2e8f0`.
- `p`, `li`: 14 px, `line-height: 1.7`, `#cbd5e1`.
- `ul`: disc, `ol`: decimal, padding-left 1.25 rem; `li + li` margin-top 0.35 rem.
- `a`: `#7dd3fc`, underline, underline-offset 2 px, hover white, visible focus ring.
- `code`: mono 12 px, `#e2e8f0`, `bg-black/30`, border `#334155`, rounded 6 px, padding 0.1 rem
  0.3 rem.
- `pre`: `overflow-x:auto`, `bg-black/30`, border `#334155`, rounded 12 px, padding 0.75 rem;
  `pre code` removes its own background and border.
- `blockquote`: border-left 2 px cyan, padding-left 0.75 rem, muted text.
- `table`: full width, border-collapse; cells `border #334155`, padding 0.35 rem 0.5 rem; header
  muted uppercase mono 11 px.
- `hr`: border `#243044`.
- Images are not rendered. A Markdown image becomes a link whose text is the alt text.
- Raw HTML is escaped and shown as literal text, never interpreted.
- The renderer runs server-side and sanitizes links: only `http`, `https`, `mailto` and relative
  paths starting with `/` are allowed. `javascript:` and `data:` are rejected. External links get
  `target="_blank" rel="noopener noreferrer"`.
- Tables and code blocks scroll inside their own container on narrow screens; the page never
  scrolls horizontally.
- **Implementation choice:** add Markdig as the single Markdown dependency, use its `DisableHtml`
  extension, a custom link renderer that enforces the allowlist above, and do not enable its image
  renderer. This is the only new runtime dependency this UI needs; record the justification in the
  implementation PR. If the repository rejects the dependency, a small in-repo renderer for the
  same subset is acceptable only if it passes the same sanitization and rendering tests. Do not
  add a heavyweight editor or a second Markdown library.

---

## 4. Project knowledge page

Route: `/knowledge/{projectId}` (and `/knowledge` for the default project).

### 4.1 Page header

```text
[eyebrow]  Floor 01 / Knowledge
[h1]       Project knowledge
[context]  <project name> · Curated guidance injected into every run in this project.
           Only approved entries are used.
[actions]  [Proposal inbox (3)]  [New entry]
```

- Eyebrow uses `Knowledge.Floor`, mono cyan.
- H1 uses `Knowledge.ProjectHeading`; it is the route focus target.
- The context line uses the project name and `Knowledge.ProjectSubtitle`.
- `Proposal inbox` is a neutral button with the pending count, labelled with
  `Knowledge.OpenInbox`. It links to `/knowledge/{projectId}/proposals`;
  `data-testid="knowledge-open-inbox"`.
- `New entry` is the primary button, labelled with `Knowledge.NewEntry`;
  `data-testid="knowledge-new-entry"`.
- When the project is archived, replace the action group with a single disabled hint and show the
  archived banner from §12.6.

### 4.2 Stats strip

Four cards, `grid grid-cols-2 gap-3 lg:grid-cols-4`, same card language as the board stats.

| Card | Value | Test id |
| --- | --- | --- |
| Approved | Live approved entries (including stale) | `knowledge-stat-approved` |
| Review due | Approved entries with `ReviewAfter <= today` | `knowledge-stat-review-due` |
| Pinned | Approved pinned entries | `knowledge-stat-pinned` |
| Waiting for review | Submitted proposals for this project (all scopes) | `knowledge-stat-proposals` |

- Labels use `Knowledge.StatApproved`, `Knowledge.StatReviewDue`, `Knowledge.StatPinned`,
  `Knowledge.StatProposals`.
- The value is a plain number, 22–26 px semibold white.
- The waiting card shows a hint `Knowledge.StatProposalsHint`.
- A stats read failure shows `—` in the value and a title/aria-label with
  `Knowledge.LoadFailed`; it never blocks the list.
- The stats cards are links: Approved → `?status=approved`, Review due → `?status=review-due`,
  Pinned → `?sort=default` (pinned first), Waiting → the inbox. Links are keyboard focusable and
  have `aria-label` describing the destination.

### 4.3 Filter bar

One section above the list. Layout:

- ≥`lg`: a single row: search (flex-1), Status, Scope, Role, Sort, Clear.
- `md`–`lg`: search full width; selects in a wrapped row.
- <`md`: search full width; a `Filters` disclosure reveals the selects; the disclosure state is
  local and not in the URL.

Controls:

| Control | Element | Test id | Values |
| --- | --- | --- | --- |
| Search | `input type="search"` | `knowledge-search` | Free text. |
| Clear search | icon button | `knowledge-search-clear` | Visible only when non-empty. |
| Status | `select` | `knowledge-filter-status` | All, Approved, Review due, Archived, Superseded. |
| Scope | `select` | `knowledge-filter-scope` | All, Project, Role. |
| Role | `select` | `knowledge-filter-role` | All roles; disabled/hidden when scope is Project. |
| Sort | `select` | `knowledge-filter-sort` | Default, Review due first, Recently updated, Title A–Z. |
| Clear all | button | `knowledge-filter-reset` | Visible when any filter differs from the default. |
| Filters disclosure | button | `knowledge-filter-toggle` | Only below `md`; `aria-expanded`. |
| Result count | text with `aria-live="polite"` | `knowledge-result-count` | `Results: n`. |

Behavior:

- The search is case- and diacritics-insensitive, multi-term AND across title, body, tags, source
  task title and source run id. Debounce 250 ms. Typing updates `?q=` with
  `history.replaceState`, not a new history entry. Enter performs the same query immediately.
- Changing a select navigates with the new query and resets `page=1`. Any search change also resets
  `page=1`, so the same query always lands on the first page. The URL is the source of truth.
- Role is only meaningful with `scope=role`. If the user picks a role while scope is `all`, the
  scope becomes `role`. If the user picks `scope=project`, the role select clears and hides.
- The Role select lists the global role library with `UiText.Roles.Display` names. It never shows
  a role from another project's roster only.
- The default state (`status=approved`) is labelled Approved. Selecting All sets `status=all`.
- The result count is announced politely after the list settles; it must not steal focus.
- Clear all returns to defaults, preserving the project and section.

### 4.4 Entry list

A vertical stack of cards, `space-y-2`, `data-testid="knowledge-list"`.

Card anatomy:

```text
┌────────────────────────────────────────────────────────────────────────────┐
│ [pin icon]  Title                                          [Approved] [Review due]
│ [Project dot]  [tag] [tag]                              v3 · updated 2026-12-01
│ Body excerpt, two lines maximum, plain text .......................          │
│ Source: Task: Build the deploy gate · Updated 2 days ago                     │
└────────────────────────────────────────────────────────────────────────────┘
```

- The whole card is one `<a>` to the entry detail. There are no nested buttons inside the card.
  If a pin shortcut is desired later, it must be a sibling, not a child of the link.
- `data-testid="knowledge-card"` on the anchor, with `data-entry-id`, `data-scope`,
  `data-status`, `data-review-due="true|false"`.
- Title: 15–16 px semibold white, one line truncated with `title` full text.
- Status chips: Approved and, when stale, Review due. Archived/superseded cards show only their
  terminal chip. Pinned cards show the Pinned chip with a 12 px inline SVG pin (aria-hidden).
- Scope chip: Project or Role + role display name.
- Tags: up to three chips in the card; a `+N` chip for the rest. Tags are not links.
- Excerpt: first 160 characters of the body after Markdown stripping, plain text, muted. Never
  render Markdown inside the card.
- Meta: `Knowledge.VersionNumber` (for example `v3`), `Knowledge.UpdatedAt` with a relative time
  or `yyyy-MM-dd`.
- Source: `Knowledge.SourceManual` / `Knowledge.SourceTaskLink` / `Knowledge.SourceRunLink`. The
  card source is text, not a separate link; the detail page owns the source links. A missing
  source shows `Knowledge.SourceTaskMissing`/`SourceRunMissing` in amber.
- Stale cards get an amber left border or a small amber dot; do not rely on colour alone.
- Empty body excerpt: omit the line; the card height shrinks.

Ordering (default `sort=default`):

```text
Pinned desc,
ReviewAfter due (ReviewAfter <= UtcToday) desc,
UpdatedAt desc,
Id asc
```

`sort=review-due` puts due first, then pinned, then `UpdatedAt desc`, then `Id asc`.
`sort=updated` is `UpdatedAt desc, Id asc`. `sort=title` is case-insensitive title ascending,
then `Id asc`. Pinned entries always sort before unpinned entries in `default` and `review-due`.

### 4.5 Pagination

- Page size 20. Render `Previous`, `Knowledge.PageOf`, `Next`, `data-testid="knowledge-pagination"`.
- `Previous` is disabled on page 1; `Next` is disabled on the last page.
- Each control is a native button; the current page is text, not a disabled button.
- Changing page keeps every filter and the search. The URL gets `page=N`.
- On mobile the controls stack: page text above the two buttons; buttons are full width and at
  least 44 px tall.

### 4.6 Empty and loading states

- Initial load: `knowledge-loading` with 4 skeleton cards, `aria-busy="true"`, and a visually
  hidden `Knowledge.Loading` live text. Do not render the empty state while loading.
- No entries at all (`status=approved`, no filters): `knowledge-empty` with
  `Knowledge.EmptyProject` and a primary `New entry` button.
- No matches (`knowledge-empty-filtered`): `Knowledge.EmptyFiltered` plus `Clear filters`.
- Archived filter empty: `Knowledge.EmptyArchived`.
- Review-due filter empty: `Knowledge.EmptyReviewDue`.
- The list region keeps a stable min-height of roughly four cards so the footer does not jump
  between loading and empty.

### 4.7 Error and stale-data states

- Initial read fails and there is no data: `knowledge-error` red panel with `Knowledge.LoadFailed`,
  the database variant when the cause is a database read, and a `Retry` button.
- Read fails after a successful load: keep the last good cards and show an amber
  `knowledge-stale-banner` with `Knowledge.RefreshFailed`, the last good timestamp and `Retry`.
  This mirrors the board's last-good behavior.
- `403`: amber `knowledge-forbidden` panel with `Knowledge.Forbidden`. Do not render entries.
- `404`: `knowledge-not-found` panel with `Knowledge.ProjectNotFound` and a back-to-projects link.
- `project archived`: see §12.6.

---

## 5. Role knowledge page

Route: `/knowledge/{projectId}/roles/{roleId}`; `/roles` selects the default role.

### 5.1 Role selector

A labelled `select` in the page header, `data-testid="knowledge-role-select"`,
`aria-label="Knowledge.RoleSelectorAria"`.

- Options: every role in the global role library, in the library's order, labelled with
  `UiText.Roles.Display(role.Name)` plus the number of agents in this project using it:
  `Knowledge.RoleAgentCount` format. Example EN: `Programmer · Agents: 2`.
- The selected role is the route role. Changing the select navigates to
  `/knowledge/{projectId}/roles/{newRoleId}` and preserves `q`, `status`, `sort`; it resets `page`.
- `/roles` without an id selects `?role=` when it is a valid role id, otherwise the first role in
  the library. The URL stays `/roles` until the user changes the select.
- A role id not in the library renders `knowledge-role-not-found` with `Knowledge.RoleNotFound`
  and a link back to `/knowledge/{projectId}/roles`.
- The select is full width below `md` and 280 px at `md` and above.
- The selector is keyboard-native; do not build a custom dropdown.

### 5.2 Page content

- Eyebrow `Knowledge.Floor`; H1 `Knowledge.RoleHeading`; subtitle
  `Knowledge.RoleKnowledgeFor` with the role display name plus `Knowledge.RoleSubtitle`.
- Primary action `Knowledge.NewRoleEntry`; test id `knowledge-new-role-entry`.
- The create form opens with `Scope=Role` and the role fixed.
- Stats strip is scoped to the selected role: Approved, Review due, Pinned, Waiting for review.
- The filter bar keeps Search, Status and Sort. The Scope filter is hidden (fixed to Role). The
  Role filter is replaced by the header selector.
- The list is the same card component as §4.4. Cards repeat the role chip, even though the page is
  role-scoped, so a copied link or a screenshot carries the context.
- Empty states: `Knowledge.EmptyRole` with the role display name; filtered empty uses
  `Knowledge.EmptyFiltered`.
- The role page never shows project-scope entries. It never shows another role's entries.
- The page title is `Knowledge.RolePageTitle`.

### 5.3 Role entry point from ProjectSettings

The role library card (`data-testid="settings-role"`) gains one link in the row summary. The link
must not toggle the `<details>` element.

```razor
@* Inside the existing <summary>, after the agent count and before the Edit chip. *@
<a href="@($"/knowledge/{_settings.ProjectId}/roles/{role.View.Id}")"
   data-testid="settings-role-knowledge"
   data-role-id="@role.View.Id"
   aria-label="@string.Format(CultureInfo.CurrentCulture, UiText.Knowledge.SettingsRoleLinkAria, UiText.Roles.Display(role.View.Name))"
   class="rounded-lg border border-[#334155] px-2 py-1 font-mono text-[10px] text-[#94a3b8] transition hover:border-[#38bdf8]/50 hover:text-white"
   @onclick:stopPropagation="true">
    @UiText.Knowledge.SettingsRoleLink
    <span data-testid="settings-role-knowledge-count" class="ml-1 text-[#64748b]">
        @string.Format(CultureInfo.CurrentCulture, UiText.Knowledge.SettingsRoleCount, role.View.KnowledgeApprovedCount)
    </span>
</a>
```

Rules:

- `@onclick:stopPropagation="true"` prevents the summary from toggling while the link navigates.
  Do not use `@onclick:preventDefault`; the link must navigate.
- The link is visible to Admins, who are the only accounts that can open ProjectSettings under the
  current access model. Reviewers reach role knowledge through the Knowledge nav or the board.
- Counts: extend `RoleSettingsView` with `KnowledgeApprovedCount` and
  `KnowledgePendingCount` (or load a role summary map once for the page). Do not run one query per
  role. If the count read fails, render `—` in the count span; keep the link.
- The link's accessible name includes the role name and the count. The visible text is
  `Knowledge.SettingsRoleLink` plus the count.
- The link does not open the knowledge editor. It only navigates.

---

## 6. Proposal inbox

Route: `/knowledge/{projectId}/proposals`.

### 6.1 Header

```text
[eyebrow]  Floor 01 / Knowledge
[h1]       Proposal inbox
[subtitle] New entries and edits waiting for a decision. A decision never changes the live entry until it is approved.
```

- `Knowledge.InboxHeading`, `Knowledge.InboxSubtitle`.
- Actions: `Back to project knowledge` (neutral) and `New entry` (primary). The primary opens the
  editor with `Scope=Project` and is shown to every project member (Admin, reviewer and member);
  it is hidden when the project is archived.
- Stats: Pending, New entries, Edits, Stale. Labels use `Knowledge.StatPending`,
  `Knowledge.StatNew`, `Knowledge.StatEdits` and `Knowledge.StatStale`. Test ids
  `knowledge-inbox-stat-pending`, `knowledge-inbox-stat-new`, `knowledge-inbox-stat-edits`,
  `knowledge-inbox-stat-stale`.
- Pending counts all `Submitted` proposals. New counts Submitted with `EntryId = null`. Edits
  counts Submitted with `EntryId != null`. Stale counts Submitted proposals whose `BaseVersion` is
  behind the entry's current version. Stats are project-wide; changing filters does not change
  them.

### 6.2 Filter bar

Same components as §4.3 with inbox values.

| Control | Test id | Values |
| --- | --- | --- |
| Search | `knowledge-inbox-search` | Title, proposed body, proposer, tags, source. |
| Clear search | `knowledge-inbox-search-clear` | Visible only when non-empty. |
| Status | `knowledge-inbox-filter-status` | Pending (`StatPending`), Approved, Rejected, Withdrawn, All. |
| Scope | `knowledge-inbox-filter-scope` | All, Project, Role. |
| Role | `knowledge-inbox-filter-role` | All roles; hidden when scope is Project. |
| Sort | `knowledge-inbox-filter-sort` | Oldest first, Newest first, Review due first. |
| Clear | `knowledge-inbox-filter-reset` | Resets to pending/all/oldest/page 1. |
| Filters disclosure | `knowledge-inbox-filter-toggle` | Only below `md`; `aria-expanded`. |
| Result count | `knowledge-inbox-result-count` | `aria-live="polite"`; `Results: n`. |
| Pagination | `knowledge-inbox-pagination` | `Previous` / `Page X of Y` / `Next`; 20 per page. |
| Previous page | `knowledge-inbox-page-prev` | Disabled on page 1. |
| Next page | `knowledge-inbox-page-next` | Disabled on the last page. |
| Page text | `knowledge-inbox-page-current` | Not a button. |

Defaults: `status=pending`, `scope=all`, `sort=oldest`, `page=1`. `oldest` is `SubmittedAt asc,
Id asc`; `newest` is the reverse; `review-due` puts proposals with `ReviewAfter <= today` first,
then oldest.

### 6.3 Proposal card

```text
┌────────────────────────────────────────────────────────────────────────────┐
│ [New entry]  Title of the proposal                          [Pending] [Stale]│
│ [Project dot]  [Role: Programmer]          Submitted by Aria (agent) · 2026-12-01
│ Proposed body excerpt, two lines .........................................   │
│ Review after 2027-03-01 · Source: Run: a1b2c3 · Base version v2            │
│ [Open]                                                     [Approve] [Reject]│
└────────────────────────────────────────────────────────────────────────────┘
```

- `data-testid="knowledge-proposal-card"`, with `data-proposal-id`, `data-kind="new|edit"`,
  `data-status`, `data-stale="true|false"`.
- The title is an anchor to the proposal detail (`knowledge-proposal-open`). It is not an anchor
  wrapping the whole card because the card has action buttons.
- Kind chip: `Knowledge.StatusNew` or `Knowledge.StatusEdit`.
- Status chip: Pending/Approved/Rejected/Withdrawn. Stale chip when `IsStale`.
- Proposer: `Knowledge.ActorAgent` or `Knowledge.ActorHuman`, plus the agent/account display name.
  Agent-authored proposals show the agent badge; never hide the actor kind.
- Submitted time: `Knowledge.SubmittedAt` with `yyyy-MM-dd HH:mm 'UTC'`.
- Scope chip and role name. For an edit, the scope/role are the entry's.
- ReviewAfter, source kind and base version. Base version is `Knowledge.VersionNumber` for edits;
  new entries show no base version.
- Excerpt: 160 characters of the proposed body after Markdown stripping.
- Actions:
  - `Open` link: always.
  - `Approve` button: reviewer/Admin only. Opens the decision dialog (§8.3) so the reviewer sees
    the full body/diff before confirming. It is not an inline one-click approval.
  - `Reject` button: reviewer/Admin only. Opens the reject dialog with the reason field.
  - A member without `CanReview` sees `Open` only, plus a muted note `Knowledge.ReviewerOnly` in
    the card footer. An Admin or reviewer sees the buttons.
  - An agent principal never sees the web UI; the API rejects its decision. The UI still shows
    the agent as the proposer, not as a reviewer.
- The action buttons are siblings of the title anchor; no nested interactive elements.

### 6.4 Decision dialog

The approve/reject dialogs are shared by the inbox and the proposal detail page (§8.3). The inbox
must not approve through a different code path. The dialog shows:

- The proposal title, kind, scope/role, proposer and submitted time.
- For an edit, the current vs proposed body panes (compact, scrollable, max-height 40 vh).
- The proposed metadata changes.
- A stale warning when `IsStale`, with **Update proposal**.
- Approve: a dialog (`knowledge-approve-dialog`), optional note (`knowledge-approve-note`, 0–500),
  `Approve` primary (`knowledge-approve-confirm`), `Cancel` (`knowledge-dialog-cancel`).
- Reject: a dialog (`knowledge-reject-dialog`), required reason (`knowledge-reject-reason`, 3–500),
  `Reject` danger (`knowledge-reject-confirm`), `Cancel`.
- Busy state disables both confirm buttons and shows `Knowledge.Loading` in the dialog.
- On success, close the dialog, show a toast, update the card's status, and announce
  `Knowledge.EntryApproved` / `Knowledge.ProposalRejected`.
- On 409, keep the dialog open, show the conflict/stale banner, and refresh the proposal.

### 6.5 Empty, loading, error

- Loading: `knowledge-inbox-loading`, 3 skeleton cards, `aria-busy="true"`.
- No pending proposals: `knowledge-inbox-empty` with `Knowledge.EmptyInbox` and a link to project
  knowledge.
- Filtered empty: `knowledge-inbox-empty-filtered` with `Knowledge.EmptyInboxFiltered` and
  `Clear filters`.
- Read error: `knowledge-inbox-error` red panel + `Retry`; keep last good list if one exists and
  show the amber stale banner.
- 403/404/project archived use the same patterns as §4.7/§12.6.

---

## 7. Entry detail

Route: `/knowledge/{projectId}/entries/{entryId}`.

### 7.1 Header

```text
[breadcrumb] Knowledge / Project knowledge / <title>
[eyebrow]    Knowledge entry
[h1]         <title>
[chips]      [Approved] [Review due] [Pinned] [Project] [v3]
[actions]    [Propose edit] [Pin] [Confirm review] [Proposal inbox]
```

- Breadcrumb links: `Knowledge` → `/knowledge/{projectId}`, the scope section → project or role
  page, then the title as plain text. Use `/` separators and `aria-label="Breadcrumb"`.
- H1 is the entry title, `data-testid="knowledge-entry-title"`, focus target on load.
- Status chips as in §3.6. The version chip uses `Knowledge.VersionNumber`.
- Meta line: `Knowledge.UpdatedAt`, `Knowledge.CreatedBy`, `Knowledge.ApprovedBy` where present.
- Action visibility:
  - **Propose edit** (`knowledge-entry-edit`) for Approved, every member, reviewer and Admin.
    Hidden for Archived/Superseded.
  - **Pin/Unpin** (`knowledge-entry-pin` / `knowledge-entry-unpin`) for Approved, reviewer/Admin.
  - **Confirm review** (`knowledge-entry-confirm-review`) for Approved+stale, reviewer/Admin.
  - **Proposal inbox** neutral link.
  - **Archive** (`knowledge-entry-archive`), **Restore** (`knowledge-entry-restore`), **Supersede**
    (`knowledge-entry-supersede`) live in the Admin-only Curation card in the right rail
    (§7.5). A reviewer/member never sees them.
- The actions are a wrapping row below the chips. On mobile, the primary action is full width and
  the rest wrap; all touch targets are at least 44 px.

### 7.2 Banners

Render in this order when present:

1. **Archived** (`knowledge-entry-archived-banner`): `Knowledge.ArchivedBanner` with the archived
   date and actor. Shows **Restore** for Admin.
2. **Superseded** (`knowledge-entry-superseded-banner`): `Knowledge.SupersededBanner` with a link
   to the successor and the date. No edit action.
3. **Review due** (`knowledge-entry-stale-banner`): `Knowledge.ReviewDueBanner` with the date.
   Shows **Confirm review** for reviewer/Admin and **Propose edit** for everyone who can edit.
4. **Historical version** (`knowledge-entry-historical-banner`): `Knowledge.ViewingVersion` with
   a `BackToCurrent` link. All mutation actions are hidden.
5. **Project archived** (`knowledge-project-archived-banner`): see §12.6.

Banner classes: amber for review due, slate for archived, pink for superseded, cyan for historical.
Each banner is `rounded-2xl border p-4 text-[12px] leading-5` with a clear title line.

### 7.3 Body

- The body is a `<section data-testid="knowledge-entry-body" class="atrium-card p-5 lg:p-6">`.
- Render the sanitized Markdown with `.atrium-prose` (§3.7).
- A missing/empty body is impossible for an approved entry; for a legacy historical version with
  an empty body, show the `Knowledge.Body` label and `Knowledge.MissingBody`. The normal path never
  hits it.
- Do not render raw HTML. Do not render remote images.
- Long code/tables scroll inside the card. The page itself does not scroll horizontally.
- If the entry is a historical version, the body comes from `KnowledgeVersion`, not from the
  current entry. The title, tags, source and ReviewAfter also come from the version snapshot.

### 7.4 Metadata rail

At `lg` and above, a 340 px right column; below `lg`, it stacks after the body in the same order.
The rail cards:

1. **Details** (`knowledge-entry-details`):
   - Scope (`Knowledge.Scope` + Project/Role chip and role name).
   - Version (`Knowledge.Version` + current version).
   - Created (`Knowledge.CreatedAt` + `Knowledge.CreatedBy`).
   - Approved (`Knowledge.VersionApprovedAt` of the current version).
   - Pinned (`Knowledge.PinnedAt`) when pinned.
   - Supersedes / Superseded by links.
2. **Source** (`knowledge-entry-source`):
   - `Knowledge.SourceKind` and the label (`Manual`/`Task`/`Run`).
   - Task link `knowledge-entry-source-task` → `/?project={projectId}&task={taskId}`.
   - Run link `knowledge-entry-source-run` → `/runs/{runId}?project={projectId}`.
   - For a Run source, show both the run link and its task link.
   - Missing source: `Knowledge.SourceTaskMissing`/`SourceRunMissing` in amber, no link.
   - Manual: `Knowledge.SourceManual`, then `Knowledge.EmptySource` if no detail exists.
   - The source link is the required **source link** action. It must be a real anchor with the
     task/run id in the DOM for tests.
3. **Tags** (`knowledge-entry-tags`):
   - Chips or `Knowledge.NoTags`.
4. **Review** (`knowledge-entry-review`):
   - `Knowledge.ReviewAfter` + date or `Knowledge.ReviewNoDate`.
   - Last reviewed time/actor when present.
   - `Knowledge.ReviewDueShort` when stale.
   - **Confirm review** button for reviewer/Admin when stale; otherwise a muted hint.
5. **Curation** (`knowledge-entry-curation`), Admin only:
   - **Archive** danger button when Approved.
   - **Restore** neutral button when Archived.
   - **Supersede** danger button when Approved.
   - A short `Knowledge.AdminOnly` note. Hidden entirely for non-Admin.
6. **Proposal history** (`knowledge-entry-proposals`):
   - List of proposals for this entry, newest first: status chip, proposer, submitted/decided
     times, decision note, and a link to the proposal detail.
   - `Knowledge.EmptyHistory` when none.
   - Pending proposals have a **Review** link to the inbox/detail.
7. **Version history** (`knowledge-entry-history`):
   - See §7.6.

The rail is `lg:sticky lg:top-20` with `max-h-[calc(100vh-6rem)] overflow-y-auto` only if it does
not hide content; a long version history may sit below the body instead. Use the simple choice:
the rail is not sticky; it is a normal column, so a long history never traps scrolling.

### 7.5 Entry actions

| Action | Element | Test id | Permission | Confirmation |
| --- | --- | --- | --- | --- |
| Propose edit | button | `knowledge-entry-edit` | Member+ | Opens editor; no extra confirm. |
| Pin | button | `knowledge-entry-pin` | Reviewer/Admin | None; toast `EntryPinned`. |
| Unpin | button | `knowledge-entry-unpin` | Reviewer/Admin | None; toast `EntryUnpinned`. |
| Confirm review | button | `knowledge-entry-confirm-review` | Reviewer/Admin | Review dialog. |
| Archive | button | `knowledge-entry-archive` | Admin | Typed-title dialog. |
| Restore | button | `knowledge-entry-restore` | Admin | Restore dialog. |
| Supersede | button | `knowledge-entry-supersede` | Admin | Typed-title + successor dialog. |
| View version | link | `knowledge-version-view` | Reader | Navigates to `?version=N`. |
| Back to current | link | `knowledge-entry-back-current` | Reader | Navigates to the entry route. |
| Open proposal | link | `knowledge-entry-proposal-open` | Reader | Navigates to proposal detail. |
| Source task | link | `knowledge-entry-source-task` | Reader | Board task. |
| Source run | link | `knowledge-entry-source-run` | Reader | Run detail. |

### 7.6 Version history

A full-width section below the body/rail:

```text
Version history
Approved versions are immutable. Every decision keeps its author and time.

[v3] Current · Approved 2026-12-01 10:00 UTC by Erik · Source: Task · Review after 2027-03-01  [Current]
[v2]         Approved 2026-11-10 09:12 UTC by Iris · Source: Run · Review after 2027-02-10  [View]
[v1]         Approved 2026-10-01 14:30 UTC by Erik · Source: Manual · No review           [View]
```

- `data-testid="knowledge-version-list"`; each row `knowledge-version-row` with
  `data-version`.
- Current version row is highlighted with a cyan left border and `knowledge-version-current`.
- Each non-current row has a `View version` link (`knowledge-version-view`) to
  `/knowledge/{projectId}/entries/{entryId}?version=N`.
- Show the version's approved time, actor, source kind and ReviewAfter at approval time.
- The list is newest first. No pagination: version counts are small; if more than 50, render the
  newest 50 and a link to expand all (still client-side; no new endpoint).
- Empty (impossible for an approved entry; possible for legacy data): `Knowledge.EmptyVersions`.
- The version list must never show a proposal that was not approved.
- A historical version view is read-only. It shows the same version row and a banner; all
  mutation actions are hidden. A link back to the current version restores the live view.

### 7.7 Not found, loading, error

- `knowledge-entry-not-found` panel: `Knowledge.EntryNotFound`, back to project knowledge.
- Loading: `knowledge-entry-loading` skeleton with title, chips, 8 body lines and a rail block,
  `aria-busy="true"`.
- Read error: `knowledge-entry-error` red panel with `Knowledge.LoadFailed` and `Retry`.
- Historical version not found: the same not-found panel with `Knowledge.EntryNotFound` plus a link
  `BackToCurrent`; do not render an empty historical body.
- The page never renders a missing entry as an empty body.

---

## 8. Proposal detail and decisions

Route: `/knowledge/{projectId}/proposals/{proposalId}`.

### 8.1 Header

```text
[breadcrumb] Knowledge / Proposal inbox / <proposal title>
[eyebrow]    Knowledge proposal
[h1]         New entry proposal | Edit proposal for <entry title>
[chips]      [Pending|Approved|Rejected|Withdrawn] [New entry|Edit] [Project|Role] [Stale]
[meta]       Proposed by <actor> · Submitted <time> · Review after <date>
```

- `Knowledge.ProposalNewTitle` for a new entry; `Knowledge.ProposalEditTitle` with the entry title
  for an edit.
- The H1 is the focus target.
- Status chip and kind chip. Stale chip when `IsStale`.
- Proposer line uses `Knowledge.ProposedBy` and the actor kind/name. Agent proposals show the agent
  badge; never hide that the author is an agent.
- Back link to the inbox (`knowledge-proposal-back`).

### 8.2 Content

- For a **new entry**: a single `Proposed` pane with the proposed Markdown, title, tags, scope,
  role, source and ReviewAfter.
- For an **edit**: two panes, `Current` and `Proposed`, side by side at `lg` and stacked below.
  Each pane is a `.atrium-prose` card, scrollable to `max-height: 60vh`.
  - `data-testid="knowledge-proposal-current"`, `knowledge-proposal-proposed`.
  - Above the panes, a metadata change table (`knowledge-proposal-metadata`): rows for title,
    tags, source, ReviewAfter, scope/role. Unchanged rows are muted; changed rows are cyan with
    old → new. `Knowledge.MetadataChanges` / `Knowledge.NoMetadataChanges`.
  - Do not implement a character-level diff algorithm. The two rendered panes plus the metadata
    table are the contract.
- The proposal detail must show the full body, not a truncated excerpt.
- A stale proposal shows `knowledge-proposal-stale-banner` with `Knowledge.ProposalStaleBanner`
  and **Update proposal** (`knowledge-proposal-update`). Update opens the editor prefilled with
  the proposal; saving sets `BaseVersion` to the entry's current version and keeps status
  Submitted. It does not silently merge.
- A decided proposal shows `knowledge-proposal-decided-banner` with the matching copy for
  Approved/Rejected/Withdrawn and the decision time, actor and note.

### 8.3 Decision panel

A sticky bottom panel below `lg`, and a right rail card at `lg`:

- For a submitted proposal and a permitted reviewer/Admin:
  - **Approve** (`knowledge-proposal-approve`) primary; it opens the shared approve dialog
    (`knowledge-approve-dialog`) with the optional note (`knowledge-approve-note`) and confirm
    (`knowledge-approve-confirm`).
  - **Reject** (`knowledge-proposal-reject`) danger outline; it opens the shared reject dialog.
  - The approve dialog shows the decision explanation `Knowledge.ApproveProposalBody` with the next
    version number. The note field is optional (0–500).
  - For an edit, the copy says version `CurrentVersion + 1`; for a new entry, version 1.
- For a submitted proposal and a member without `CanReview`: a muted
  `Knowledge.ReviewerOnly` note, no buttons. The member can still **Withdraw** if they are the
  author or Admin.
- For a submitted proposal and the author: **Withdraw** (`knowledge-proposal-withdraw`) with a
  confirm dialog. The author can also **Edit proposal** (`knowledge-proposal-edit`) if the
  proposal is still pending.
- For a decided proposal: no decision buttons. Show **Create new proposal**
  (`knowledge-proposal-copy`, `Knowledge.CreateNewProposal`) for Rejected/Withdrawn, prefilled
  from the old proposal and opened as a new Submitted proposal on save.
- Approve rules:
  - If `IsStale`, the Approve trigger is disabled with `aria-describedby` pointing at the stale
    banner, and the approve dialog cannot be opened.
  - If the actor is an agent principal (API), return 403 `knowledge.agent_cannot_decide`.
  - If the actor lacks `CanReview` and is not Admin, return 403 `knowledge.reviewer_required`.
  - Project scope and role scope use the same endpoint; the server checks the entry scope.
  - No auto-approval for project scope. `approveNow` on create is only honored for a permitted
    human reviewer/Admin and runs the same permission check.
- Reject rules:
  - Opens `knowledge-reject-dialog` (`role="alertdialog"`).
  - Required reason 3–500 characters; live character count; error `Knowledge.RejectReasonRequired`.
  - The dialog shows the proposal title and the copy `Knowledge.RejectProposalBody`.
  - Confirm button `knowledge-reject-confirm` disabled until valid. Initial focus on the reason
    textarea. Escape/Cancel returns focus to the Reject button.
- Withdraw rules:
  - `knowledge-withdraw-dialog`, `role="alertdialog"`.
  - Copy `Knowledge.WithdrawProposalBody`; confirm `knowledge-withdraw-confirm`.
  - Initial focus on Cancel (safe default). On success, status Withdrawn and focus moves to the
    decided banner.
- After approve: navigate to the created/updated entry detail and show `Knowledge.EntryApproved`
  (and `Knowledge.VersionApplied` with the version). After reject/withdraw: stay on the proposal
  detail, update the banner, and focus it.

### 8.4 Approval permission edge cases

- A reviewer of project A opens a role-knowledge proposal for project B by forging the URL: 404.
- A member opens a proposal and sees the full content and history; the decision buttons are
  absent and the server returns 403 if called.
- An Admin whose account role was demoted while the page is open: the next command returns 403;
  the UI shows `Knowledge.AdminOnly` and reloads the proposal. Do not keep stale buttons enabled.
- An agent-authored project proposal: the UI always shows the agent badge. The Approve/Reject
  buttons are shown only to a human reviewer/Admin. The agent principal has no web session; if it
  calls the API, 403.
- A project-scope proposal created by a human reviewer can be approved by that same reviewer. The
  spec does not require four-eyes; it requires that an agent cannot decide and that a member
  without `CanReview` cannot decide.
- A proposal for an archived project: every decision returns 409/403 (project read-only) and the
  UI shows the project-archived banner. Restore the project first.
- A proposal whose entry was archived/superseded after submission: the edit is stale or invalid;
  show `Knowledge.StaleProposal`/`Knowledge.ActionFailed` and require a new proposal. There is no
  merge into a dead entry.

### 8.5 Empty, loading, error

- `knowledge-proposal-loading` skeleton with header, panes and decision rail.
- `knowledge-proposal-not-found` with `Knowledge.ProposalNotFound`.
- `knowledge-proposal-error` red panel with `Knowledge.LoadFailed` and `Retry`.
- Decided proposal: content remains readable; the decision panel is replaced by the banner.
- The page never shows the current entry body as the proposed body. They are separate data.

---

## 9. Create and edit forms

One component, `KnowledgeEditorDialog`, serves new entries, edits to approved entries and edits to
pending proposals. It is a modal dialog on desktop and a full-screen sheet below `md`.

### 9.1 Dialog shell

- `role="dialog"`, `aria-modal="true"`, `aria-labelledby`, `aria-describedby`.
- Desktop: fixed overlay `bg-black/70 backdrop-blur-sm`; panel `w-full max-w-3xl rounded-2xl
  border border-[#334155] bg-[#111827]`, `max-h-[90vh] overflow-y-auto`.
- Mobile: `inset-0 h-full max-h-none w-full max-w-none rounded-none`.
- Header: title, scope/role summary, close button `knowledge-editor-close` with
  `aria-label="@UiText.Common.Close"`.
- Body scrolls; footer is sticky at the bottom with Cancel and primary actions.
- Initial focus: the title input.
- Focus trap: Tab cycles within the dialog; Escape closes after the unsaved-changes check; focus
  returns to the trigger.
- The page behind is `inert` while the dialog is open (same pattern as ProjectSettings).
- Dirty state: any field change marks dirty. Closing with dirty opens the unsaved-changes dialog
  (`knowledge-unsaved-dialog`) with `Knowledge.UnsavedTitle`, `Knowledge.UnsavedBody`,
  `Discard` and `KeepEditing`. Initial focus on `KeepEditing` (safe default).
- While busy, the close/Cancel/Escape are disabled and the primary button shows a busy label.

### 9.2 Fields

| Field | Control | Test id | Rules |
| --- | --- | --- | --- |
| Title | `input type="text"` | `knowledge-field-title` | Required, 1–120 chars, trimmed. |
| Body | `textarea` with Write/Preview | `knowledge-field-body` | Required, 1–20,000 chars. Markdown. |
| Write tab | button | `knowledge-editor-write` | `aria-selected="true"`; default. |
| Preview tab | button | `knowledge-editor-preview` | `aria-selected`; renders sanitized preview. |
| Preview pane | div | `knowledge-editor-preview-pane` | `.atrium-prose`; only when Preview. |
| Scope | `select` | `knowledge-field-scope` | Project/Role. Disabled+read-only on role page and on edit. |
| Role | `select` | `knowledge-field-role` | Required when scope=Role. Disabled on role page/edit. |
| Tags | chip editor + input | `knowledge-field-tags`, `knowledge-tag-input` | Up to 10; `[a-z0-9-]{1,32}`; unique. |
| Add tag | button | `knowledge-tag-add` | Enter/comma also adds. |
| Remove tag | button per chip | `knowledge-tag-remove` | `aria-label` with `Knowledge.RemoveTag`. |
| Source kind | `select` | `knowledge-field-source-kind` | Manual/Task/Run. |
| Source task | combobox | `knowledge-field-source-task` | Required for Task/Run. |
| Task search | input | `knowledge-source-task-search` | Filters the task list. |
| Task option | option | `knowledge-source-task-option` | `role="option"`, keyboard selectable. |
| Clear task | button | `knowledge-source-task-clear` | Clears the task and dependent run. |
| Source run | `select` | `knowledge-field-source-run` | Required for Run; options are the selected task's runs, newest first. |
| ReviewAfter | `input type="date"` | `knowledge-field-review-after` | Optional; min today; default today+90. |
| Review 90 | button | `knowledge-review-90` | Sets today+90. |
| Review 1 year | button | `knowledge-review-year` | Sets today+365. |
| Review none | button | `knowledge-review-none` | Clears. |
| Cancel | button | `knowledge-editor-cancel` | Dirty check. |
| Submit | button | `knowledge-editor-submit` | `Knowledge.SubmitProposal`. |
| Save and approve | button | `knowledge-editor-save-approve` | Visible only with approval permission; `Knowledge.SaveAndApprove`. |
| Error summary | red panel | `knowledge-editor-error` | Server/validation errors. |
| Busy | status | `knowledge-editor-busy` | `aria-live="polite"`. |

### 9.3 Field behavior

- **Scope**: on the project page, defaults Project. On the role page, fixed Role and the role is
  the selected one. On edit, both are read-only chips/selects with the hint
  `Knowledge.ScopeImmutable`.
- **Role**: when scope=Role and no role is selected, the form is invalid. The list shows all roles
  in the global library with their display names. On the role page, the field is a read-only chip.
- **Tags**:
  - Normalize to lowercase; trim; spaces become hyphens; reject characters outside `[a-z0-9-]`.
  - Max 10; max 32 chars each. Duplicate tags are ignored silently and the input clears.
  - Enter or comma adds the current input; Backspace in an empty input removes the last chip.
  - Remove buttons have accessible names.
  - The submitted payload is a string array, not a comma-separated string.
- **Source kind**:
  - `Manual`: task and run hidden; both ids null.
  - `Task`: task combobox shown and required; run hidden/null.
  - `Run`: task combobox shown and required; run select shown and required, options only for the
    selected task. Changing the task clears the run.
  - Switching kind clears the fields that are no longer valid; do not preserve hidden ids.
- **Task combobox**:
  - Input `role="combobox"`, `aria-autocomplete="list"`, `aria-expanded`, `aria-controls`,
    `aria-activedescendant`.
  - Filters project tasks by title, case/diacritics-insensitive; shows up to 20 matches; each
    option shows title, status and priority.
  - Up/Down move the active option; Enter selects; Escape closes the list without closing the
    dialog; Tab leaves.
  - A selected task renders as a chip with title and a clear button.
  - Empty: `Knowledge.NoTasks`; no matches: `Knowledge.NoTaskMatches`.
- **Run select**:
  - Native `<select>` with `Knowledge.SelectRun` as the empty option.
  - Options: attempt, status, start time; newest first. Only runs of the selected task.
  - `Knowledge.NoRuns` when the task has none.
- **ReviewAfter**:
  - Prefill today+90 on create. On edit, use the proposal/entry value; empty means no schedule.
  - The date input min is today. A past date is a field error `Knowledge.ValidationReviewAfter`.
  - The quick buttons set/clear the value; the input remains the source of truth.
- **Markdown preview**:
  - Write/Preview are two buttons with `aria-pressed` or `role="tab"`/`aria-selected`; choose the
    tab pattern with `role="tablist"` and `role="tabpanel"` for accessible switching.
  - Preview is server-rendered sanitized HTML, updated on a 250 ms debounce; it never blocks typing
    because the textarea is the source of truth.
  - Empty preview shows a muted hint `Knowledge.PreviewEmpty`.
- **Validation**:
  - Field errors appear below the field, `aria-describedby`, `aria-invalid="true"`.
  - The first invalid field receives focus on submit.
  - The error summary at the top lists all errors and is `role="alert"`.
  - Server validation maps to the same fields when `ProblemDetails.errors` is present; otherwise
    show `Knowledge.SaveFailed` in the summary.

### 9.4 Submit behavior

- **Submit for review**: creates a Submitted proposal. For a new entry, no entry exists yet. For an
  edit, the live entry is unchanged. On success: close, toast `Knowledge.ProposalSubmitted` or
  `Knowledge.EditProposed`, navigate to the proposal detail.
- **Save and approve**: visible only when `CanApprove(scope)` is true. Creates the proposal and
  approves it atomically. On success: close, toast `Knowledge.EntryApproved` +
  `Knowledge.VersionApplied`, navigate to the entry detail.
- **Edit pending proposal**: `Submit` updates the same proposal (author/Admin). On success: close,
  toast `Knowledge.ProposalSubmitted`, stay on the proposal detail with refreshed content.
- On 409: keep the dialog open, show `Knowledge.ConflictReload` or `Knowledge.StaleProposal` in
  `knowledge-editor-error`, and offer `Reload` (discards local changes after confirm) or
  `Keep editing`.
- On 403: keep the dialog open, show `Knowledge.Forbidden`; do not silently downgrade to a
  proposal. The user can cancel and reopen without the privileged action.
- On 400: map field errors; do not close.
- The submit button is disabled while busy and shows a busy label; double-submit is impossible.

### 9.5 Entry points into the editor

| Source | Prefill |
| --- | --- |
| Project page **New entry** | Scope=Project, empty content, ReviewAfter=today+90. |
| Role page **New role entry** | Scope=Role, Role=selected, empty content, ReviewAfter=today+90. |
| Entry detail **Propose edit** | Scope/role read-only, current content/metadata prefilled, `BaseVersion=CurrentVersion`. |
| Proposal detail **Edit proposal** | Proposal content prefilled, same proposal id, author/Admin only. |
| Proposal detail **Create new proposal** (terminal) | Content prefilled from the old proposal, new row, ReviewAfter default. |
| Board task card **Propose knowledge** | Scope=Project, SourceKind=Task, SourceTask=task, title/body empty. The task's role is not preselected. |
| Inbox **New entry** | Scope=Project, empty content. |

For the board task card, prefill `SourceKind=Task` and `SourceTaskId=task.Id`; scope is Project.
The form still lets the user choose Role and a role; if they do, the source task stays.

---

## 10. Action dialogs

All dialogs use the same overlay/panel shell as the editor. Destructive dialogs use
`role="alertdialog"`; non-destructive use `role="dialog"`. Every dialog has
`aria-labelledby`/`aria-describedby`, a focus trap, Escape-to-close (unless busy), and returns
focus to the trigger.

### 10.1 Confirm review

- Title `Knowledge.ConfirmReviewTitle`; body `Knowledge.ConfirmReviewBody`.
- Next review date input `knowledge-review-next-date`, prefill today+90.
- Optional note `knowledge-review-note`, 0–500.
- Confirm `knowledge-review-confirm` `Knowledge.Confirm`; Cancel.
- Permission: reviewer/Admin. Initial focus: date input. Not destructive.
- On success: close, toast `Knowledge.ReviewConfirmed` (or `ReviewConfirmedNoDate`), re-read the
  entry; the stale chip disappears.
- On 409: show `Knowledge.ConflictReload` and keep the dialog open.

### 10.2 Archive

- Title `Knowledge.ArchiveTitle`; body `Knowledge.ArchiveBody`.
- Typed confirmation input `knowledge-archive-name`, label `Knowledge.ArchiveConfirmLabel` with the
  exact current title.
- Confirm `knowledge-archive-confirm` `Knowledge.ArchiveConfirm` disabled until the trimmed input
  equals the title exactly (case-sensitive). Initial focus: the name input.
- Cancel button is the safe exit. Escape closes if not busy.
- Permission: Admin. On success: close, toast `Knowledge.ArchiveDone`, re-read the entry; the page
  shows the archived banner and no edit/supersede action.
- On 403/409: keep the dialog open, show `Knowledge.AdminOnly`/`Knowledge.ConflictReload`.

### 10.3 Restore

- Title `Knowledge.RestoreTitle`; body `Knowledge.RestoreBody`.
- No typed confirmation; Restore `knowledge-restore-confirm`, Cancel.
- Permission: Admin. Initial focus: Restore (non-destructive).
- On success: toast `Knowledge.RestoreDone`, re-read; the entry is Approved again and the review
  banner appears if still stale.

### 10.4 Supersede

- Title `Knowledge.SupersedeTitle`; body `Knowledge.SupersedeBody`.
- Successor select `knowledge-supersede-successor`, options: Approved entries in the same project
  and scope (and same role for role scope), excluding the current entry. Label includes title and
  version. Empty: `Knowledge.NoSuccessor`; confirm disabled, with a link to create/approve a
  replacement. Do not allow superseding into another scope or role.
- Reason textarea `knowledge-supersede-reason`, optional 0–500.
- Typed confirmation `knowledge-supersede-name`, label `Knowledge.SupersedeConfirmLabel`.
- Confirm `knowledge-supersede-confirm` disabled until a successor is selected and the typed title
  matches exactly. Initial focus: successor select.
- Permission: Admin. On success: close, toast `Knowledge.SupersedeDone`, navigate to the successor
  detail. The old entry is Superseded and read-only.
- On 409 (successor archived/superseded in the meantime): refresh the successor list and show
  `Knowledge.ConflictReload`.

### 10.5 Reject

- Title `Knowledge.RejectProposalTitle`; body `Knowledge.RejectProposalBody`.
- Reason `knowledge-reject-reason`, required 3–500; character count; error
  `Knowledge.RejectReasonRequired`.
- Confirm `knowledge-reject-confirm` `Knowledge.Reject`; disabled until valid. Initial focus:
  reason textarea. Escape/Cancel returns focus to the Reject button.
- Permission: reviewer/Admin. On success: close, toast `Knowledge.ProposalRejected`, update the
  proposal status and focus the decided banner.
- On 403/409: keep the dialog open with the mapped error.

### 10.6 Withdraw

- Title `Knowledge.WithdrawProposalTitle`; body `Knowledge.WithdrawProposalBody`.
- Confirm `knowledge-withdraw-confirm` `Knowledge.Withdraw`; Cancel. Initial focus: Cancel.
- Permission: author or Admin. On success: close, toast `Knowledge.ProposalWithdrawn`, status
  Withdrawn, focus the banner.
- On 403/409: mapped error.

### 10.7 Unsaved changes

- Title `Knowledge.UnsavedTitle`; body `Knowledge.UnsavedBody` for the editor and
  `Knowledge.UnsavedReasonBody` for a non-empty rejection reason.
- `Discard` (`knowledge-unsaved-discard`) and `KeepEditing` (`knowledge-unsaved-keep`).
- Initial focus: Keep editing. Escape = Keep editing. Discard returns focus to the trigger and
  closes the editor or reject dialog without saving.
- The editor opens it when any field is dirty. The reject dialog opens it when the reason textarea
  is non-empty and the user closes via Cancel, the close button or Escape. The reject dialog is not
  dirty while the reason is empty, because closing it then discards nothing.
- It is one shared component used by both surfaces; do not build a second confirmation.

### 10.8 Approve

- Title `Knowledge.ApproveProposalTitle`; body `Knowledge.ApproveProposalBody` with the next version
  number.
- Optional note `knowledge-approve-note`, 0–500; confirm `knowledge-approve-confirm`
  `Knowledge.Approve`; Cancel.
- Permission: reviewer/Admin. Initial focus: the note field (optional, so focus does not demand a
  value).
- The confirm is disabled while `IsStale`; the stale banner explains how to update the proposal.
- On success: close, navigate to the created/updated entry, toast `Knowledge.EntryApproved` and
  `Knowledge.VersionApplied`.
- On 403/409: keep the dialog open and show the mapped error; a demoted Admin loses the confirm on
  the next command.

---

## 11. Search, filters, sorting and pagination

### 11.1 Search semantics

- Scope: title, body Markdown source, tags, source task title, source run id, proposer display
  name (inbox), entry title (inbox edit).
- Case-insensitive and diacritics-insensitive. Multi-term AND: every whitespace-separated term must
  match at least one field.
- `q` is trimmed; empty means no search. Max 200 characters; longer input is truncated with a
  silent limit and a `maxlength` attribute.
- Search is server-side over the whole filtered set, not just the current page. This is required
  so pagination and result counts are honest.
- The query updates the URL with `replaceState` after a 250 ms debounce. The list region is
  `aria-busy` while a query is in flight. Do not clear the input or move focus when results
  arrive.
- Pressing Enter performs the query immediately. Escape clears the query when the search input is
  focused. The `/` key focuses the search input when focus is not in an editable control; do not
  capture `/` inside the editor or dialogs.
- `Ctrl/Cmd+K` remains the board task-search shortcut. Knowledge pages do not register it; do not
  hijack it.

### 11.2 Filter semantics

- Status, scope and role combine with AND. Role is ignored when scope is Project.
- Scope=Role without a role means all role entries for the project. Scope=Project means only
  project entries.
- The role filter is a single role id, not multi-select. The task requires filter by role; one role
  at a time is sufficient and keeps the URL simple.
- The status filter on the project page defaults to `approved`; `all` includes archived and
  superseded. The review-due option is a subset of approved.
- The inbox status default is `pending` (Submitted). Decided statuses are history views.
- Filter changes navigate (push history) and reset page 1. Search changes replace history and reset
  page 1. Clear filters returns to the default query without the parameter noise.
- Filters never hide the stats; stats describe the unfiltered workload for the current scope/page.

### 11.3 Sorting

Entry default:

```text
Pinned desc,
CASE WHEN ReviewAfter <= UtcToday THEN 1 ELSE 0 END desc,
UpdatedAt desc,
Id asc
```

- `review-due`: due first, then pinned, then updated desc, id asc.
- `updated`: updated desc, id asc.
- `title`: title lowercased asc, id asc.
- The sort is stable via `Id`. No client-side drag order.

Inbox default `oldest`: `SubmittedAt asc, Id asc`. `newest`: `SubmittedAt desc, Id asc`.
`review-due`: due first (ReviewAfter <= today), then oldest. A null ReviewAfter sorts last in
`review-due`.

### 11.4 Pagination

- Page size 20. `page` 1-based. A page past the end clamps to the last page, not an empty screen.
- The result count is the total filtered count, not the page size.
- `Previous`/`Next` are buttons; `Page X of Y` is text with `aria-live="polite"`.
- Changing page preserves every filter and search term.
- The list is not virtualized; 20 cards is small. Do not add a virtual scroller.

---

## 12. State catalogue

Every page must render the applicable state; no page may fall through to a blank body.

### 12.1 Loading

- Initial: skeleton matching the page's real layout; `aria-busy="true"`; visually hidden
  `Knowledge.Loading`/`LoadingInbox`/`LoadingEntry`/`LoadingCitations`.
- The skeleton uses `animate-pulse bg-[#1e293b]` blocks, `aria-hidden="true"`.
- No action buttons are enabled while the initial load runs; the page shell and nav still render.
- Loading a section (citations, task card) must not block the rest of the page.

### 12.2 Empty

| Surface | Empty key | Extra action |
| --- | --- | --- |
| Project list, no entries | `EmptyProject` | New entry |
| Role list, no entries | `EmptyRole` | New role entry |
| Filtered list | `EmptyFiltered` | Clear filters |
| Archived filter | `EmptyArchived` | Clear filters |
| Review-due filter | `EmptyReviewDue` | Clear filters |
| Inbox, no pending | `EmptyInbox` | Back to project knowledge |
| Inbox filtered | `EmptyInboxFiltered` | Clear filters |
| Version history | `EmptyVersions` | — |
| Proposal history | `EmptyHistory` | — |
| Source | `EmptySource` | — |
| Citations (recorded, none) | `EmptyCitations` | — |
| Citations (not recorded) | `CitationNotRecorded` | — |
| Board task card | `TaskKnowledgeEmpty` | Propose knowledge |

An empty state is never shown while loading and never invents demo data. It always names the
current scope/filter enough that the user knows why it is empty.

### 12.3 Error

- Full-page initial error: red panel `knowledge-error` / `knowledge-inbox-error` /
  `knowledge-entry-error` / `knowledge-proposal-error`, message, `Retry`.
- Section error: red inline panel; the rest of the page stays usable. Citations and the board task
  card are sections, not full-page failures.
- Mutation error: red alert at the top of the page/dialog, mapped message, no optimistic change.
- Permission error: amber panel, no sensitive data.
- 404: not-found panel with a back link.
- Conflict: amber/red banner with `Reload`/`Retry`; do not silently overwrite.
- Database failure: `LoadFailedDb` when the service distinguishes it; otherwise `LoadFailed`.
- The UI never shows a raw exception, stack trace, SQL or internal path.

### 12.4 Stale / ReviewAfter

- Entry card: Approved chip + amber Review due chip; `data-review-due="true"`.
- Entry detail: amber banner with the due date, Confirm review (reviewer/Admin) and Propose edit.
- Stats: Review due count.
- Filter: `status=review-due`.
- Citations: `CitationStale` with the snapshot/default date; the citation remains readable.
- Proposal: a stale edit (`BaseVersion` behind) has its own Stale chip/banner and cannot be
  approved until updated.
- The stale state is computed, never persisted as a status. It does not change injection.
- The review confirmation dialog updates the date; the banner disappears after the re-read.
- If the date is today, it is due (<= today), not "due tomorrow".

### 12.5 Superseded

- Card: pink Superseded chip; title muted; a line `Knowledge.SupersededBy` with the successor
  link.
- Detail: pink banner with successor link and date; no edit/pin/archive/supersede actions; version
  history and proposal history remain.
- Inbox: an edit proposal for a superseded entry is stale/invalid; show the mapped error.
- Citation: `CitationSuperseded` with the successor link if it is still readable.
- The successor detail shows `Knowledge.Supersedes` with a link back to this entry (computed from
  `SupersededByEntryId`).
- A superseded entry is never restorable and never injected. Do not show a Restore button.

### 12.6 Project archived

- Pages show `knowledge-project-archived-banner` with `Knowledge.ProjectArchived` and a link to
  project settings.
- All create/edit/decision/pin/archive/restore/supersede controls are hidden or inert. The read
  views, version history, source links and citations remain.
- The board task card shows knowledge but hides Propose knowledge.
- The server returns 409/403 for writes; the UI must not rely on hiding.
- The copy mirrors `docs/PROJECT_LIFECYCLE.md`: archived projects are read-only history until
  restored.

### 12.7 Permission-denied

- `knowledge-forbidden` amber panel with `Knowledge.Forbidden` for a member who somehow reaches a
  privileged route; the nav and back links remain.
- A non-member/unknown project uses the 404 panel, not 403, so it never confirms existence.
- The page does not render a partial list before the permission check.

---

## 13. Entry points

### 13.1 ProjectSettings role rows

Covered in §5.3. Summary:

- One `settings-role-knowledge` anchor per role card, inside the summary, with
  `@onclick:stopPropagation`.
- Href `/knowledge/{projectId}/roles/{roleId}`.
- Visible count `Knowledge.SettingsRoleCount`; pending count may be shown as a secondary badge.
- Accessible name `Knowledge.SettingsRoleLinkAria` with the role display name.
- The link never toggles the `<details>` element and never loses the expanded state when the user
  returns via browser Back (the details state may reset; this is acceptable and not persisted).

### 13.2 Board

#### Board header button

Add a neutral link in the board action cluster, between Search and New task:

```razor
<a href="@($"/knowledge/{Snapshot.ProjectId}")"
   data-testid="board-knowledge-button"
   aria-label="@UiText.Knowledge.BoardButtonAria"
   title="@string.Format(CultureInfo.CurrentCulture, UiText.Knowledge.BoardProposalCount, PendingKnowledgeCount)"
   class="inline-flex items-center gap-2 rounded-xl border border-[#334155] bg-[#172033] px-3.5 py-2 text-[12px] font-semibold text-[#94a3b8] transition hover:border-[#38bdf8]/50 hover:text-white">
    <span aria-hidden="true">◇</span> @UiText.Knowledge.BoardButton
    @if (PendingKnowledgeCount > 0)
    {
        <span data-testid="board-knowledge-proposal-count"
              class="rounded-full border border-[#334155] bg-[#0f172a] px-1.5 py-0.5 font-mono text-[10px] text-[#fde68a]">
            @PendingKnowledgeCount
        </span>
    }
</a>
```

- The count is the pending proposal count for the project. Load it with the knowledge summary
  service or the dashboard snapshot; if the read fails, omit the badge and keep the link.
- The button is visible to every project member; the inbox/target page enforces read access.
- It does not change the board tab or selection.
- On mobile it wraps with the other action buttons; it is never hidden behind a menu.

#### Selected-task knowledge card

When a task is selected in the board detail sidebar, render a compact card after the task header
and before `task-run-panel`:

```text
Knowledge from this task
Entries: 2
• Deploy gate must be green before merge
• Use the preview worker for UI smoke tests
[Propose knowledge]
```

- `data-testid="task-knowledge"` on the section.
- Load up to 3 approved entries whose `SourceTaskId` is the selected task. Show count.
- Each entry is a link to its detail (`task-knowledge-entry`), carrying `data-entry-id` so the
  repeated id can be scoped to one entry.
- Empty: `Knowledge.TaskKnowledgeEmpty` with the Propose button.
- Loading: `task-knowledge-loading` two skeleton lines.
- Error: `task-knowledge-error` small red text with `Retry` (`task-knowledge-retry`).
- **Propose knowledge** (`task-knowledge-propose`) is visible to members/reviewers/Admin when the
  project is not archived. It opens `KnowledgeEditorDialog` with `Scope=Project`,
  `SourceKind=Task`, `SourceTaskId=task.Id`, and empty title/body. The user can change scope/role.
- The card does not show proposals; it shows approved entries only. The inbox is the place for
  pending items.
- The card must not cause a nested interactive element inside the task row; it is in the sidebar,
  separate from the row button.
- If the board is in Office view, no task card is rendered. The board header button remains in
  Board view only.

#### Board run panel (optional but specified)

The run evidence panel in the board sidebar may show a small link `Knowledge: n` when the selected
task's latest run has citations, linking to `/runs/{runId}`. This is not required for the
acceptance criteria; if implemented, use `board-run-knowledge-link` and keep it read-only.

### 13.3 Run detail injected-knowledge citations

Place a full-width section in `RunDetailPage.razor` immediately after the run summary/cost section
and before the status timeline. It renders for every run.

```text
┌────────────────────────────────────────────────────────────────────────────┐
│ KNOWLEDGE USED IN THIS RUN                                    Citations: 3 │
│ Citations are snapshots. A later edit or archive does not rewrite this run.  │
│                                                                            │
│ [K1]  Deploy gate must be green before merge          [Project] v2  [Review due] │
│       Source: Task: Build the deploy gate                     [Open entry] [Open source] │
│ [K2]  Use the preview worker for UI smoke tests       [Role: QA] v1  [Superseded since this run] │
└────────────────────────────────────────────────────────────────────────────┘
```

- `data-testid="run-knowledge"` on the section; `data-run-id`.
- Heading `Knowledge.CitationsHeading`; hint `Knowledge.CitationsHint`; count
  `Knowledge.CitationsCount` (`Citations: {0}` / `Citace: {0}`).
- Loading: `run-knowledge-loading` with two skeleton rows, `aria-busy="true"`; the run page still
  renders.
- Empty (recorded, none): `run-knowledge-empty` with `Knowledge.EmptyCitations`.
- Not recorded (old run): `run-knowledge-empty` with `Knowledge.CitationNotRecorded`.
- Error: `run-knowledge-error` red inline panel with `Knowledge.CitationLoadFailed` and
  `Knowledge.CitationRetry`; the rest of the run page remains.
- Each citation row `data-testid="run-knowledge-citation"` with `data-entry-id` and `data-scope`. A
  version or prompt marker attribute is rendered only when the persisted citation holds that
  snapshot; the current `KnowledgeCitation` row does not, so the view never invents them.
  - Marker: omitted until the citation row persists one; the title link and scope chip identify the row.
  - Title: link to `/knowledge/{projectId}/entries/{entryId}?version={EntryVersion}`;
    `data-testid="run-knowledge-citation-open"`.
  - Scope/role chip.
  - Version chip `Knowledge.CitationVersion`.
  - State markers:
    - `run-knowledge-citation-stale` + `Knowledge.CitationStale` when the cited version's
      ReviewAfter is due or `WasStaleAtInjection`.
    - `run-knowledge-citation-superseded` + `Knowledge.CitationSuperseded` with the successor
      link when the entry is now superseded.
    - `run-knowledge-citation-archived` + `Knowledge.CitationArchived` when the entry is now
      archived.
    - `run-knowledge-citation-changed` + `Knowledge.CitationChanged` when the cited version is
      older than the entry's current version.
  - Source link `run-knowledge-citation-source` → the source task or run. For a run source, use
    `/runs/{sourceRunId}?project={projectId}`; for a task source, use
    `/?project={projectId}&task={sourceTaskId}`. If the source is missing, show the missing copy
    without a link.
  - The title snapshot is always shown even if the entry link is unavailable. The row never
    disappears because the entry was archived or superseded.
- Ordering: injection order (marker order), then marker ordinal. Do not reorder by title.
- The section is read-only. No pin/archive buttons here; clicking the entry opens the curation
  page. A reviewer can act there.
- If the run has a project id, every link carries it. If not, use the run's project from the
  detail read.

### 13.4 Cross-links

- `Knowledge` nav → project page.
- A role row → role page.
- A citation → entry detail (possibly a historical version).
- An entry source → task (board) or run detail.
- A superseded entry → successor detail; a successor → superseded entry.
- A proposal → its entry after approval; a rejected/withdrawn proposal → create a new proposal.
- A board task card → entry detail.
- Back links: entry/proposal → inbox or project/role page as appropriate; do not use
  `javascript:history.back()`. Use real hrefs.
- **Source-task deep link:** `/` (the board) must accept `?project={projectId}&task={taskId}`.
  After the first snapshot loads, if the task exists and is visible, select it in the detail
  sidebar; keep the current/default board tab. If the task is unknown or not visible, ignore the
  parameter and render the board normally. This is the contract behind every
  `knowledge-entry-source-task` link. Add a rendering test for both the found and not-found cases.
  The parameter must not be persisted into other board links or the project switcher.

---

## 14. Localization catalog

### 14.1 Catalog wiring

- Add `public abstract KnowledgeText Knowledge { get; }` to `AtriumText`.
- Add `public static KnowledgeText Knowledge => Current.Knowledge;` to `UiText`.
- Add `public override KnowledgeText Knowledge { get; } = new();` to `EnglishText`.
- Add `public override KnowledgeText Knowledge { get; } = new CzechKnowledgeText();` to
  `CzechText`.
- Add `Nav.Knowledge` to `NavText` and override it in `CzechNavText`.
- English defaults live in `AtriumText.cs` (the existing pattern); every key is `virtual`.
- `CzechKnowledgeText` derives from `KnowledgeText` and overrides **every** key. The
  `LocalizationCatalogTests` parity test already reflects over the new group and fails on a
  missing key; add an explicit `KnowledgeCatalogTests` for the copy below.
- Use `string.Format(CultureInfo.CurrentCulture, ...)` for every format string. Never concatenate
  user-facing fragments.
- Stored role names use `UiText.Roles.Display`. Status/scope enum values, query values, routes,
  tags and test ids are never localized.
- Dates: `yyyy-MM-dd` for `ReviewAfter`; `yyyy-MM-dd HH:mm 'UTC'` for timestamps. No localized month
  names, so tests and screenshots are deterministic.
- Counts use a label plus a number, not an inflected noun after the number, to avoid Czech plural
  bugs: `Results: {0}`, `Citations: {0}`, `Entries: {0}`, `Agents with this role: {0}`.

### 14.2 EN/CS copy and keys

The table is the complete required copy for the new `Knowledge` group and `Nav.Knowledge`. Add
every row; do not leave an English string in the Czech catalog.

#### Page and section chrome

| Key | EN | CS |
| --- | --- | --- |
| `Nav.Knowledge` | Knowledge | Znalosti |
| `Knowledge.ProjectPageTitle` | AgentAtrium — Project knowledge | AgentAtrium — Znalosti projektu |
| `Knowledge.RolePageTitle` | AgentAtrium — Role knowledge | AgentAtrium — Znalosti role |
| `Knowledge.InboxPageTitle` | AgentAtrium — Proposal inbox | AgentAtrium — Schránka návrhů |
| `Knowledge.EntryPageTitle` | AgentAtrium — Knowledge entry | AgentAtrium — Záznam znalostí |
| `Knowledge.ProposalPageTitle` | AgentAtrium — Knowledge proposal | AgentAtrium — Návrh znalostí |
| `Knowledge.ProjectHeading` | Project knowledge | Znalosti projektu |
| `Knowledge.RoleHeading` | Role knowledge | Znalosti role |
| `Knowledge.InboxHeading` | Proposal inbox | Schránka návrhů |
| `Knowledge.ProjectSubtitle` | Curated guidance injected into every run in this project. Only approved entries are used. | Kurátorovaná doporučení vkládaná do každého běhu v tomto projektu. Používají se jen schválené záznamy. |
| `Knowledge.RoleSubtitle` | Guidance injected only for agents with the selected role. | Doporučení vkládaná jen agentům s vybranou rolí. |
| `Knowledge.InboxSubtitle` | New entries and edits waiting for a decision. A decision never changes the live entry until it is approved. | Nové záznamy a úpravy čekající na rozhodnutí. Rozhodnutí nezmění živý záznam, dokud není schváleno. |
| `Knowledge.Floor` | Floor 01 / Knowledge | Podlaží 01 / Znalosti |
| `Knowledge.ProjectContext` | Project | Projekt |
| `Knowledge.RoleKnowledgeFor` | Role knowledge: {0} | Znalosti role: {0} |
| `Knowledge.NavAria` | Knowledge sections | Sekce znalostí |
| `Knowledge.NavProject` | Project knowledge | Znalosti projektu |
| `Knowledge.NavRoles` | Role knowledge | Znalosti role |
| `Knowledge.NavInbox` | Proposal inbox | Schránka návrhů |
| `Knowledge.BackToProject` | Back to project knowledge | Zpět na znalosti projektu |
| `Knowledge.BackToInbox` | Back to proposal inbox | Zpět do schránky návrhů |

#### Actions and status

| Key | EN | CS |
| --- | --- | --- |
| `Knowledge.NewEntry` | New entry | Nový záznam |
| `Knowledge.NewRoleEntry` | New role entry | Nový záznam role |
| `Knowledge.OpenInbox` | Proposal inbox | Schránka návrhů |
| `Knowledge.SubmitProposal` | Submit for review | Odeslat k revizi |
| `Knowledge.SaveAndApprove` | Save and approve | Uložit a schválit |
| `Knowledge.ProposeEdit` | Propose edit | Navrhnout úpravu |
| `Knowledge.EditProposal` | Edit proposal | Upravit návrh |
| `Knowledge.Approve` | Approve | Schválit |
| `Knowledge.Reject` | Reject | Odmítnout |
| `Knowledge.Withdraw` | Withdraw | Stáhnout |
| `Knowledge.Pin` | Pin | Připnout |
| `Knowledge.Unpin` | Unpin | Odepnout |
| `Knowledge.ConfirmReview` | Confirm review | Potvrdit revizi |
| `Knowledge.Archive` | Archive | Archivovat |
| `Knowledge.Restore` | Restore | Obnovit |
| `Knowledge.Supersede` | Supersede | Nahradit |
| `Knowledge.Review` | Review | Zkontrolovat |
| `Knowledge.OpenEntry` | Open entry | Otevřít záznam |
| `Knowledge.OpenSource` | Open source | Otevřít zdroj |
| `Knowledge.ClearFilters` | Clear filters | Zrušit filtry |
| `Knowledge.Retry` | Retry | Zkusit znovu |
| `Knowledge.BackToCurrent` | Back to current version | Zpět na aktuální verzi |
| `Knowledge.UpdateProposal` | Update proposal | Aktualizovat návrh |
| `Knowledge.CreateNewProposal` | Create new proposal | Vytvořit nový návrh |
| `Knowledge.StatusApproved` | Approved | Schváleno |
| `Knowledge.StatusReviewDue` | Review due | K revizi |
| `Knowledge.StatusArchived` | Archived | Archivováno |
| `Knowledge.StatusSuperseded` | Superseded | Nahrazeno |
| `Knowledge.StatusPinned` | Pinned | Připnuto |
| `Knowledge.StatusPending` | Waiting for review | Čeká na revizi |
| `Knowledge.StatusRejected` | Rejected | Odmítnuto |
| `Knowledge.StatusWithdrawn` | Withdrawn | Staženo |
| `Knowledge.StatusStale` | Stale | Zastaralé |
| `Knowledge.StatusNew` | New entry | Nový záznam |
| `Knowledge.StatusEdit` | Edit | Úprava |
| `Knowledge.ActorHuman` | Human | Člověk |
| `Knowledge.ActorAgent` | Agent | Agent |

#### Search, filters, stats, pagination

| Key | EN | CS |
| --- | --- | --- |
| `Knowledge.SearchPlaceholder` | Search title, body, tags or source | Hledat v názvu, textu, štítcích nebo zdroji |
| `Knowledge.SearchAria` | Search knowledge | Hledat znalosti |
| `Knowledge.ClearSearch` | Clear search | Vymazat hledání |
| `Knowledge.FilterStatus` | Status | Stav |
| `Knowledge.FilterScope` | Scope | Rozsah |
| `Knowledge.FilterRole` | Role | Role |
| `Knowledge.FilterSort` | Sort | Řadit |
| `Knowledge.FilterAll` | All | Vše |
| `Knowledge.FilterClear` | Clear | Zrušit |
| `Knowledge.Filters` | Filters | Filtry |
| `Knowledge.ShowFilters` | Show filters | Zobrazit filtry |
| `Knowledge.HideFilters` | Hide filters | Skrýt filtry |
| `Knowledge.SortDefault` | Pinned, then review due, then newest | Připnuté, pak k revizi, pak nejnovější |
| `Knowledge.SortReviewDue` | Review due first | Nejprve k revizi |
| `Knowledge.SortUpdated` | Recently updated | Nedávno upravené |
| `Knowledge.SortTitle` | Title A–Z | Název A–Z |
| `Knowledge.SortOldest` | Oldest first | Nejstarší první |
| `Knowledge.SortNewest` | Newest first | Nejnovější první |
| `Knowledge.ResultsCount` | Results: {0} | Výsledky: {0} |
| `Knowledge.PageOf` | Page {0} of {1} | Strana {0} z {1} |
| `Knowledge.Previous` | Previous | Předchozí |
| `Knowledge.Next` | Next | Další |
| `Knowledge.RoleSelectorAria` | Choose a role | Vyberte roli |
| `Knowledge.RoleAgentCount` | Agents: {0} | Agentů: {0} |
| `Knowledge.StatApproved` | Approved | Schváleno |
| `Knowledge.StatReviewDue` | Review due | K revizi |
| `Knowledge.StatPinned` | Pinned | Připnuto |
| `Knowledge.StatPending` | Pending | Čekající |
| `Knowledge.StatProposals` | Waiting for review | Čeká na revizi |
| `Knowledge.StatProposalsHint` | Project and role proposals | Návrhy projektu i role |
| `Knowledge.StatNew` | New entries | Nové záznamy |
| `Knowledge.StatEdits` | Edits | Úpravy |
| `Knowledge.StatStale` | Stale | Zastaralé |

#### Empty and error copy

| Key | EN | CS |
| --- | --- | --- |
| `Knowledge.EmptyProject` | No project knowledge yet. Add the first entry so every run starts with the same context. | Zatím žádné znalosti projektu. Přidejte první záznam, aby každý běh začínal se stejným kontextem. |
| `Knowledge.EmptyRole` | No role knowledge for {0} yet. | Pro roli {0} zatím nejsou žádné znalosti. |
| `Knowledge.EmptyFiltered` | No entries match these filters. | Žádné záznamy neodpovídají filtrům. |
| `Knowledge.EmptyArchived` | No archived entries. | Žádné archivované záznamy. |
| `Knowledge.EmptyReviewDue` | Nothing needs a review. | Nic k revizi. |
| `Knowledge.EmptyInbox` | No proposals are waiting for a decision. | Žádné návrhy nečekají na rozhodnutí. |
| `Knowledge.EmptyInboxFiltered` | No proposals match these filters. | Žádné návrhy neodpovídají filtrům. |
| `Knowledge.EmptyVersions` | No approved versions yet. | Zatím žádné schválené verze. |
| `Knowledge.EmptySource` | No source recorded. | Zdroj není zaznamenán. |
| `Knowledge.EmptyCitations` | No persisted knowledge was injected into this run. | Do tohoto běhu nebyly vloženy žádné uložené znalosti. |
| `Knowledge.CitationNotRecorded` | Citations were not recorded for this run. | Citace pro tento běh nebyly zaznamenány. |
| `Knowledge.EmptyHistory` | No proposals recorded. | Nejsou zaznamenány žádné návrhy. |
| `Knowledge.LoadFailed` | Knowledge could not be read. | Znalosti se nepodařilo načíst. |
| `Knowledge.LoadFailedDb` | Knowledge could not be read from the database. | Znalosti se nepodařilo načíst z databáze. |
| `Knowledge.EntryNotFound` | This knowledge entry does not exist or you do not have access. | Tento záznam znalostí neexistuje nebo k němu nemáte přístup. |
| `Knowledge.ProposalNotFound` | This proposal does not exist or you do not have access. | Tento návrh neexistuje nebo k němu nemáte přístup. |
| `Knowledge.RoleNotFound` | This role does not exist in the project. | Tato role v projektu neexistuje. |
| `Knowledge.ProjectNotFound` | This project does not exist or you do not have access. | Tento projekt neexistuje nebo k němu nemáte přístup. |
| `Knowledge.SaveFailed` | The proposal could not be saved. | Návrh se nepodařilo uložit. |
| `Knowledge.DecisionFailed` | The decision could not be recorded. | Rozhodnutí se nepodařilo uložit. |
| `Knowledge.ActionFailed` | The action could not be completed. | Akci se nepodařilo dokončit. |
| `Knowledge.ConflictReload` | Someone else changed this entry. Reload and try again. | Někdo jiný změnil tento záznam. Načtěte stránku znovu a zkuste to. |
| `Knowledge.StaleProposal` | This entry changed after the proposal was written. Update the proposal before deciding. | Tento záznam se změnil po napsání návrhu. Před rozhodnutím návrh aktualizujte. |
| `Knowledge.Forbidden` | You do not have permission to do that. | K této akci nemáte oprávnění. |
| `Knowledge.AdminOnly` | Only an administrator can do that. | Tuto akci může provést jen administrátor. |
| `Knowledge.ReviewerOnly` | Only a reviewer or administrator can decide proposals. | O návrzích může rozhodnout jen recenzent nebo administrátor. |
| `Knowledge.AgentNoDecision` | Agents cannot approve or reject knowledge proposals. | Agenti nemohou schvalovat ani odmítat návrhy znalostí. |
| `Knowledge.RefreshFailed` | Refresh failed. Showing the last good result. | Obnovení selhalo. Zobrazuji poslední platný výsledek. |
| `Knowledge.CitationLoadFailed` | Injected knowledge could not be read. | Vložené znalosti se nepodařilo načíst. |
| `Knowledge.CitationRetry` | Reload this run to retry. | Znovu načtěte běh a zkuste to znovu. |
| `Knowledge.ProjectArchived` | This project is archived. Knowledge is read-only until the project is restored. | Tento projekt je archivovaný. Znalosti jsou až do obnovení projektu jen pro čtení. |
| `Knowledge.NoProject` | No project is persisted yet. Knowledge is available after the first project exists. | Zatím není uložen žádný projekt. Znalosti jsou dostupné po vytvoření prvního projektu. |
| `Knowledge.AccessDenied` | You do not have access to this project. | K tomuto projektu nemáte přístup. |

#### Entry detail, source and history

| Key | EN | CS |
| --- | --- | --- |
| `Knowledge.EntryEyebrow` | Knowledge entry | Záznam znalostí |
| `Knowledge.Curation` | Curation | Kurátorství |
| `Knowledge.Scope` | Scope | Rozsah |
| `Knowledge.ScopeProject` | Project | Projekt |
| `Knowledge.ScopeRole` | Role | Role |
| `Knowledge.Version` | Version | Verze |
| `Knowledge.VersionNumber` | Version {0} | Verze {0} |
| `Knowledge.CurrentVersion` | Current version | Aktuální verze |
| `Knowledge.ViewingVersion` | Viewing version {0} of {1}. This is not the live version. | Prohlížíte verzi {0} z {1}. Toto není živá verze. |
| `Knowledge.Body` | Body | Text |
| `Knowledge.MissingBody` | This version has no body. | Tato verze nemá text. |
| `Knowledge.Source` | Source | Zdroj |
| `Knowledge.SourceKind` | Source kind | Druh zdroje |
| `Knowledge.SourceManual` | Manual | Ručně |
| `Knowledge.SourceTask` | Task | Úkol |
| `Knowledge.SourceRun` | Run | Běh |
| `Knowledge.SourceTaskLink` | Task: {0} | Úkol: {0} |
| `Knowledge.SourceRunLink` | Run: {0} | Běh: {0} |
| `Knowledge.SourceTaskMissing` | The source task no longer exists. | Zdrojový úkol už neexistuje. |
| `Knowledge.SourceRunMissing` | The source run no longer exists. | Zdrojový běh už neexistuje. |
| `Knowledge.Tags` | Tags | Štítky |
| `Knowledge.NoTags` | No tags. | Bez štítků. |
| `Knowledge.ReviewAfter` | Review after | Revize po |
| `Knowledge.ReviewDueBanner` | Review due on {0}. Confirm this entry is still accurate or propose an edit. | Revize je splatná {0}. Potvrďte, že záznam je stále správný, nebo navrhněte úpravu. |
| `Knowledge.ReviewDueShort` | Review due {0} | K revizi {0} |
| `Knowledge.ReviewNoDate` | No review scheduled. | Revize není naplánována. |
| `Knowledge.ReviewConfirmed` | Review confirmed. Next review: {0}. | Revize potvrzena. Další revize: {0}. |
| `Knowledge.ReviewConfirmedNoDate` | Review confirmed. No next review scheduled. | Revize potvrzena. Další revize není naplánována. |
| `Knowledge.ConfirmReviewTitle` | Confirm this entry is still accurate | Potvrďte, že záznam je stále správný |
| `Knowledge.ConfirmReviewBody` | This records a human review at the current time. Set the next review date or leave it empty. | Tímto se zaznamená lidská revize v aktuálním čase. Nastavte datum další revize, nebo jej nechte prázdné. |
| `Knowledge.NextReviewDate` | Next review date (optional) | Datum další revize (nepovinné) |
| `Knowledge.ReviewNote` | Review note (optional) | Poznámka k revizi (nepovinné) |
| `Knowledge.Confirm` | Confirm | Potvrdit |
| `Knowledge.VersionHistory` | Version history | Historie verzí |
| `Knowledge.VersionHistoryHint` | Approved versions are immutable. Every decision keeps its author and time. | Schválené verze jsou neměnné. Každé rozhodnutí si zachovává autora a čas. |
| `Knowledge.VersionApprovedAt` | Approved {0} by {1} | Schváleno {0}, {1} |
| `Knowledge.VersionView` | View version | Zobrazit verzi |
| `Knowledge.VersionCurrentBadge` | Current | Aktuální |
| `Knowledge.ProposalHistory` | Proposal history | Historie návrhů |
| `Knowledge.ProposalHistoryHint` | Submitted and decided proposals for this entry. | Odeslané a rozhodnuté návrhy tohoto záznamu. |
| `Knowledge.SubmittedAt` | Submitted {0} by {1} | Odesláno {0}, {1} |
| `Knowledge.DecidedAt` | Decided {0} by {1} | Rozhodnuto {0}, {1} |
| `Knowledge.DecisionNote` | Decision note | Poznámka k rozhodnutí |
| `Knowledge.SupersededBy` | Superseded by {0} | Nahrazeno záznamem {0} |
| `Knowledge.Supersedes` | Supersedes {0} | Nahrazuje {0} |
| `Knowledge.ArchivedAt` | Archived {0} by {1} | Archivováno {0}, {1} |
| `Knowledge.PinnedAt` | Pinned {0} by {1} | Připnuto {0}, {1} |
| `Knowledge.CreatedAt` | Created {0} | Vytvořeno {0} |
| `Knowledge.UpdatedAt` | Updated {0} | Upraveno {0} |
| `Knowledge.CreatedBy` | Created by {0} | Vytvořil {0} |
| `Knowledge.ApprovedBy` | Approved by {0} | Schválil {0} |

#### Editor and dialogs

| Key | EN | CS |
| --- | --- | --- |
| `Knowledge.EditorNewTitle` | New knowledge entry | Nový záznam znalostí |
| `Knowledge.EditorEditTitle` | Edit knowledge entry | Upravit záznam znalostí |
| `Knowledge.EditorProposalTitle` | Propose a change | Navrhnout úpravu |
| `Knowledge.TitleLabel` | Title | Název |
| `Knowledge.TitlePlaceholder` | Short, specific guidance | Krátké a konkrétní doporučení |
| `Knowledge.BodyLabel` | Body (Markdown) | Text (Markdown) |
| `Knowledge.BodyHint` | Markdown only. Raw HTML, images and embedded content are not rendered. | Pouze Markdown. Surové HTML, obrázky a vložený obsah se nevykreslují. |
| `Knowledge.WriteTab` | Write | Psát |
| `Knowledge.PreviewTab` | Preview | Náhled |
| `Knowledge.PreviewEmpty` | Nothing to preview yet. | Zatím není co zobrazit. |
| `Knowledge.ScopeHint` | Project entries are injected into every run. Role entries are injected only for agents with the selected role. | Znalosti projektu se vkládají do každého běhu. Znalosti role se vkládají jen agentům s vybranou rolí. |
| `Knowledge.ScopeImmutable` | Scope and role cannot change after approval. Create a new entry and supersede this one. | Rozsah a roli nelze po schválení změnit. Vytvořte nový záznam a tento nahraďte. |
| `Knowledge.RoleHint` | Role knowledge is shared by every agent with this role in this project. | Znalosti role sdílí každý agent s touto rolí v tomto projektu. |
| `Knowledge.TagsHint` | Up to 10 tags. Lowercase letters, numbers and hyphens. | Nejvýše 10 štítků. Malá písmena, čísla a pomlčky. |
| `Knowledge.AddTag` | Add tag | Přidat štítek |
| `Knowledge.RemoveTag` | Remove tag {0} | Odebrat štítek {0} |
| `Knowledge.TagPlaceholder` | e.g. deployment | např. nasazení |
| `Knowledge.SourceHint` | Where this knowledge came from. The source stays linked on the entry. | Odkud tyto znalosti pocházejí. Zdroj zůstane na záznamu propojený. |
| `Knowledge.SelectTask` | Select a task | Vyberte úkol |
| `Knowledge.SelectRun` | Select a run | Vyberte běh |
| `Knowledge.NoTasks` | This project has no tasks. | Tento projekt nemá žádné úkoly. |
| `Knowledge.NoTaskMatches` | No tasks match. | Žádné úkoly neodpovídají. |
| `Knowledge.NoRuns` | This task has no runs. | Tento úkol nemá žádné běhy. |
| `Knowledge.TaskFilterPlaceholder` | Search tasks | Hledat úkoly |
| `Knowledge.ReviewAfterHint` | A due date reminds a human to re-check the entry. It never changes the status automatically. | Datum revize připomíná člověku, aby záznam znovu zkontroloval. Stav se tím automaticky nemění. |
| `Knowledge.Review90` | 90 days | 90 dní |
| `Knowledge.ReviewYear` | 1 year | 1 rok |
| `Knowledge.ReviewNone` | No review | Bez revize |
| `Knowledge.ValidationTitle` | Title is required and must be at most 120 characters. | Název je povinný a může mít nejvýše 120 znaků. |
| `Knowledge.ValidationBody` | Body is required and must be at most 20,000 characters. | Text je povinný a může mít nejvýše 20 000 znaků. |
| `Knowledge.ValidationTags` | Use at most 10 tags of 1–32 lowercase letters, numbers or hyphens. | Použijte nejvýše 10 štítků o délce 1–32 znaků: malá písmena, čísla nebo pomlčky. |
| `Knowledge.ValidationTask` | Choose a task for a task source. | Vyberte úkol pro zdroj typu úkol. |
| `Knowledge.ValidationRun` | Choose a run for a run source. | Vyberte běh pro zdroj typu běh. |
| `Knowledge.ValidationReviewAfter` | The review date must be today or later. | Datum revize musí být dnešní nebo pozdější. |
| `Knowledge.ValidationRole` | Choose a role for role knowledge. | Vyberte roli pro znalosti role. |
| `Knowledge.UnsavedTitle` | Discard changes? | Zahodit změny? |
| `Knowledge.UnsavedBody` | This entry has unsaved changes. | Tento záznam má neuložené změny. |
| `Knowledge.UnsavedReasonBody` | The rejection reason has not been saved. | Důvod odmítnutí nebyl uložen. |
| `Knowledge.Discard` | Discard | Zahodit |
| `Knowledge.KeepEditing` | Keep editing | Pokračovat v úpravách |

#### Proposal detail and decisions

| Key | EN | CS |
| --- | --- | --- |
| `Knowledge.ProposalNewTitle` | New entry proposal | Návrh nového záznamu |
| `Knowledge.ProposalEditTitle` | Edit proposal for {0} | Návrh úpravy záznamu {0} |
| `Knowledge.ProposalEyebrow` | Knowledge proposal | Návrh znalostí |
| `Knowledge.ProposedBy` | Proposed by {0} | Navrhl {0} |
| `Knowledge.CurrentContent` | Current | Aktuální |
| `Knowledge.ProposedContent` | Proposed | Navržené |
| `Knowledge.MetadataChanges` | Metadata changes | Změny metadat |
| `Knowledge.NoMetadataChanges` | No metadata changes. | Žádné změny metadat. |
| `Knowledge.ProposalStaleBanner` | This entry changed after the proposal was written. The proposal cannot be approved until it is updated. | Tento záznam se změnil po napsání návrhu. Návrh nelze schválit, dokud nebude aktualizován. |
| `Knowledge.ProposalDecidedApproved` | This proposal was approved. The entry is live. | Tento návrh byl schválen. Záznam je živý. |
| `Knowledge.ProposalDecidedRejected` | This proposal was rejected. The live entry did not change. | Tento návrh byl odmítnut. Živý záznam se nezměnil. |
| `Knowledge.ProposalDecidedWithdrawn` | This proposal was withdrawn. The live entry did not change. | Tento návrh byl stažen. Živý záznam se nezměnil. |
| `Knowledge.ApproveProposalTitle` | Approve proposal | Schválit návrh |
| `Knowledge.ApproveProposalBody` | This applies the proposed content and creates version {0}. | Tím se použije navržený obsah a vytvoří se verze {0}. |
| `Knowledge.RejectProposalTitle` | Reject proposal | Odmítnout návrh |
| `Knowledge.RejectProposalBody` | The proposal stays in history. The live entry does not change. | Návrh zůstane v historii. Živý záznam se nezmění. |
| `Knowledge.RejectReason` | Reason for rejection | Důvod odmítnutí |
| `Knowledge.RejectReasonHint` | 3–500 characters. The proposer sees this reason. | 3–500 znaků. Navrhovatel tento důvod uvidí. |
| `Knowledge.RejectReasonRequired` | Enter a reason of 3–500 characters. | Zadejte důvod o délce 3–500 znaků. |
| `Knowledge.WithdrawProposalTitle` | Withdraw proposal | Stáhnout návrh |
| `Knowledge.WithdrawProposalBody` | The proposal will not be reviewed. You can submit a new one. | Návrh nebude zkontrolován. Můžete odeslat nový. |
| `Knowledge.UpdateProposalTitle` | Update proposal | Aktualizovat návrh |
| `Knowledge.UpdateProposalBody` | The current proposal will be replaced by a new proposal based on the current entry. | Aktuální návrh bude nahrazen novým návrhem vycházejícím z aktuálního záznamu. |

#### Archive, restore and supersede

| Key | EN | CS |
| --- | --- | --- |
| `Knowledge.ArchiveTitle` | Archive knowledge entry | Archivovat záznam znalostí |
| `Knowledge.ArchiveBody` | The entry stops being injected into new runs. Existing citations and history stay readable. An administrator can restore it. | Záznam se přestane vkládat do nových běhů. Existující citace a historie zůstanou čitelné. Administrátor jej může obnovit. |
| `Knowledge.ArchiveConfirmLabel` | Type the entry title to confirm: {0} | Pro potvrzení napište název záznamu: {0} |
| `Knowledge.ArchiveConfirm` | Archive entry | Archivovat záznam |
| `Knowledge.ArchiveDone` | Entry archived. | Záznam byl archivován. |
| `Knowledge.RestoreTitle` | Restore knowledge entry | Obnovit záznam znalostí |
| `Knowledge.RestoreBody` | The entry becomes live again and is injected into new runs. | Záznam bude znovu živý a bude se vkládat do nových běhů. |
| `Knowledge.RestoreConfirm` | Restore entry | Obnovit záznam |
| `Knowledge.RestoreDone` | Entry restored. | Záznam byl obnoven. |
| `Knowledge.SupersedeTitle` | Supersede knowledge entry | Nahradit záznam znalostí |
| `Knowledge.SupersedeBody` | Choose the approved entry that replaces this one. The old entry stops being injected but stays in history. | Vyberte schválený záznam, který tento nahradí. Starý záznam se přestane vkládat, ale zůstane v historii. |
| `Knowledge.Successor` | Successor entry | Nástupnický záznam |
| `Knowledge.NoSuccessor` | No approved entry is available in the same scope. Approve a replacement first. | V tomto rozsahu není žádný schválený záznam. Nejprve schvalte náhradu. |
| `Knowledge.SupersedeReason` | Reason (optional) | Důvod (nepovinné) |
| `Knowledge.SupersedeConfirmLabel` | Type the entry title to confirm: {0} | Pro potvrzení napište název záznamu: {0} |
| `Knowledge.SupersedeConfirm` | Supersede entry | Nahradit záznam |
| `Knowledge.SupersedeDone` | Entry superseded. | Záznam byl nahrazen. |
| `Knowledge.ArchivedBanner` | Archived {0} by {1}. This entry is not injected into new runs. | Archivováno {0}, {1}. Tento záznam se nevkládá do nových běhů. |
| `Knowledge.SupersededBanner` | Superseded by {0} on {1}. Historical citations still point here. | Nahrazeno záznamem {0} dne {1}. Historické citace stále ukazují sem. |

#### Citations and entry points

| Key | EN | CS |
| --- | --- | --- |
| `Knowledge.CitationsHeading` | Knowledge used in this run | Znalosti použité v tomto běhu |
| `Knowledge.CitationsHint` | Citations are snapshots. A later edit or archive does not rewrite this run. | Citace jsou snímky. Pozdější úprava nebo archivace tento běh nepřepíše. |
| `Knowledge.CitationsCount` | Citations: {0} | Citace: {0} |
| `Knowledge.CitationMarker` | Citation {0} | Citace {0} |
| `Knowledge.CitationVersion` | v{0} | v{0} |
| `Knowledge.CitationStale` | Review was due {0} | Revize byla splatná {0} |
| `Knowledge.CitationSuperseded` | Superseded since this run by {0} | Od tohoto běhu nahrazeno záznamem {0} |
| `Knowledge.CitationArchived` | Archived since this run | Od tohoto běhu archivováno |
| `Knowledge.CitationChanged` | Entry changed since this run | Záznam se od tohoto běhu změnil |
| `Knowledge.SettingsRoleLink` | Knowledge | Znalosti |
| `Knowledge.SettingsRoleLinkAria` | Open knowledge for role {0} | Otevřít znalosti role {0} |
| `Knowledge.SettingsRoleCount` | Approved: {0} | Schváleno: {0} |
| `Knowledge.SettingsRolePending` | Waiting: {0} | Čeká: {0} |
| `Knowledge.BoardButton` | Knowledge | Znalosti |
| `Knowledge.BoardButtonAria` | Open project knowledge | Otevřít znalosti projektu |
| `Knowledge.BoardProposalCount` | Proposals: {0} | Návrhy: {0} |
| `Knowledge.TaskKnowledgeHeading` | Knowledge from this task | Znalosti z tohoto úkolu |
| `Knowledge.TaskKnowledgeCount` | Entries: {0} | Záznamy: {0} |
| `Knowledge.TaskKnowledgeEmpty` | No knowledge has been recorded from this task. | Z tohoto úkolu zatím nebyly zaznamenány žádné znalosti. |
| `Knowledge.TaskKnowledgePropose` | Propose knowledge | Navrhnout znalost |

#### Messages and misc

| Key | EN | CS |
| --- | --- | --- |
| `Knowledge.ProposalSubmitted` | Proposal submitted for review. | Návrh byl odeslán k revizi. |
| `Knowledge.EntryApproved` | Entry approved. | Záznam byl schválen. |
| `Knowledge.ProposalRejected` | Proposal rejected. | Návrh byl odmítnut. |
| `Knowledge.ProposalWithdrawn` | Proposal withdrawn. | Návrh byl stažen. |
| `Knowledge.EntryPinned` | Entry pinned. | Záznam byl připnut. |
| `Knowledge.EntryUnpinned` | Entry unpinned. | Záznam byl odepnut. |
| `Knowledge.EditProposed` | Edit submitted for review. | Úprava byla odeslána k revizi. |
| `Knowledge.VersionApplied` | Version {0} is now live. | Verze {0} je nyní živá. |
| `Knowledge.Loading` | Loading knowledge… | Načítání znalostí… |
| `Knowledge.LoadingInbox` | Loading proposals… | Načítání návrhů… |
| `Knowledge.LoadingEntry` | Loading entry… | Načítání záznamu… |
| `Knowledge.LoadingCitations` | Loading injected knowledge… | Načítání vložených znalostí… |
| `Knowledge.SearchShortcut` | Press / to search | Stiskněte / pro hledání |

### 14.3 Copy rules

- Sentence case for headings and buttons; status chips uppercase via CSS, not uppercase source
  strings. Stored source strings remain sentence case for screen readers.
- No emoji. The pin, source and scope markers are inline SVG or text glyphs with aria-hidden.
- No trailing periods on buttons, labels or chips. Periods in body copy are allowed.
- Czech uses formal "vy" only where the existing catalog does; the copy above is impersonal and
  avoids gendered verbs where possible.
- `Knowledge.RoleAgentCount` is `Agents: {0}` / `Agentů: {0}`. The number is a labelled count, not
  an inflected noun phrase, so no plural form is needed and both catalogs stay identical.
- Timestamps are rendered with the catalog format and `'UTC'` suffix, not the server's local zone.
- Error copy never includes a raw exception. The technical detail may be logged server-side but
  not rendered.

---

## 15. `data-testid` registry

All ids are kebab-case and stable across locales. Most ids are unique within a rendered page, but
list rows repeat by design: `knowledge-card` (and its `knowledge-card-*` children),
`knowledge-proposal-card` (and `knowledge-proposal-open`, `-kind`, `-status`, `-stale`, `-submitter`,
`-submitted`, `-approve`, `-reject`), `knowledge-version-row` / `knowledge-version-view`,
`knowledge-entry-proposal-open`, `run-knowledge-citation` (and its `-open`, `-source`, `-stale`,
`-superseded`, `-archived`, `-changed` children), `knowledge-source-task-option`, `task-knowledge-entry`,
and `settings-role-knowledge` / `settings-role-knowledge-count`. Every repeated id carries its parent
identity so a test can scope it: `data-entry-id`, `data-proposal-id`, `data-version`, `data-marker`,
`data-task-id` or `data-role-id`. Query the parent row first, then the child id. Do not reuse one id
for two different kinds of control, and do not rely on document-wide uniqueness for a repeated id.

### 15.1 Shell, nav and page header

| Test id | Element |
| --- | --- |
| `nav-knowledge` | Primary nav link. |
| `knowledge-page` | Page root. |
| `knowledge-nav` | Local section nav. |
| `knowledge-nav-project` | Project section link. |
| `knowledge-nav-roles` | Role section link. |
| `knowledge-nav-proposals` | Inbox section link. |
| `knowledge-nav-proposal-count` | Pending badge. |
| `knowledge-title` | Page H1. |
| `knowledge-project-context` | Project name/context line. |
| `knowledge-new-entry` | Project page primary create. |
| `knowledge-new-role-entry` | Role page primary create. |
| `knowledge-open-inbox` | Project page inbox button. |
| `knowledge-refresh` | Manual refresh. |
| `knowledge-loading` | Initial skeleton. |
| `knowledge-error` | Full-page error. |
| `knowledge-retry` | Error retry. |
| `knowledge-stale-banner` | Last-good banner. |
| `knowledge-forbidden` | Permission panel. |
| `knowledge-not-found` | Project/entry/proposal not found. |
| `knowledge-project-archived-banner` | Archived project banner. |

### 15.2 Stats and filters

| Test id | Element |
| --- | --- |
| `knowledge-stat-approved` | Approved stat. |
| `knowledge-stat-review-due` | Review-due stat. |
| `knowledge-stat-pinned` | Pinned stat. |
| `knowledge-stat-proposals` | Waiting stat. |
| `knowledge-search` | Search input. |
| `knowledge-search-clear` | Clear search. |
| `knowledge-filter-status` | Status select. |
| `knowledge-filter-scope` | Scope select. |
| `knowledge-filter-role` | Role select. |
| `knowledge-filter-sort` | Sort select. |
| `knowledge-filter-reset` | Clear all filters. |
| `knowledge-filter-toggle` | Mobile filter disclosure. |
| `knowledge-result-count` | Result count. |
| `knowledge-pagination` | Pagination container. |
| `knowledge-page-prev` | Previous page. |
| `knowledge-page-next` | Next page. |
| `knowledge-page-current` | Page text. |

### 15.3 List, role page and empty states

| Test id | Element |
| --- | --- |
| `knowledge-list` | Entry list. |
| `knowledge-card` | Entry card anchor. |
| `knowledge-card-status` | Status chips. |
| `knowledge-card-pin` | Pinned marker. |
| `knowledge-card-scope` | Scope chip. |
| `knowledge-card-role` | Role name. |
| `knowledge-card-tags` | Tag row. |
| `knowledge-card-source` | Source line. |
| `knowledge-card-updated` | Updated/version meta. |
| `knowledge-empty` | No entries. |
| `knowledge-empty-filtered` | No matches. |
| `knowledge-empty-archived` | No archived. |
| `knowledge-empty-review-due` | Nothing due. |
| `knowledge-role-select` | Role selector. |
| `knowledge-role-summary` | Role/agents line. |
| `knowledge-role-not-found` | Missing role panel. |
| `knowledge-role-empty` | No role entries. |

### 15.4 Inbox

| Test id | Element |
| --- | --- |
| `knowledge-inbox` | Inbox root. |
| `knowledge-inbox-list` | Proposal list. |
| `knowledge-inbox-stat-pending` | Pending stat. |
| `knowledge-inbox-stat-new` | New stat. |
| `knowledge-inbox-stat-edits` | Edits stat. |
| `knowledge-inbox-stat-stale` | Stale stat. |
| `knowledge-inbox-search` | Inbox search. |
| `knowledge-inbox-search-clear` | Inbox clear search. |
| `knowledge-inbox-filter-status` | Inbox status. |
| `knowledge-inbox-filter-scope` | Inbox scope. |
| `knowledge-inbox-filter-role` | Inbox role. |
| `knowledge-inbox-filter-sort` | Inbox sort. |
| `knowledge-inbox-filter-reset` | Inbox clear. |
| `knowledge-inbox-filter-toggle` | Inbox mobile filter disclosure. |
| `knowledge-inbox-result-count` | Inbox result count. |
| `knowledge-inbox-pagination` | Inbox pagination container. |
| `knowledge-inbox-page-prev` | Inbox previous page. |
| `knowledge-inbox-page-next` | Inbox next page. |
| `knowledge-inbox-page-current` | Inbox page text. |
| `knowledge-proposal-card` | Proposal card. |
| `knowledge-proposal-open` | Proposal title link. |
| `knowledge-proposal-kind` | New/edit chip. |
| `knowledge-proposal-status` | Status chip. |
| `knowledge-proposal-stale` | Stale chip. |
| `knowledge-proposal-submitter` | Proposer line. |
| `knowledge-proposal-submitted` | Submitted time. |
| `knowledge-proposal-approve` | Approve trigger; opens the approve dialog; repeats per card. |
| `knowledge-proposal-reject` | Reject trigger; opens the reject dialog; repeats per card. |
| `knowledge-inbox-empty` | Empty inbox. |
| `knowledge-inbox-empty-filtered` | Filtered empty. |
| `knowledge-inbox-loading` | Inbox skeleton. |
| `knowledge-inbox-error` | Inbox error. |

### 15.5 Entry detail

| Test id | Element |
| --- | --- |
| `knowledge-entry` | Entry root. |
| `knowledge-entry-title` | H1. |
| `knowledge-entry-status` | Status chips. |
| `knowledge-entry-scope` | Scope chip. |
| `knowledge-entry-role` | Role name. |
| `knowledge-entry-pinned` | Pinned chip. |
| `knowledge-entry-version` | Version chip. |
| `knowledge-entry-body` | Markdown body. |
| `knowledge-entry-details` | Details rail card. |
| `knowledge-entry-source` | Source card. |
| `knowledge-entry-source-task` | Task source link. |
| `knowledge-entry-source-run` | Run source link. |
| `knowledge-entry-tags` | Tags card. |
| `knowledge-entry-review` | Review card. |
| `knowledge-entry-review-after` | Review date. |
| `knowledge-entry-review-due` | Review-due marker. |
| `knowledge-entry-curation` | Admin curation card. |
| `knowledge-entry-edit` | Propose edit. |
| `knowledge-entry-pin` | Pin. |
| `knowledge-entry-unpin` | Unpin. |
| `knowledge-entry-confirm-review` | Confirm review. |
| `knowledge-entry-archive` | Archive. |
| `knowledge-entry-restore` | Restore. |
| `knowledge-entry-supersede` | Supersede. |
| `knowledge-entry-archived-banner` | Archived banner. |
| `knowledge-entry-superseded-banner` | Superseded banner. |
| `knowledge-entry-stale-banner` | Review-due banner. |
| `knowledge-entry-historical-banner` | Historical version banner. |
| `knowledge-entry-back-current` | Back to current. |
| `knowledge-entry-history` | Version history section. |
| `knowledge-entry-proposals` | Proposal history. |
| `knowledge-entry-proposal-open` | Proposal history link. |
| `knowledge-entry-not-found` | Not found. |
| `knowledge-entry-loading` | Skeleton. |
| `knowledge-entry-error` | Error. |
| `knowledge-version-list` | Version list. |
| `knowledge-version-row` | Version row. |
| `knowledge-version-current` | Current row. |
| `knowledge-version-view` | View version. |

### 15.6 Editor and dialogs

| Test id | Element |
| --- | --- |
| `knowledge-editor` | Dialog root. |
| `knowledge-editor-title` | Dialog title. |
| `knowledge-editor-close` | Close. |
| `knowledge-field-title` | Title input. |
| `knowledge-field-body` | Body textarea. |
| `knowledge-editor-write` | Write tab. |
| `knowledge-editor-preview` | Preview tab. |
| `knowledge-editor-preview-pane` | Preview. |
| `knowledge-field-scope` | Scope select. |
| `knowledge-field-role` | Role select. |
| `knowledge-field-tags` | Tags editor. |
| `knowledge-tag-input` | Tag input. |
| `knowledge-tag-add` | Add tag. |
| `knowledge-tag-remove` | Remove tag. |
| `knowledge-field-source-kind` | Source kind. |
| `knowledge-field-source-task` | Task combobox. |
| `knowledge-source-task-search` | Task search. |
| `knowledge-source-task-option` | Task option. |
| `knowledge-source-task-clear` | Clear task. |
| `knowledge-field-source-run` | Run select. |
| `knowledge-field-review-after` | Review date. |
| `knowledge-review-90` | +90 days. |
| `knowledge-review-year` | +1 year. |
| `knowledge-review-none` | No review. |
| `knowledge-editor-cancel` | Cancel. |
| `knowledge-editor-submit` | Submit. |
| `knowledge-editor-save-approve` | Save and approve. |
| `knowledge-editor-error` | Error summary. |
| `knowledge-editor-busy` | Busy status. |
| `knowledge-unsaved-dialog` | Unsaved dialog. |
| `knowledge-unsaved-discard` | Discard. |
| `knowledge-unsaved-keep` | Keep editing. |
| `knowledge-dialog` | Shared dialog root. |
| `knowledge-dialog-title` | Dialog title. |
| `knowledge-dialog-body` | Dialog body. |
| `knowledge-dialog-cancel` | Dialog cancel. |
| `knowledge-dialog-confirm` | Generic confirm. |
| `knowledge-dialog-error` | Dialog error. |
| `knowledge-dialog-busy` | Dialog busy. |
| `knowledge-review-next-date` | Next review date. |
| `knowledge-review-note` | Review note. |
| `knowledge-review-confirm` | Confirm review. |
| `knowledge-archive-name` | Archive typed title. |
| `knowledge-archive-confirm` | Archive confirm. |
| `knowledge-restore-confirm` | Restore confirm. |
| `knowledge-supersede-successor` | Successor select. |
| `knowledge-supersede-reason` | Supersede reason. |
| `knowledge-supersede-name` | Supersede typed title. |
| `knowledge-supersede-confirm` | Supersede confirm. |
| `knowledge-reject-dialog` | Reject dialog. |
| `knowledge-reject-reason` | Reject reason. |
| `knowledge-reject-confirm` | Reject confirm. |
| `knowledge-approve-dialog` | Approve dialog. |
| `knowledge-approve-note` | Optional approval note. |
| `knowledge-approve-confirm` | Approve confirm. |
| `knowledge-withdraw-dialog` | Withdraw dialog. |
| `knowledge-withdraw-confirm` | Withdraw confirm. |

### 15.7 Proposal detail

| Test id | Element |
| --- | --- |
| `knowledge-proposal` | Proposal root. |
| `knowledge-proposal-title` | H1. |
| `knowledge-proposal-status` | Status chip. |
| `knowledge-proposal-kind` | Kind chip. |
| `knowledge-proposal-submitter` | Proposer line. |
| `knowledge-proposal-current` | Current pane. |
| `knowledge-proposal-proposed` | Proposed pane. |
| `knowledge-proposal-metadata` | Metadata changes. |
| `knowledge-proposal-stale-banner` | Stale banner. |
| `knowledge-proposal-update` | Update proposal. |
| `knowledge-proposal-decided-banner` | Decided banner. |
| `knowledge-proposal-edit` | Edit pending proposal. |
| `knowledge-proposal-approve` | Approve. |
| `knowledge-proposal-reject` | Reject. |
| `knowledge-proposal-withdraw` | Withdraw. |
| `knowledge-proposal-copy` | Create new proposal. |
| `knowledge-proposal-back` | Back to inbox. |
| `knowledge-proposal-loading` | Skeleton. |
| `knowledge-proposal-error` | Error. |
| `knowledge-proposal-not-found` | Not found. |

### 15.8 Entry points

| Test id | Element |
| --- | --- |
| `settings-role-knowledge` | ProjectSettings role link. |
| `settings-role-knowledge-count` | Role link count. |
| `board-knowledge-button` | Board header Knowledge link. |
| `board-knowledge-proposal-count` | Board pending badge. |
| `task-knowledge` | Board selected-task card. |
| `task-knowledge-entry` | Task card entry link. |
| `task-knowledge-propose` | Task card propose. |
| `task-knowledge-loading` | Task card skeleton. |
| `task-knowledge-error` | Task card error. |
| `task-knowledge-retry` | Task card retry. |
| `run-knowledge` | Run detail citations section. |
| `run-knowledge-loading` | Citations skeleton. |
| `run-knowledge-empty` | Citations empty. |
| `run-knowledge-error` | Citations error. |
| `run-knowledge-citation` | Citation row. |
| `run-knowledge-citation-open` | Citation entry link. |
| `run-knowledge-citation-source` | Citation source link. |
| `run-knowledge-citation-stale` | Stale marker. |
| `run-knowledge-citation-superseded` | Superseded marker. |
| `run-knowledge-citation-archived` | Archived marker. |
| `run-knowledge-citation-changed` | Changed marker. |

---

## 16. Responsive layout

Breakpoints are Tailwind defaults: `sm` 640, `md` 768, `lg` 1024, `xl` 1280. Test at 360, 768,
1024 and 1440 px.

### 16.1 List pages (project and role)

- Page frame: `px-4 py-6` below `lg`, `px-6` at `lg`; `max-w-[1500px]` centered.
- Header: title block and actions stack below `md`; at `md` they are one row with actions at the
  end. Primary action does not shrink below 44 px height.
- Stats: 2 columns below `lg`, 4 columns at `lg`.
- Filters: search full width; at `md` the selects form a wrapped row; at `lg` one row. Below `md`
  the selects sit behind the `Filters` disclosure. The disclosure is a real `<button>` with
  `aria-expanded`/`aria-controls`.
- Cards: full width at every breakpoint. Metadata wraps; tags wrap; title truncates with a title
  attribute. No horizontal scroll.
- Pagination: stacked at <`sm`, inline at `sm`.
- Local nav: horizontally scrollable at <`md`; never truncated or hidden.

### 16.2 Inbox

- Stats: 2 columns below `md`, 4 at `md`.
- Cards: full width; actions wrap below the metadata. At <`sm`, `Open` is full width and
  Approve/Reject are two equal-width buttons.
- The decision dialogs are full-screen sheets below `md`; the body panes stack.

### 16.3 Entry detail

- <`lg`: one column: header, banners, body, metadata rail, version history.
- ≥`lg`: two columns `minmax(0,1fr) 340px`, gap 16 px. Body first in DOM so the reading order is
  correct; rail second. Version history spans the full width below both.
- The rail cards stack; no inner scroll trap. A long proposal/version history is below the body,
  not inside a fixed-height panel.
- Markdown tables/code scroll inside the card; the page does not.
- Action row wraps; destructive curation buttons are in the rail, not floating.

### 16.4 Editor

- <`md`: full-screen sheet, `h-full`, `max-w-none`, rounded corners removed. The footer is sticky
  at the bottom with Cancel and Submit; the body scrolls.
- ≥`md`: centered `max-w-3xl`, `max-h-[90vh]`, rounded 16 px. The footer is sticky inside the
  panel.
- Fields: one column below `md`; two columns at `md` for scope/role and source fields; title and
  body always full width. Tags wrap. The date input and quick buttons wrap.
- The preview pane is full width and scrolls independently; the editor itself does not grow past
  the viewport.

### 16.5 Run citations and board task card

- Citations: full width; each row is a two-column grid at `lg` (marker/title left, state/actions
  right), stacked below. Source links wrap.
- Board task card: full width of the 400 px sidebar; at <`xl` the sidebar is hidden, so the card
  is only in the desktop detail pane. On smaller screens the task detail is a drawer/page as it is
  today; the card follows the same container.
- The board header Knowledge button wraps with Search/New task; it never overflows.

### 16.6 Touch and zoom

- Every interactive target is at least 44×44 CSS px on touch, even if the visual chip is smaller
  (use padding).
- Text remains readable at 200% zoom; no fixed-height text containers clip copy.
- Focus rings are never clipped by `overflow-hidden`; use `ring-offset` and enough padding.

---

## 17. Focus, keyboard and ARIA behavior

### 17.1 Route changes

- On initial load and on a section/route change, move focus to the page H1 (`tabindex="-1"`) after
  the data renders. Do not focus a control that could be accidentally activated.
- Update `document.title` via `<PageTitle>`; screen readers announce the new title.
- Back/forward restores the URL state; focus still goes to the H1. Preserve the scroll position
  only within the same route, not across routes.

### 17.2 Search and filters

- `/` focuses the search input when focus is not in an input/textarea/select/contenteditable.
  Do not capture `/` in the editor or dialogs.
- Escape clears the search when the search input is focused; a second Escape does nothing.
- Typing is debounced; focus stays in the input. The results region is polite-live; it does not
  steal focus.
- Changing a select keeps focus on that select. After the results render, `aria-busy` is removed.
- The result count is announced but not focused.
- `Ctrl/Cmd+K` is reserved for the board task search; knowledge pages do not register it.

### 17.3 Cards and links

- A card is one anchor; the accessible name is the title plus status/scope. Do not put buttons
  inside the anchor.
- Focus ring: `outline-none ring-2 ring-[#38bdf8]/70 ring-offset-2 ring-offset-[#0b1120]`.
- The pin marker is `aria-hidden`; the card's accessible name includes "Pinned" via text, not the
  icon alone.
- Status chips are text; colour is secondary.
- Links to external sources open in a new tab with `rel="noopener noreferrer"`; the title text
  carries the destination.

### 17.4 Dialogs

- `role="dialog"` (editor, review, restore) or `role="alertdialog"` (archive, supersede, reject,
  withdraw, unsaved).
- `aria-modal="true"`, `aria-labelledby` the title, `aria-describedby` the body.
- Initial focus:
  - Editor: title input.
  - Reject: reason textarea.
  - Archive/supersede: typed-title input or successor select.
  - Withdraw/unsaved: Cancel/Keep editing (safe default).
  - Review: next date input.
  - Restore: Restore.
- Focus trap: Tab/Shift+Tab cycle inside; background is `inert`.
- Escape closes only when not busy. Destructive dialogs require the explicit Cancel/Close; the
  backdrop click is disabled while busy.
- Return focus to the element that opened the dialog. If that element no longer exists (for
  example after a deletion that cannot happen here), focus the page H1.
- Confirm buttons are disabled until the form is valid; the disabled state is visible and
  `aria-disabled` is not used in place of the native `disabled` for buttons.
- The typed-title confirmation is case-sensitive after trimming; the label shows the exact title.

### 17.5 Toasts and live regions

- Success: `role="status" aria-live="polite"`, visible for at least 5 seconds, dismissible.
- Error: `role="alert"`; do not auto-dismiss a blocking error.
- A toast never replaces the persistent inline message; both can exist.
- Do not announce the same content twice (avoid nested live regions).

### 17.6 Markdown accessibility

- Headings are real `h2`–`h4` inside the body; do not create multiple `h1`s. The page H1 is the
  entry title.
- Tables have `<th>` in the header row; no layout tables.
- Code blocks are `<pre><code>` with the language class; no keyboard trap.
- Links are distinguishable by underline, not colour alone.
- Raw HTML is escaped and read as text; no hidden interactive content.

### 17.7 Reduced motion and light mode

- Honor `prefers-reduced-motion: reduce`: disable skeleton pulse, toast fades/transforms and
  smooth scrolling.
- Use the shared tokens/classes so `html.light` overrides backgrounds, borders and text. New
  hardcoded colours must have a light-mode counterpart in `web/src/app.css`; the simplest path is
  to reuse the existing class recipes. Status accent colours keep their meaning in light mode.
- Verify contrast in both themes: body text at least 4.5:1, large text at least 3:1, focus ring
  visible on both `#0b1120` and the light background.

---

## 18. Requirement traceability

Every required action maps to a page, element and test id.

| Requirement | Page | Element | Test id | Spec |
| --- | --- | --- | --- | --- |
| Create a project entry | Project knowledge | New entry → editor → Submit | `knowledge-new-entry`, `knowledge-editor-submit` | §4.1, §9 |
| Create a role entry | Role knowledge | New role entry → editor | `knowledge-new-role-entry`, `knowledge-editor-submit` | §5.2, §9 |
| Create from a board task | Board task card | Propose knowledge | `task-knowledge-propose` | §13.2 |
| Propose an edit | Entry detail | Propose edit → editor | `knowledge-entry-edit`, `knowledge-editor-submit` | §7.5, §9 |
| Save and approve | Editor | Save and approve | `knowledge-editor-save-approve` | §9.4 |
| Approve | Inbox / proposal detail | Approve → shared approve dialog | `knowledge-proposal-approve`, `knowledge-approve-confirm` | §6.4, §8.3, §10.8 |
| Reject | Inbox / proposal detail | Reject → reason dialog | `knowledge-proposal-reject`, `knowledge-reject-confirm` | §6.4, §10.5 |
| Withdraw | Proposal detail | Withdraw → dialog | `knowledge-proposal-withdraw`, `knowledge-withdraw-confirm` | §8.3, §10.6 |
| Edit pending proposal | Proposal detail | Edit proposal | `knowledge-proposal-edit` | §8.3, §9.5 |
| Pin | Entry detail | Pin | `knowledge-entry-pin` | §7.5 |
| Unpin | Entry detail | Unpin | `knowledge-entry-unpin` | §7.5 |
| Confirm review | Entry detail / banner | Confirm review → dialog | `knowledge-entry-confirm-review`, `knowledge-review-confirm` | §7.4, §10.1 |
| Archive | Entry detail | Archive → typed dialog | `knowledge-entry-archive`, `knowledge-archive-confirm` | §7.5, §10.2 |
| Restore | Entry detail | Restore → dialog | `knowledge-entry-restore`, `knowledge-restore-confirm` | §7.5, §10.3 |
| Supersede | Entry detail | Supersede → successor + typed dialog | `knowledge-entry-supersede`, `knowledge-supersede-confirm` | §7.5, §10.4 |
| Search | Project/role/inbox | Search input | `knowledge-search`, `knowledge-inbox-search` | §11.1 |
| Filter by status | Project/role/inbox | Status select | `knowledge-filter-status`, `knowledge-inbox-filter-status` | §11.2 |
| Filter by scope | Project/inbox | Scope select | `knowledge-filter-scope`, `knowledge-inbox-filter-scope` | §11.2 |
| Filter by role | Project/inbox | Role select | `knowledge-filter-role`, `knowledge-inbox-filter-role` | §11.2 |
| Sort | Project/role/inbox | Sort select | `knowledge-filter-sort`, `knowledge-inbox-filter-sort` | §11.3 |
| History / versions | Entry detail | Version history | `knowledge-entry-history`, `knowledge-version-view` | §7.6 |
| Source link | Entry detail / citations | Source task/run link | `knowledge-entry-source-task`, `knowledge-entry-source-run`, `run-knowledge-citation-source` | §7.4, §13.3 |
| Role settings entry | ProjectSettings | Role row Knowledge link | `settings-role-knowledge` | §5.3, §13.1 |
| Board entry | Board header | Knowledge button | `board-knowledge-button` | §13.2 |
| Run citations | Run detail | Citations block | `run-knowledge`, `run-knowledge-citation` | §13.3 |
| Loading | Every page/section | Skeleton | `knowledge-loading` etc. | §12.1 |
| Empty | Every page/section | Empty panel | `knowledge-empty` etc. | §12.2 |
| Error | Every page/section | Error panel | `knowledge-error` etc. | §12.3 |
| Stale / ReviewAfter | List/detail/citations | Review due chip/banner | `knowledge-card`, `knowledge-entry-stale-banner`, `run-knowledge-citation-stale` | §12.4 |
| Superseded marker | List/detail/citations | Superseded chip/banner | `knowledge-entry-superseded-banner`, `run-knowledge-citation-superseded` | §12.5 |
| Permission visibility | All | Hidden controls + 403/404 | `knowledge-forbidden` | §2.4, §12.7 |

---

## 19. Implementation checklist and tests

### 19.1 New and changed files

New pages/components:

- `src/AgentAtrium.Web/Components/Pages/ProjectKnowledge.razor`
- `src/AgentAtrium.Web/Components/Pages/RoleKnowledge.razor`
- `src/AgentAtrium.Web/Components/Pages/KnowledgeInbox.razor`
- `src/AgentAtrium.Web/Components/Pages/KnowledgeEntryPage.razor`
- `src/AgentAtrium.Web/Components/Pages/KnowledgeProposalPage.razor`
- `src/AgentAtrium.Web/Components/Knowledge/KnowledgeNav.razor`
- `src/AgentAtrium.Web/Components/Knowledge/KnowledgeCard.razor`
- `src/AgentAtrium.Web/Components/Knowledge/KnowledgeStatusChip.razor`
- `src/AgentAtrium.Web/Components/Knowledge/KnowledgeFilters.razor`
- `src/AgentAtrium.Web/Components/Knowledge/KnowledgeEditorDialog.razor`
- `src/AgentAtrium.Web/Components/Knowledge/KnowledgeDecisionDialog.razor`
- `src/AgentAtrium.Web/Components/Knowledge/KnowledgeArchiveDialog.razor`
- `src/AgentAtrium.Web/Components/Knowledge/KnowledgeSupersedeDialog.razor`
- `src/AgentAtrium.Web/Components/Knowledge/KnowledgeVersionHistory.razor`
- `src/AgentAtrium.Web/Components/Knowledge/KnowledgeCitations.razor`
- `src/AgentAtrium.Web/Components/Knowledge/KnowledgeMarkdown.razor` (sanitized renderer)

Changed:

- `src/AgentAtrium.Web/Components/Layout/AppNavigation.razor` — Knowledge item.
- `src/AgentAtrium.Web/Components/Pages/ProjectSettings.razor` — role row link + counts.
- `src/AgentAtrium.Web/Components/Pages/Home.razor` — board header button + task card.
- `src/AgentAtrium.Web/Components/Pages/RunDetailPage.razor` — citations section.
- `src/AgentAtrium.Web/Localization/AtriumText.cs` — `KnowledgeText` defaults, `Nav.Knowledge`,
  `UiText.Knowledge`.
- `src/AgentAtrium.Web/Localization/EnglishText.cs` — group property.
- `src/AgentAtrium.Web/Localization/CzechText.cs` — group property + `CzechKnowledgeText`.
- `src/AgentAtrium.Web/Models/ProjectSettingsModels.cs` — role knowledge counts.
- `web/src/app.css` — `.atrium-prose`, light-mode overrides if needed.
- `docs/UI_POLISH.md` — navigation list, if the implementation adds the nav item.
- `docs/TESTING.md` — new rows.

New domain/infrastructure (separate task or same feature branch):

- `KnowledgeEntry`, `KnowledgeVersion`, `KnowledgeProposal`, `KnowledgeCitation`,
  `KnowledgeAuditEvent` entities, enums, EF configuration and migration.
- `KnowledgeQueryService`, `KnowledgeProposalService`, `KnowledgeCurationService`,
  `KnowledgeCitationService`.
- API endpoints listed in §2.5, with `ProjectApiAuthorization` capability checks.

### 19.2 Tests

| Test | Asserts |
| --- | --- |
| `KnowledgeCatalogTests` | EN/CS keys exist, Czech overrides every `KnowledgeText` property, representative copy matches §14.2, no English leak in a Czech render. |
| `KnowledgePageRenderingTests` | Project page renders header, stats, filters, cards, test ids; default `approved`; loading/empty/error; archived project read-only. |
| `KnowledgeRoleRenderingTests` | Role selector lists roles, navigates with role id, role page filters to role only, empty role copy. |
| `KnowledgeFilterTests` | Status/scope/role/search combine with AND; URL values round-trip; page resets; clear filters; diacritics-insensitive. |
| `KnowledgeInboxRenderingTests` | Inbox cards show kind/proposer/status; pending default; approve/reject visible only to reviewer/Admin; quick actions open the shared decision dialog. |
| `KnowledgeProposalRenderingTests` | New vs edit panes; metadata changes; stale banner and disabled approve; reject reason validation; withdraw; decided banners. |
| `KnowledgeEntryRenderingTests` | Markdown body sanitized (raw HTML escaped, images not rendered); source task/run links; version history; historical version read-only; stale/archived/superseded banners. |
| `KnowledgeEditorTests` | Create/edit prefill; scope/role lock; tags; source kind/task/run; ReviewAfter validation and quick buttons; submit/save-and-approve; 409 conflict; unsaved dialog. |
| `KnowledgePermissionTests` | Matrix from §2.4: Admin, reviewer, member, non-member, agent; project vs role approval; agent self-approval 403; Admin-only archive/restore/supersede; 404 for non-member. |
| `KnowledgeStateMachineTests` | Entry transitions; proposal transitions; no approve from stale base; version increments only on approval; review confirmation writes no version. |
| `KnowledgeCitationRenderingTests` | Run detail section renders citations in marker order; empty vs not-recorded; error; stale/superseded/archived/changed markers; source links; historical version link. |
| `KnowledgeEntryPointTests` | `settings-role-knowledge` href and count; `board-knowledge-button` href/count; task card propose prefill; `nav-knowledge` active state; ProjectSettings summary does not toggle on link click. |
| `KnowledgeDialogFocusTests` | Dialog roles, initial focus, focus trap, Escape, return focus, confirm disabled until typed title matches, unsaved dialog. |
| `KnowledgeLocalizationRenderingTests` | Czech page renders Czech headings/actions/errors; status chips translated; routes/test ids unchanged; dates deterministic. |
| `KnowledgeResponsiveContractTests` | Rendered classes include the expected breakpoint classes; no nested buttons in cards; touch target classes; no horizontal overflow contract. |

Add rows to `docs/TESTING.md` for every test above, with the user-visible path and the persisted
state it asserts. No feature is complete without the real interaction path: open the page, filter,
create, submit, approve/reject, archive/supersede, reload and assert the persisted state.

### 19.3 Documentation updates

- `docs/UI_POLISH.md` §Navigation: add Knowledge after Runs and keep the header height.
- `docs/UI_POLISH.md` §Settings density or a new subsection: role row Knowledge link.
- `docs/TESTING.md`: the test inventory above.
- Optionally link this document from `docs/SPEC.md` or `docs/ARCHITECTURE.md` as the UI contract for
  the knowledge feature.

### 19.4 Done definition

The implementation is done when:

1. Every test id in §15 exists on the rendered page in the specified locale and state.
2. Every required action in §18 works through the real UI and persists; the persisted state is
   re-read and shown.
3. Every page has loading, empty and error states, plus stale/superseded markers where applicable.
4. The permission matrix in §2.4 is enforced server-side and reflected in the UI; the non-member
   path is 404, not 403.
5. EN and CS render from the catalog with no English leak; the parity test is green.
6. The ProjectSettings, board and run detail entry points work and preserve the project id.
7. `dotnet build AgentAtrium.slnx` and `dotnet test AgentAtrium.slnx` pass.
8. `docs/TESTING.md` has a row for every new test and the feature is traceable to this document.
