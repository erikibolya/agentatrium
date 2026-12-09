# Project access: roles, membership and review permission

AgentAtrium has two global account roles and one per-project membership row.

| Role | Project access |
|---|---|
| `Admin` | Every project, every read and write. Membership is not required. |
| `User` | Only projects with a `ProjectMemberships` row for the account. |

The bootstrap/recovery administrator is always `Admin` and also receives an explicit membership
row for every project that existed before accounts, so the original sharing history stays auditable.

## 1. The persisted model

`ProjectMembership` (`src/AgentAtrium.Core/Domain/ProjectMembership.cs`) is the unique
`(ProjectId, AccountId)` relation:

| Column | Meaning |
|---|---|
| `Id` | UUIDv7 row id. |
| `ProjectId` / `AccountId` | The shared project and the account receiving access. |
| `CanReview` | When true the member may approve or reject reviewer-approved work. |
| `CreatedAt` / `UpdatedAt` | Audit timestamps for sharing and later permission changes. |
| `CreatedByAccountId` / `UpdatedByAccountId` | The administrator that shared or last changed the row. |

The unique index `ux_project_memberships_project_account` is the authority: a second share request
updates the same row instead of creating a duplicate. The migration is `AddProjectMemberships`.

A member without `CanReview` can still read the project board, runs, review evidence and reports,
and can submit tasks. The server refuses every review decision for that member.

## 2. What each capability needs

| Operation | Admin | User with membership | User without `CanReview` |
|---|---|---|---|
| Read board, runs, review evidence, metrics, autonomy status | allowed | allowed | allowed |
| Create a task or intake goal | allowed | allowed | allowed |
| Approve, reject or request changes on reviewer-approved work | allowed | allowed | **403** |
| Create a project | allowed | **403** | **403** |
| Edit project settings, hire/boost agents, archive/restore/delete | allowed | **403** | **403** |
| Start/pause/stop the loop, start/stop autonomy, regenerate a report | allowed | **403** | **403** |
| Manage the instance-wide worker registry | allowed | **403** | **403** |

A non-member is treated exactly like an unknown project: the API returns **404**, never a
project-existence confirmation. A member without the required capability receives **403**.

## 3. Submitting a task as a member

A member can queue a task directly from the board with **Submit task**. The form collects title,
description, acceptance criteria, role, priority (1–5), max attempts and an optional per-task
budget. The project is the board's active project, passed as a server parameter; the form has no
project or creator field, so a browser cannot forge either. The server re-checks
`ProjectCapability.SubmitTask` and writes `TaskItems.ProjectId`, `OwnerAccountId` and
`CreatedByAccountId` from the route and the authenticated account. The new row is `Ready`, so the
supervisor claims it like any other queued task.

The same operation is available over HTTP and is the path the tests exercise:

```http
POST /api/projects/{projectId}/tasks
{
  "title": "…",
  "description": "…",
  "acceptanceCriteria": "…",
  "roleId": "…",
  "priority": 2,
  "maxAttempts": 3,
  "budgetUsd": 1.25
}

GET /api/projects/{projectId}/tasks/{taskId}
```

The create request has no project id in its body. A non-member gets **404** on both routes; a
member reads only its own project's task. The chat **New request** path persists the same creator
and project on the Orchestrator goal.

## 4. Review decisions as a member

The run review panel appears for a reviewer-approved, latest, succeeded run whose task is still in
`Review`. A member with `CanReview` sees **Approve and merge**, **Request changes** and **Reject**;
a member without it never sees the controls, and every decision endpoint returns **403** even if
the hidden control is forged. An administrator always sees and may use the controls.

- **Approve** merges the run branch into the project default branch and moves the task to `Done`.
- **Reject** and **Request changes** require feedback. They record a decision row and return the
  task to `Ready` (or `Blocked` at the attempt budget) with the feedback; the worktree and branch
  stay for the next attempt.
- The decision is a `review.decision` approval with actor `human`. Task and run transitions remain
  owned by the supervisor's `ReviewDecisionCoordinator`; the UI never writes a status directly.

## 5. Enforcement layers

1. **HTTP API guard.** `ProjectApiAuthorization` runs before every project-, run- or
   autonomy-session-scoped endpoint, including task submission and read (`TaskApi`). It resolves the
   run/session to its project first, then checks the capability. A forged project or run id never
   reaches the handler.
2. **Services.** `TaskService`, `TaskIntakeService`, `ReviewService`, `AutonomySessionReviewService`,
   `ProjectSettingsService`, `ProjectService`, `ProjectDirectory`, `DashboardService`,
   `RunQueryService`, `LoopControlService`, `ProjectLifecycleService`, `WorkerRegistryService`,
   `TemporaryBoostService`, `AutonomySessionService` and `MetricsService` all check
   `IProjectAccess` themselves. List services filter to the visible project ids; single-project reads
   return `null`; writes return a typed refusal. Isolated unit tests may construct a service without
   the optional access dependency, but production always resolves the registered implementation.
3. **Blazor pages.** The board shows a denial instead of another project's data, project settings
   and worker settings are administrator-only, and the board hides loop, hire, boost and autonomy
   controls for a member. Hiding controls is only a convenience: every action still re-checks on the
   server.

The current identity comes from the cookie's account id (`ICurrentAccount`); in an interactive
circuit it falls back to the scoped `AuthenticationStateProvider`. The MCP machine principal is a
read-only full-instance reader: its project read is `Allowed` with `IsAdmin=false` and
`CanReview=false`, `IsAdminAsync` returns false, and it can never take a human write path.

## 6. Sharing a project

Sign in as an administrator and open `/settings/{projectId}`. The **People with access** panel:

1. lists every membership with its audit timestamps, actor and review permission;
2. **Grant access** takes the account's email address, optionally grants **Can decide reviews**,
   and persists the unique membership row; a malformed address and an unknown address are safe,
   distinct errors;
3. the review-permission button toggles `CanReview` without removing access;
4. **Revoke access** deletes the row. The next request from that account gets 404 for the project.

The same operations are available as administrator-only endpoints:

```http
GET    /api/accounts                                      # accounts that can be shared
GET    /api/projects/{projectId}/members
POST   /api/projects/{projectId}/members                  {"accountId":"…","canReview":true}
POST   /api/projects/{projectId}/members/by-email          {"email":"…","canReview":true}
DELETE /api/projects/{projectId}/members/{accountId}
```

All five endpoints re-check the administrator role server-side; a member calling them gets 403 and
a non-member gets 404. The account list is administrator-only because it contains email addresses.

## 5. Administrator user management

`/admin/users` is the administrator's account surface. It is paginated and shows each account's
display name, email, global role, status and project memberships with their audit timestamps.
The navigation link is rendered only for an Admin; a User who opens the URL directly gets a
forbidden panel with no account rows.

- **Promote/demote:** changes `Accounts.Role`. `RoleChangedAt` and `RoleChangedByAccountId` record
  the actor. The last active administrator cannot be demoted.
- **Deactivate:** sets `Accounts.DeactivatedAt` and `DeactivatedByAccountId`. The account cannot
  sign in and every cookie is revoked by a fresh security stamp. Projects, tasks, runs and
  memberships are retained; reactivation clears the marker. The last active administrator cannot
  be deactivated.
- **Offboard one project:** **Revoke access** deletes only that membership row.
- **Offboard everything:** deactivate the account, or revoke its memberships one by one.

The guard is transactional: it locks the active administrator rows with `FOR UPDATE` before the
count check, so two concurrent demotions/deactivations cannot both observe two administrators and
remove both.

The same operations are available as administrator-only endpoints:

```http
GET  /api/admin/users?page=1&pageSize=20
POST /api/admin/users/{accountId}/role    {"role":"Admin"|"User"}
POST /api/admin/users/{accountId}/active  {"active":false}
```

## 6. Revoking and offboarding

- **Revoke one project:** delete the membership row (panel or `DELETE` endpoint). The account keeps
  any other memberships.
- **Revoke everything:** delete all memberships for the account, or deactivate the account on
  `/admin/users`. Deactivation revokes cookies with the security stamp; an already-open circuit is
  revalidated within two minutes and immediately when the admin action notifies it.
- **Demote an administrator:** set `Accounts.Role = 'User'` through `/admin/users`. The next request
  re-reads the account role, so admin bypass stops immediately even with an old cookie; the account
  then sees only its membership rows. The last active administrator is protected.
- **Project deletion** cascades its membership rows. Account deletion is not part of the admin
  surface; deactivation keeps the account, project and run history.

## 7. Backfill and migration

`AddProjectMemberships` creates the table and its indexes; it does not rewrite project or task rows.
`AdminBootstrapService` (first start) and the recovery path assign every unowned project/task and
insert a `CanReview=true` membership for the bootstrap admin for every project. The backfill is
idempotent, so a second start or a recovery start only fills missing rows.

## 8. Tests

- `ProjectAuthorizationTests` — admin reads every project; a member reads only shared projects; a
  forged project/run id returns 404 for reads and task writes; a member without `CanReview` gets 403
  for a review decision; a member with `CanReview` and an admin reach the coordinator (validation
  400 on a minimal run); `ProjectDirectory`/`ProjectSettingsService` hide another project;
  membership sharing and revocation is administrator-only and unique.
- `AdminUserServiceTests` and `AdminUserApiTests` — the paginated user list, promotion/demotion,
  deactivation, the last-admin guard, email grants, duplicate grants, the project-list refresh,
  and the refusal of a regular user on the service and HTTP paths.
- `ProjectMembershipPageTests` — the project People panel shares by email, toggles `CanReview`
  through the rendered button and revokes; a regular user sees only the forbidden panel.
- `AdminBootstrapTests` — the bootstrap and recovery runs create the admin membership row.
- `AccountMigrationTests` — the combined migration chain and EF snapshot stay in sync.

See `docs/AUTH.md` for the account/cookie/allowlist contract and `docs/TESTING.md` for the full
inventory.
