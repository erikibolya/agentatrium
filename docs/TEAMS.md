# AgentAtrium — project teams, team-scoped roles and AI role authoring

Status: implementation contract, not implemented. This document changes no code. It is the
handoff for the teams slice: a project owns teams, every agent and task belongs to a team, roles
become optionally team-scoped, and the settings page gains team management and a read-only AI role
assistant.

Related reading: `docs/SPEC.md` §4 (core concepts), §5 (roles), §10 (data model) and §11 (UI);
`docs/ARCHITECTURE.md` §3.12 (project settings) and §3.6b (temporary boosts);
`docs/DEVELOPMENT_LOOP.md` (role library and settings); `docs/LOCALIZATION.md` (EN/CS catalog,
copy style and the Czech glossary); `docs/PROJECT_LIFECYCLE.md` §10.3 (`data-testid` convention);
`docs/METRICS.md` (role-scoped metrics); `docs/TEMPORARY_BOOSTS.md` (boosts); `docs/BOARD_TABS.md`
(board tabs); `docs/WORKERS.md` (worker command bridge, lanes and path mapping); `docs/TESTING.md`
(test policy and inventory).

Where this document and an older summary disagree about teams and role scope, this document wins.
Nothing else about the task lifecycle, review gate, queues or office geometry changes.

## 1. Decision summary

| Decision | Value |
|---|---|
| Team ownership | A `Team` belongs to exactly one `Project`. Cross-project teams are a non-goal. |
| Team presets | `Development`, `Marketing`, `HR`, `Accounting`, `Custom`. A preset only prefills fields; it never constrains edits. |
| Default team | Exactly one per project, `IsDefault = true`, created by the migration for every existing project and by project creation afterwards. |
| Agent scope | `AgentInstance.TeamId` is required. Every agent belongs to one team in its own project. |
| Task scope | `TaskItem.TeamId` is required. A task belongs to one team for its whole life and can never change team. |
| Intake | The New request composer chooses a team. The goal is always the team's `Orchestrator` role; the composer has **no** role picker. |
| Role scope | `Role.TeamId` is nullable. `NULL` is the shared role library; a non-null value scopes the role to one team. |
| Role scope changes | Immutable after creation. A shared role never becomes a team role and a team role never becomes shared or moves team. |
| Boost scope | `TemporaryBoost.TeamId` is required. A boost adds temporary agents to one team only. |
| Reviewer | Resolved per task team: the task team's role with the configured name, then the shared role with that name, then the same order for `Supervisor:ReviewerRoleName`. A role scoped to another team is never used. |
| Writes | Teams, agent placement and roles are administrator-only, using the existing `IsAdminOrSystemAsync` boundary. Project members may read. |
| AI role assistant | Read-only, one round trip, human confirmation required. It runs as a dedicated neutral OpenCode agent and never writes a role, an audit row or a database row. |
| Localization | Every new label, state and error has an English and a Czech catalog entry. Test IDs and identifiers stay English. |
| Budgets | Per-team budgets are a non-goal. Project, daily and task budgets are unchanged. |

No design question is left open in this document. Where a number is given, it is a hard server
cap; the UI may enforce a smaller one but the server is authoritative.

## 2. Terms

| Term | Meaning |
|---|---|
| **Team** | A durable, project-scoped group of agents, tasks and roles: `Teams` row. |
| **Default team** | The single team with `IsDefault = true` in a project. It cannot be archived and is the backfill target. |
| **Shared role** | A `Roles` row with `TeamId IS NULL`. Usable by every team in every project, as today. |
| **Team role** | A `Roles` row with `TeamId` set. Usable only by agents and tasks of that team. |
| **Team member** | An `AgentInstance` whose `TeamId` equals the team. Temporary externalists count while active. |
| **Team task** | A `TaskItem` whose `TeamId` equals the team. |
| **Staffed** | The team has at least one `AgentInstance` row, including an inactive retained temporary agent. |
| **Active team** | `Teams.ArchivedAt IS NULL`. |
| **Archived team** | `Teams.ArchivedAt IS NOT NULL`. New claims, hires and role writes are refused; history is kept. |
| **Administrator** | The first-party account boundary used by `ProjectSettingsService.IsAdminOrSystemAsync` (`AccountRole.Admin` or the system actor). |
| **Role assistant** | The read-only OpenCode session that drafts one role from a human brief and context. |

## 3. Data model

### 3.1 `Team`

New Core entity `AgentAtrium.Core.Domain.Team`, table `Teams`.

| Field | Type | Rules |
|---|---|---|
| `Id` | `uuid` PK | `Guid.NewGuid()`, never reused. |
| `ProjectId` | `uuid` NOT NULL | FK → `Projects.Id`, `ON DELETE RESTRICT`. A team cannot outlive its project, but project delete removes teams explicitly (see §4.6). |
| `Name` | `character varying(60)` NOT NULL | Trimmed. 1–60 characters. Unique per project case-insensitively, including archived teams. May contain letters, digits, spaces and the punctuation `. , ' & + / -`. Control characters and leading/trailing whitespace are rejected. Display name; may change. |
| `Slug` | `character varying(60)` NOT NULL | `^[a-z0-9]+(?:-[a-z0-9]+)*$`. Unique per project (`ux_teams_project_slug`). Immutable after creation. Reserved: `shared`, `all`. |
| `Color` | `character varying(7)` NOT NULL | Lower-case `^#[0-9a-f]{6}$`. Default `#38bdf8`. The UI offers the palette `#38bdf8`, `#f472b6`, `#a3e635`, `#fbbf24`, `#a78bfa`, `#34d399`, `#f87171`, `#94a3b8`; the server accepts any valid hex. |
| `Icon` | `character varying(32)` NOT NULL | One of `code`, `megaphone`, `people`, `calculator`, `briefcase`, `wrench`, `folders`, `sparkles`. Default `code`. |
| `Description` | `character varying(400)` NULL | Trimmed, plain text; empty becomes `NULL`. Newlines allowed. |
| `Preset` | `character varying(32)` NOT NULL | `Development`, `Marketing`, `HR`, `Accounting`, `Custom`. Default `Custom`. Audit/display metadata only; renaming a team never changes it. |
| `IsDefault` | `boolean` NOT NULL | Exactly one `true` per project. Set by creation and the Make default action only. |
| `ArchivedAt` | `timestamp with time zone` NULL | `NULL` = active. The partial unique/index rules below apply to active teams. |
| `CreatedAt` | `timestamp with time zone` NOT NULL | Set from the injected `TimeProvider` at insert. |
| `UpdatedAt` | `timestamp with time zone` NOT NULL | Set on every successful team write. |

Indexes and constraints:

- `ux_teams_project_slug`: unique `("ProjectId", "Slug")`.
- `ux_teams_project_name_key`: raw-SQL unique index on `("ProjectId", lower(btrim("Name")))`;
  it is intentionally not duplicated in the EF model, like the M2 queue indexes.
- `ux_teams_project_default`: raw-SQL partial unique index on `("ProjectId") WHERE "IsDefault"`;
  this makes a second default team unrepresentable.
- `ix_teams_project_active`: `("ProjectId") WHERE "ArchivedAt" IS NULL`.
- `ux_teams_id_project`: unique `("Id", "ProjectId")`; the target of the composite foreign keys
  below. `Id` is already unique; this alternate key exists so the database can prove that an
  agent or task and its team are in the same project.
- Check constraints: `"Color" ~ '^#[0-9a-f]{6}$'`, `"Slug" ~ '^[a-z0-9]+(-[a-z0-9]+)*$'`, and
  `"Name" <> ''`.

### 3.2 `TeamId` additions

| Table / entity | Column | Nullability | FK and index |
|---|---|---|---|
| `Agents` (`AgentInstance`) | `TeamId` | `uuid` NOT NULL after backfill | Composite FK `("TeamId", "ProjectId")` → `Teams("Id", "ProjectId")`, `ON DELETE RESTRICT`; `ix_agents_team_id` on `("TeamId")`. |
| `TaskItems` (`TaskItem`) | `TeamId` | `uuid` NOT NULL after backfill | Composite FK `("TeamId", "ProjectId")` → `Teams("Id", "ProjectId")`, `ON DELETE RESTRICT`; `ix_tasks_team_id` on `("TeamId")`. |
| `Roles` (`Role`) | `TeamId` | `uuid` NULL | FK → `Teams.Id`, `ON DELETE RESTRICT`; `ix_roles_team_id`. `NULL` means the shared library. |
| `TemporaryBoosts` (`TemporaryBoost`) | `TeamId` | `uuid` NOT NULL after backfill | Composite FK `("TeamId", "ProjectId")` → `Teams("Id", "ProjectId")`, `ON DELETE RESTRICT`; `ix_boosts_team_id`. |

EF mappings:

- `Team` has `Project`, `Agents`, `Tasks`, `Roles` and `TemporaryBoosts` navigations, all
  collection navigations on `Project`/`Team` as appropriate. `AgentInstance.Team`,
  `TaskItem.Team`, `Role.Team` and `TemporaryBoost.Team` reference navigations are nullable in
  the CLR for role only; the others are required (`null!`).
- The composite FKs use `HasPrincipalKey(team => new { team.Id, team.ProjectId })` and
  `HasForeignKey(row => new { row.TeamId, row.ProjectId })`. Do not replace them with two
  independent single-column FKs.
- `Team.ArchivedAt` maps to `timestamp with time zone`; `IsDefault` is `boolean`.

### 3.3 Role scope and role-name uniqueness

`Roles` previously had a global unique index on `Name` (`IX_Roles_Name`). Team scoping replaces it:

- Drop `IX_Roles_Name`.
- `ux_roles_shared_name`: raw-SQL unique index on `lower(btrim("Name")) WHERE "TeamId" IS NULL`.
  There is exactly one shared role per name, so `Reviewer`, `Programmer`, … keep their global
  identity.
- `ux_roles_team_name`: raw-SQL unique index on `("TeamId", lower(btrim("Name")))
  WHERE "TeamId" IS NOT NULL`. Two different teams may both have a role named `Reviewer`; one
  team may not have two.
- Names are stored with surrounding whitespace trimmed and otherwise exactly as typed; only
  comparison is case-insensitive and uses the trimmed value. Role names are never
  translated. `Role.Name` keeps the existing `character varying(120)` column and the cap is
  1–120 characters, so no column change and no pre-existing name is shortened. `Role.AgentName`
  (120) and `Role.Model` (200) keep their current columns, and the prompt keeps `text`.
- `Role.PermissionsJson` is already a `jsonb` column (`AtriumDbContext` line 133; the `Initial`
  migration creates it as `jsonb`), not `text`. This slice keeps `jsonb` and changes no column.
  Postgres `jsonb` normalises key order, whitespace, escapes and numeric spelling, so the stored
  value is semantically equal to the validated object, never byte-identical to the editor text.
  Validation therefore always operates on the parsed object (§6.3), and a round-trip read may
  re-serialise the object; the UI never compares stored JSON against the textarea text. Duplicate
  keys are rejected before the write because `jsonb` would otherwise keep the last value silently.

### 3.4 Integrity rules the database cannot express

These are service rules, and the claim predicate carries the cheap subset as a defence in depth:

1. `Role.TeamId IS NULL` or the task's `TeamId` equals `Role.TeamId`; a team role can never own a
   task in another team. The claim adds `AND (role."TeamId" IS NULL OR role."TeamId" = t."TeamId")`.
2. `AgentInstance.TeamId` equals the task's `TeamId` for a claim; a shared role can be staffed in
   several teams, but a task in team A is never claimed by an agent in team B.
3. A team role may only be assigned to an agent whose `TeamId` is that role's team.
4. A team's project is the project of every agent, task, role and boost that references it; the
   composite FKs enforce this where a `ProjectId` is present.
5. `TaskItem.TeamId` and `Role.TeamId` never change after creation. A team role never changes
   scope; see §6.1.

## 4. Migration and backfill

New EF migration `AddProjectTeams`. It upgrades every database the product can produce and never
deletes or merges a row. A hand-edited database that already violates a new uniqueness invariant
fails the documented pre-check with a clear message instead of being repaired silently.

### 4.1 Schema steps

1. Create `Teams` with the columns, checks and indexes in §3.1 (including the raw-SQL name and
   default indexes and the `(Id, ProjectId)` alternate key).
2. Add `Agents.TeamId` (`uuid NULL`), `TaskItems.TeamId` (`uuid NULL`),
   `TemporaryBoosts.TeamId` (`uuid NULL`) and `Roles.TeamId` (`uuid NULL`), with their indexes.
3. Create the indexes now; the foreign keys are added in §4.6 after the backfill, so the migration
   never fails on a half-populated nullable column.
4. Drop `IX_Roles_Name` and create `ux_roles_shared_name` and `ux_roles_team_name` from §3.3. The
   existing rows are all shared and already globally unique, so the shared index builds without
   repair; no team role exists yet. Before dropping `IX_Roles_Name`, a pre-check counts rows that
   would collide under `lower(btrim("Name"))`; if any exist, the migration fails with a message
   naming the roles, and the operator renames one. Create both indexes once `Roles.TeamId` exists.
   The migration never merges two role identities.

### 4.2 Default-team backfill

For every existing `Projects` row, in `"CreatedAt"`/`"Id"` order (a deterministic order is useful
for logs only; each insert is per project):

| Field | Backfilled value |
|---|---|
| `Id` | new `uuid` |
| `ProjectId` | the project id |
| `Name` | `Development` |
| `Slug` | `development` |
| `Color` | `#38bdf8` |
| `Icon` | `code` |
| `Description` | `NULL` |
| `Preset` | `Development` |
| `IsDefault` | `true` |
| `ArchivedAt` | `NULL` |
| `CreatedAt`, `UpdatedAt` | migration time (`now()`) |

The name `Development` is the preset label; it is stored as data and may be renamed later. The
seeded roles remain shared: the migration does **not** set `Roles.TeamId`; every existing
`Roles.TeamId` stays `NULL`.

### 4.3 Agent backfill

Every `Agents` row gets `ProjectId`'s default team:

```sql
UPDATE "Agents" AS a
SET "TeamId" = t."Id"
FROM "Teams" AS t
WHERE t."ProjectId" = a."ProjectId"
  AND t."IsDefault"
  AND a."TeamId" IS NULL;
```

This includes permanent agents, active temporary agents and inactive retained temporary agents.
No agent row is updated twice, no desk changes, no role changes, no run or task changes.

### 4.4 Task backfill

Every `TaskItems` row gets the team implied by its role when that role is a team role, otherwise
the project default team:

```sql
UPDATE "TaskItems" AS task
SET "TeamId" = COALESCE(
    (SELECT role."TeamId" FROM "Roles" AS role WHERE role."Id" = task."RoleId"),
    (SELECT team."Id" FROM "Teams" AS team
      WHERE team."ProjectId" = task."ProjectId" AND team."IsDefault"))
WHERE task."TeamId" IS NULL;
```

Both subqueries are scalar: a role id is unique, and §4.2 guarantees exactly one default team per
project. The statement deliberately does not put the UPDATE target inside a `FROM ... JOIN ... ON`
clause. After teams exist, a team role can only exist in its own team, so the role branch is
correct for every future row; in the upgrade database every role is shared, so the default team is
used. A task with a null `RoleId` also gets the default team.

### 4.5 Boost backfill

Every `TemporaryBoosts` row gets the project default team; its temporary agents received the same
team in §4.3. An active boost therefore continues to target the default team after the upgrade.

### 4.6 Tighten and delete order

1. Alter `Agents.TeamId`, `TaskItems.TeamId` and `TemporaryBoosts.TeamId` to `NOT NULL` after the
   updates. `Roles.TeamId` stays nullable.
2. Add the composite foreign keys and the single role FK. If any row still has a null or foreign
   team, the migration fails rather than repairing silently; the pre-check counts are logged.
3. Update the project permanent-delete transaction (`ProjectLifecycleService`) to delete rows in
   this order before deleting the project: `Approvals`, `RunEvents`, `Runs`, `TaskItems`,
   `TemporaryBoostEvents`, `TemporaryBoosts`, `Agents`, team-scoped `Roles` belonging to the
   project's teams, `Teams`, `ProjectLoops`, then `Projects`. This keeps the new Restrict foreign
   keys honest without a cascade that could delete shared roles or another team's data. Shared
   roles are never deleted with a project.
4. Update `AtriumSeeder` and project creation so a new project gets the same default team in the
   same transaction as the `Projects` row and before any agent or task is inserted. The default
   Aria/Milo/Nova/Iris/Lina roster and every seeded demo agent are inserted with that team's
   `TeamId`. The seeded roles stay shared.
5. Update the demo seed's task rows in the same change. `AtriumSeeder` inserts exactly ten demo
   `TaskItem` rows when `IncludeDemoData` is true (`Scaffold the AgentAtrium solution`, `Set up
   Postgres, EF Core and migrations`, `Wire the OpenCode event stream`, `Plan the supervisor loop`,
   `Design the office view`, `Add the review gate`, `Review the database schema`, `Draft the
   README`, `Write supervisor integration tests`, `Add budget guards`). Every one of them is
   created with `TeamId = <default team id>` of the seeded project, including the `Done`,
   `Review` and `Backlog` rows. Because `TaskItems.TeamId` is `NOT NULL` after §4.6, leaving any of
   the ten without a team would make a fresh demo seed fail. The `IncludeDemoData = false` path
   creates no task rows, so it needs no task backfill. The seeded demo roles are shared; no demo
   task gets a team role.

### 4.7 What is preserved

- Every existing agent keeps its id, role, model override, display name, initials, colour, avatar,
  desk, state, current task, cost and run history. Only `TeamId` is added.
- Every existing task keeps its id, role, title, status, attempts, dependencies, work scope,
  budget and runs. Only `TeamId` is added.
- Every existing role keeps its id, name, agent name, model, prompt and permissions. Only
  `TeamId` is added (`NULL`).
- Every existing boost keeps its tasks, roles, agents, status and audit events. Only `TeamId` is
  added.
- No run, event, approval, evidence file, worktree or branch is touched.

### 4.8 Down

`Down`, in order: drop the agent, task and boost foreign keys, then their `TeamId` columns (the
assignments are lost); drop `ux_roles_shared_name` and `ux_roles_team_name` **before** clearing
`Roles.TeamId`, because a team role and a shared role may share a name and the still-active shared
index would reject the update; then set `Roles.TeamId = NULL`, drop the role foreign key and column
(team scope is lost and every role becomes shared); drop the remaining team indexes; drop `Teams`;
recreate `IX_Roles_Name`. The recreate fails with a clear message if two former team roles now share
a name, and the whole `Down` rolls back; the operator renames or deletes those roles first (the same
pre-check and message as §4.1). A successful downgrade loses every team assignment (agents, tasks,
boosts) and every team role scope; take a backup before downgrading a real installation. The
document deliberately does not claim that the data repair is reversible.

## 5. Team CRUD

All operations live in a new Web service `TeamSettingsService` (the read/write boundary, like
`ProjectSettingsService`) and are called from `/settings/{projectId}`. Every write validates,
persists, re-reads and returns the re-read state; the component never renders an optimistic
value. Writes require `IsAdminOrSystemAsync`; a read-only member gets a typed `AdminOnly` failure
and the read-only UI. Every write also requires the project to exist and be active: an archived
project returns `ProjectArchived` and changes nothing.

### 5.1 Create

`CreateTeamAsync(projectId, input)`:

- Requires a name and a valid slug (auto-derived when omitted). The slug is derived from the name
  by stripping Czech/Latin diacritics, lower-casing, replacing runs of non-`[a-z0-9]` with `-`,
  trimming `-`, and falling back to `team-<8 lower-case hex>` when nothing remains. A duplicate
  derived slug gets `-2`, `-3`, … until free.
- `Preset` defaults to `Custom`. A preset prefill is a client-side convenience; the same server
  validation applies. Preset defaults:

  | Preset | Prefilled name | Slug | Icon | Colour |
  |---|---|---|---|---|
  | `Development` | Development | `development` (or the next free suffix) | `code` | `#38bdf8` |
  | `Marketing` | Marketing | `marketing` | `megaphone` | `#f472b6` |
  | `HR` | HR | `hr` | `people` | `#a3e635` |
  | `Accounting` | Accounting | `accounting` | `calculator` | `#fbbf24` |
  | `Custom` | empty | derived | `folders` | `#94a3b8` |

  The preset never freezes the name, colour, icon or description; all remain editable. Preset
  prefill values are data (the English names and slugs in the table) and do not change with the UI
  language; only the preset button label is localized.
- The project must exist and be active; an archived project refuses every team write.
- The project-creation transaction inserts the default team with `IsDefault = true` before any
  agent or task (§4.6). `CreateTeamAsync` never runs on an empty project: a project with zero
  teams is `TeamInvariantBroken` (§5.3), and every team created through this call is
  `IsDefault = false`; the UI can call Make default afterwards.
- Unique name/slug conflicts return a typed failure; no partial row is written.

### 5.2 Edit

`UpdateTeamAsync(projectId, teamId, input)` edits `Name`, `Color`, `Icon` and `Description` only.
`Slug`, `Preset`, `ProjectId`, `IsDefault` and `CreatedAt` are not editable. The team must belong
to the project and be active. A duplicate name returns the same typed failure as create. The slug
stays stable across renames.

### 5.3 Default team

- Exactly one team per project has `IsDefault = true`. The invariant is enforced by
  `ux_teams_project_default`.
- `SetDefaultTeamAsync(projectId, teamId)` promotes an active team and demotes the previous default
  in one transaction, then re-reads. Promoting the current default is an idempotent no-op.
- The default team cannot be archived.
- The default team can be deleted only when §5.5's in-use guard passes (no agents, tasks, roles or
  boosts) **and** at least one other active team exists; the oldest remaining active team
  (`CreatedAt`, then `Id`) becomes the new default in the same transaction. Deleting the last
  active team is refused.
- A project always keeps at least one active team while it exists. A project with zero teams is
  unreachable after the migration and is treated as a corrupt read (`TeamInvariantBroken`), not as
  an empty state that writes create around.

### 5.4 Archive and restore

`ArchiveTeamAsync` / `RestoreTeamAsync`:

- Archive is refused for the default team (`TeamDefault`) and for the last active team
  (`TeamLastActive`); when both apply, `TeamDefault` is returned.
- Archive is refused while an active `TemporaryBoost` targets the team (`TeamBoostActive`); stop
  the boost first. A finished, stopped or expired boost does not block archive.
- Archive is allowed while runs are in flight, but it stops **new** claims and hires: tasks in an
  archived team are excluded from the claim, `CountReadyAsync` and `GetNextReadyAtAsync`, exactly
  like archived projects. In-flight runs finish normally and their review/merge continues.
- Restore clears `ArchivedAt`, makes the team eligible again and raises `SupervisorSignal` so the
  next tick can claim its tasks. Restore is idempotent.
- Archived teams keep their agents, tasks, roles, boosts and history visible with an
  `Archived` badge. Hiring into, moving an agent into, creating a task in, or creating/editing/
  deleting a role in an archived team is refused with `TeamArchived`.
- If the only claimable work belongs to archived teams, the normal `QueueEmpty` stop applies; the
  existing auto-restart claims it after restore and signal. No new stop reason is added.

### 5.5 Delete

`DeleteTeamAsync(projectId, teamId, confirmation)`:

- The caller must type the exact team name (case-sensitive, trimmed) in `confirmation`; a
  mismatch returns `TeamNameMismatch` and changes nothing.
- Refused with `TeamInUse` while the team has any `AgentInstance` (including an inactive retained
  temporary agent), any `TaskItem` in any status, any `Role` (shared roles do not count), or any
  `TemporaryBoost`. The failure names the blocking counts; the UI offers Archive instead.
  Blocking counts are returned on `TeamSettingsResult` as `BlockingAgentCount` (permanent and
  active temporary agents), `BlockingRetainedAgentCount` (inactive retained temporary agents),
  `BlockingTaskCount` (every status, including `Done` and `Cancelled`), `BlockingRoleCount` (team
  roles only) and `BlockingBoostCount` (every status); the message lists each non-zero count by
  name. The persisted-row count used by the guard is `AgentCount + RetainedAgentCount` from
  §7.7, so the Settings card can never show a team as unstaffed while delete refuses it (§8.1).
- Refused with the default/last-active rules from §5.3.
- Otherwise hard-deletes the `Teams` row and re-reads the list. The team slug becomes free.
- Team delete never deletes shared roles, agents, tasks or runs; the `TeamInUse` guard makes that
  impossible. A team with history is archived, not deleted.

### 5.6 Agent hire, move and editor

- Hire (`HireAgentDialog`, Settings add-agent) requires a team. The team picker lists active
  teams; the default is the currently selected team on the board, otherwise the default team.
- The role picker lists shared roles plus the selected team's team roles. Choosing a team role
  forces the team to that role's team and disables the team picker. Choosing a shared role keeps
  the chosen team.
- `HireAgentInput` gains `TeamId`. Validation: team is active, belongs to the project, and
  `role.TeamId IS NULL || role.TeamId == teamId`. The new agent gets that `TeamId`.
- `MoveAgentAsync(agentId, targetTeamId)`:
  - The agent must belong to the project, the target team must be active and in the same project.
  - The source team may be archived: moving out is allowed so an archived team can be drained.
    Moving into an archived team is refused with `TeamArchived`.
  - The agent must have no active run (`Starting`, `Running`, `WaitingForApproval`) and no
    `ClaimedAgentId` reservation. Otherwise `AgentBusy`.
  - If the agent's role is a team role, the target must equal `role.TeamId`; a team role agent
    cannot move between teams, and a mismatch is `AgentTeamMismatch`. To move it, first change the
    agent to a shared role or a role in the target team.
  - The move changes `TeamId` only. Role, desk index, display fields, model override and run
    history stay. Desk uniqueness remains project-wide, so a move never needs a desk change.
  - An `AgentInstance` with `TemporaryBoostId` or `TemporaryUntil` set is not movable: the boost
    owns its team until the boost ends. Only a permanent roster agent (both fields null) can be
    moved. The UI shows `Temporary` and disables the move.

Settings agent editor (`UpdateAgentAsync`). The existing Settings agent editor writes
`agent.RoleId` directly (`ProjectSettingsService.UpdateAgentAsync`), so it is a second write path
into role/team placement and must obey the same rules:

- `AgentSettingsInput` gains `Guid? TeamId`. A `null` value keeps the current team for an API
  caller; the editor always sends the selected team. When the role is a team role, the resolved
  team must equal `role.TeamId`; otherwise `AgentTeamMismatch` and nothing is written.
- Both `UpdateAgentAsync` and `MoveAgentAsync` call one shared validator
  (`AgentPlacementValidator.ValidateAsync`) so their answers cannot drift. It enforces: the agent
  belongs to the project; the target team exists, belongs to the project and is active; the role
  exists; and `role.TeamId IS NULL || role.TeamId == targetTeamId`. A team role always forces its
  own team, whatever the picker sent; a mismatch is `AgentTeamMismatch`.
- The editor's role picker lists shared roles plus the team roles of the currently selected team
  only (`AgentEditorRoleOption`), never another team's role. Selecting a team role sets and locks
  the team. Selecting a shared role leaves the team editable. Changing the team while a team role
  is selected clears the role selection and shows `ValidationRoleRequired`; the server refuses a
  stale team-role/team pair with `AgentTeamMismatch`. The UI then re-reads the role list.
- Changing the team through the editor is allowed only under the same busy/temporary rules as
  `MoveAgentAsync`: no active run (`Starting`, `Running`, `WaitingForApproval`), no
  `ClaimedAgentId`, and not a temporary agent. The source team may be archived; the target may not.
  Editing only display fields, avatar, desk or model never requires an idle agent and never changes
  the team.
- Desk uniqueness stays project-wide (`NextFreeDeskAsync`, unique index on `ProjectId, DeskIndex`),
  so a team edit never needs a different desk and a provided desk is validated against every team.
- A team-role assignment that is valid now stays valid after a role edit because role scope is
  immutable (§6.1); a shared role may be assigned in any team. Every write re-reads the roster and
  returns the persisted `TeamId`, never an optimistic value.
- The editor refuses `TeamArchived` when the target team was archived between load and save, and
  `RoleGone` / `TeamGone` when either row disappeared. A failed edit changes nothing.

There is no task role picker anywhere, so no `TaskItems.RoleId` is edited by a human after
creation. `UpdatePriorityAsync`, retry, cancel and delegation never change role or team.

### 5.7 Exact failures

`TeamSettingsResult` carries a machine `Code` and the localized message. Codes:
`AdminOnly`, `ProjectGone`, `ProjectArchived`, `TeamGone`, `TeamArchived`, `TeamLastActive`,
`TeamDefault`, `TeamBoostActive`, `TeamNameRequired`, `TeamNameTooLong`, `TeamNameInvalid`,
`TeamNameTaken`, `TeamSlugInvalid`, `TeamSlugTaken`, `TeamSlugReserved`, `TeamColorInvalid`,
`TeamIconInvalid`, `TeamDescriptionTooLong`, `TeamInUse`, `TeamNameMismatch`, `AgentGone`,
`AgentBusy`, `AgentTeamMismatch`, `RoleGone`, `RoleTeamMismatch`, `RoleScopeImmutable`,
`TeamInvariantBroken`. A failed
call writes nothing and returns the last good read state. `RoleScopeImmutable` is raised only by
`UpdateRoleAsync` when the input changes `TeamId` (§6.3); the role editor renders it through
`role-error[data-reason]`. The role field and deletion codes in §6.3/§6.4 use the same stable-code
convention.

## 6. Team-scoped roles

### 6.1 Scope model

- `TeamId IS NULL` = shared library. It is edited from the existing role library section and
  affects every project and team that uses it.
- `TeamId` set = team role. It belongs to one active team; only that team's agents and tasks may
  use it.
- Scope is chosen at creation and immutable. `ShareRoleAsync` / `MoveRoleToTeamAsync` do not
  exist. A copy action may create a new role in another scope; it never mutates the original.
  `UpdateRoleAsync` accepts the role id and the editable fields only; a supplied `TeamId` that
  differs from the stored value, a scope switch, or a move to another team is rejected with
  `RoleScopeImmutable` before any field validation and writes nothing (§6.3).
- Editing a shared role remains global (today's behaviour). Editing a team role changes only
  that team's role.
- A team role may be assigned as the project reviewer only by teams that can resolve it; see
  §6.5.

### 6.2 Create

`CreateRoleAsync(projectId, input)` with `Scope` = `Shared` or `Team`:

- Shared requires administrator; it is not bound to the current project. The shared library is
  project-independent.
- Team requires the team to be active, in the project, and the caller to be an administrator.
- The team role is persisted with `TeamId`. The shared role is persisted with `TeamId = NULL`.
- The role name is validated against the scope's unique index; a duplicate returns
  `RoleNameTaken` (team roles compare within the team, shared roles globally).

### 6.3 Edit validation

All role writes (shared and team) use one validator:

| Field | Rule | Failure |
|---|---|---|
| `Name` | Trimmed, 1–120 chars (the existing `character varying(120)` column), no control characters, not only whitespace. Unique by scope (case-insensitive). | `RoleNameRequired`, `RoleNameTooLong`, `RoleNameInvalid`, `RoleNameTaken` |
| `AgentName` | Trimmed, 1–120 chars, `^[A-Za-z0-9][A-Za-z0-9._-]*$`. Passed to OpenCode exactly as stored. | `RoleAgentNameInvalid` |
| `Model` | Optional. Blank becomes `NULL`. When set, max 200 chars and must parse with `OpenCodeModelRefParser` (`provider/id` plus optional `#variant`). | `RoleModelInvalid` |
| `SystemPrompt` | Trimmed, 1–16,384 chars. Required: an empty prompt is never a valid role. | `RolePromptRequired`, `RolePromptTooLong` |
| `PermissionsJson` | Parsed as a JSON object (the column is `jsonb`): after parsing, 2–4,096 bytes of compact UTF-8 JSON, exactly the top-level keys `edit`, `shell`, `subagent` (all optional), each value one of `allow`, `ask`, `deny`. Unknown keys, arrays, `null`, non-string values and duplicate keys are rejected. `{}` is valid and leaves OpenCode defaults. | `RolePermissionsInvalid` |

Additional rules:

- `UpdateRoleAsync(roleId, input)` never changes scope. The input may omit `TeamId`; when it is
  supplied it must equal the stored `TeamId` (including the `NULL` shared value). A different
  value — shared → team, team → shared or team A → team B — returns `RoleScopeImmutable` before
  the field table is evaluated, and nothing is written. The role editor never renders a scope
  control; `role-scope` is read-only text (§8.2). This is the only condition that raises
  `RoleScopeImmutable`.
- Renaming a role never rewrites `Project.ReviewerRoleName`. Saving a rename that is currently
  resolved as a reviewer by an active project, and would stop resolving after the rename, returns
  `RoleInUseAsReviewer`; the admin changes the project's reviewer first. A rename that still
  resolves through the supervisor fallback is allowed.
- A role whose name matches the reviewer name of any active project, and whose scope makes it
  resolvable there (shared, or a team of that project), must have `edit = "deny"`, `shell =
  "deny"` and `subagent = "deny"`; missing keys count as `deny`. Saving `allow`/`ask` returns
  `RoleReviewerUnsafe`. This makes the read-only review intent explicit instead of relying only on
  the post-session worktree check.
- `PermissionsJson` is validated and written as a parsed JSON object into the existing `jsonb`
  column. Postgres normalises key order, whitespace and escapes, so the stored value is semantically
  equal to the validated object, not byte-identical to the editor text. The UI pretty-prints it for
  editing and never treats a re-serialised object as a change. The cap is measured on the compact
  serialisation before the write.

### 6.4 Deletion

`DeleteRoleAsync(roleId)` is allowed only when **all** of the following hold:

1. No `AgentInstance` uses the role (`Agents.RoleId`), including inactive retained temporary
   agents.
2. No `Run` history exists through a task that references the role: there is no `TaskItems` row
   with this `RoleId` that has at least one `Runs` row.
3. No non-terminal task references the role (`Backlog`, `Ready`, `Running`, `Review`,
   `Blocked`). A blocked task counts because a human can still retry it.
4. Deleting the role leaves reviewer resolution intact. If the role's name is an active
   project's reviewer name (or the supervisor fallback) and the role is currently resolved for
   some task team, the order in §6.5 must still find a different valid role after deletion;
   otherwise the failure is `RoleInUseAsReviewer` and the admin changes the project reviewer
   first.

If only terminal tasks (`Done`, `Cancelled`) reference the role, deletion sets their `RoleId` to
`NULL` in the same transaction (the existing `ON DELETE SET NULL` behavior) and keeps the task
rows. Otherwise the failure code is `RoleInUseAgents`, `RoleInUseRuns`, `RoleInUseTasks` or
`RoleInUseAsReviewer`, and nothing changes.

A team role cannot be deleted from an archived team; restore first. A shared role can be deleted
even when an archived team's terminal history references it, subject to rules 1–3.

### 6.5 Reviewer role resolution

The review gate currently reads all roles and matches `Project.ReviewerRoleName` (or
`Supervisor:ReviewerRoleName`) by name. With team scoping, resolution becomes deterministic per
task team. For the reviewed task with `TeamId = T`, in this exact order:

1. `name =` trimmed `Project.ReviewerRoleName` when non-blank, otherwise
   `Supervisor:ReviewerRoleName` (default `Reviewer`).
2. Look for a team role in `T` named `name` (case-insensitive, trimmed).
3. Otherwise look for a shared role (`TeamId IS NULL`) named `name`.
4. If both are absent and `name` is the project value, repeat steps 2–3 with
   `Supervisor:ReviewerRoleName`.
5. A role scoped to any other team is never considered.
6. If no role is found: typed `ReviewerRoleMissing`; no session, no approval.
7. If the found role has a blank `AgentName`: `ReviewerRoleInvalid`.
8. If the found role's model does not parse: `ReviewerModelInvalid`.
9. If the found role has `edit`, `shell` or `subagent` not `deny` (missing keys count as `deny`):
   `ReviewerRoleUnsafe`.
10. The resolved role's `TeamId` may be `T` or `NULL`; record the role id, name, agent name and
    model in the existing `review/v1` payload as today.

The unique indexes make steps 2 and 3 unambiguous. A project that configures a name living only
in team A still reviews team B through the shared fallback; if no shared fallback exists, team B
gets a typed reviewer error rather than borrowing team A's role. The Settings reviewer dropdown
groups options as `Shared library` and each team; it stores the name, not the id, so the same name
in two teams is intentionally resolved by team at review time.

Saving the project reviewer name uses the same scope rule: the trimmed name is accepted when a
shared role with that name exists **or** any active team of this project has a team role with that
name. A name that exists only in another project, only in an archived team, or in no scope is
rejected with the existing `ReviewerRoleMissing` message and the project is not saved. The setting
does not promise that every team can resolve the name; a team without the role and without a
shared fallback fails its own review with `ReviewerRoleMissing` instead of borrowing another
team's role.

This section supersedes the older reviewer-selection wording in two shipped documents:
`docs/SPEC.md` §Review gate (M3) says the reviewer role is the project role named
`Supervisor:ReviewerRoleName`, and `docs/ARCHITECTURE.md` §3.11 says the role is
`Supervisor:ReviewerRoleName`. Both describe the pre-teams global role library. After this slice
the order above is authoritative: the project `ReviewerRoleName` is tried first, the supervisor
name is the fallback, a team role beats the shared role inside the same team, and a role scoped to
another team is never used. The rest of both documents is unchanged.

## 7. Runtime implications

### 7.1 Claim

`DapperTaskQueue` adds these predicates to the claim, `CountReadyAsync`, `GetNextReadyAtAsync`,
`UnstaffedReadySql` and the worker-capacity query; all five must stay identical to the claim:

- Active team of the task:
  `AND EXISTS (SELECT 1 FROM "Teams" AS team WHERE team."Id" = t."TeamId" AND team."ArchivedAt" IS NULL)`.
- Active project guard stays as today.
- Agent-team match in `StaffedPredicateSql`:
  `AND a."TeamId" = t."TeamId"`.
- Role-team compatibility:
  `AND (role."TeamId" IS NULL OR role."TeamId" = t."TeamId")` in the unstaffed query; the claim's
  staffed subquery already joins the same agent and task team, and the role guard is added there
  as a defence.
- `TaskItems.ClaimedAgentId` reservation stays; the reserved agent must also satisfy the team
  match. A ready task whose role has agents only in another team is unstaffed for that team and
  is reported by `UnstaffedReadySql` as `role` plus `team`.
- The claim never moves a task between teams, never rewrites `RoleId` and never creates a team.

`UnstaffedReadySql` returns `{ role, team, readyCount }`, and the loop detail becomes
`waiting for role <role> in team <team>`; the board uses the same data. The count is still not
queued work for an empty-queue decision.

### 7.2 Capacity

- Capacity is the persisted roster **per team and role**. An agent is eligible for a task only
  when `agent.TeamId = task.TeamId` and `agent.RoleId = task.RoleId`. Therefore N agents of role
  R in team T allow N concurrent R tasks of team T, and no concurrency across teams.
- The process-wide pool and `SupervisorFairShare` stay project-scoped; teams do not get a second
  fair-share layer inside a project. A team with one agent cannot exceed that agent.
- `ProjectRoleCapacity` (loop panel) keeps the per-role roster breakdown, adds team id/name to
  each row and reports `agents`, `busy`, `available` for that team+role. A shared role appears
  once per team that staffs it, never as one merged row.
- Hiring or moving an agent changes the team's capacity on the next capacity refresh, without a
  restart, exactly like today's hire.
- A task waiting only for a same-role agent in its team is `waiting for role`; it is not an empty
  queue. A task whose team is archived is excluded entirely and can produce `QueueEmpty`.

### 7.3 Work scope

- `TaskItems.WorkScope` stays a project-wide string key. Team scoping does **not** automatically
  namespace it: two tasks with the same non-null scope remain serialized even when their teams
  differ, and different/null scopes remain independent.
- The UI never rewrites scope keys. A team that wants independent scope lanes must include the
  team slug in the key (for example `development/api`). This preserves every existing scope
  invariant and the claim predicate unchanged.
- Dependencies stay project-wide task ids. A cross-team dependency is legal; a team is a
  grouping, not an authorization boundary inside a project.

### 7.4 Temporary boosts

- `TemporaryBoost.TeamId` is required. `TemporaryBoostRoleAllocation` stays role-id based; every
  role in one boost must be shared or scoped to the boost team.
- The boost dialog and preview gain a team picker (`boost-team`); the default is the board's
  selected team, otherwise the default team. An archived team cannot be boosted.
- `TemporaryBoostPlanner` counts the chosen team's roster only (per role), subtracts the worker's
  lanes, and creates temporary `AgentInstance` rows with that `TeamId`. The per-boost and
  per-project caps stay unchanged; the planner does not add a new cap.
- A `TaskSet` snapshot may contain only tasks of the boost's team. Starting a boost with a task
  from another team is `BoostTeamMismatch`; no boost is created. Duration boosts have no task
  snapshot and behave as before.
- The claim's boost snapshot guard stays; the temporary agent must also match the task team.
  Stopping/expiring a boost stops new claims immediately; in-flight runs finish. The reaper's
  cleanup rules are unchanged, and retained temporary agents keep their team.
- A boost never changes a permanent agent's team and never creates shared roles.

### 7.5 Metrics

- `MetricsQuery` gains an optional `TeamId`. When set, tasks and runs are filtered by
  `TaskItems.TeamId`; a role filter still narrows to that role. The two filters combine.
- `MetricsRoleOption` gains `TeamId` and `TeamName`; the role dropdown labels a team role as
  `Team name · Role name` and a shared role as `Shared library · Role name`.
- Metrics remain role-based. Per-role utilization and capacity wait for a team-filtered query use
  the team's agents of that role; an unfiltered query uses all agents of the role across teams,
  which is the honest project total. A role table row is uniquely identified by role id; two
  teams' same-named roles are separate rows.
- Hiring recommendations stay per role, not per team. A justified recommendation links to
  `/settings/{projectId}?hireRole={roleId}&teamId={teamId}`; the settings page opens the hire
  form with that role and team preselected. A shared role recommendation carries the team that
  supplied the evidence; if the evidence spans teams, the link preselects the default team and
  the form still allows changing it.
- Cost, budget, queue wait, retry rate and trend definitions are unchanged. There is no per-team
  budget and no per-team cost gate.

### 7.6 Task creation, orchestrator and runs

The shipped New request panel (`new-task-modal`) is the Aria intake composer: one message, up to
five attachments and an optional task budget. It has no role picker, and this slice does not add
one. Creating a task still means "talk to Aria"; the goal is always assigned to the team's
`Orchestrator` role and Aria plans the child roles. The only new control is the team picker
described in §8.6.

- `ITaskIntakeService.CreateAsync` gains a `Guid? teamId` parameter after `attachments` and before
  `budgetUsd`. The UI always sends the selected active team; `null` is accepted only for an API
  caller and resolves to the project's default team. The server reads the team, requires it to be
  in the project and active, and stamps the goal's `TaskItem.TeamId` once. A missing team is
  `TeamGone`, an archived team is `TeamArchived`; a project with no default team (unreachable after
  the migration) is also `TeamGone` and writes nothing.
- `IntakeResult` gains a nullable `Code` (`TeamGone`, `TeamArchived`,
  `NoOrchestratorTeam`) alongside `Error`. The message is localized in the UI; the code is the
  stable test and log value. The existing `Created(TaskId)` / `Failed(Error)` helpers gain
  overloads; no other result shape changes.
- The goal role is resolved **inside the selected team**: among the team's agents
  (`AgentInstance.TeamId = teamId`), prefer an agent whose role is a team role named
  `Orchestrator`, then a team agent whose role is the shared `Orchestrator`. The role id of the
  first match by desk index, then agent id becomes `TaskItems.RoleId`. An agent of another team,
  even one with the shared `Orchestrator` role, is never chosen. With no such agent the result is
  `NoOrchestratorTeam` and no row is written. This replaces the current project-wide
  `Role.Name == "Orchestrator"` agent lookup, which would otherwise pick an agent in another team.
- Seeded Aria lives in the project's default team after the backfill. A newly created team has no
  Orchestrator until an administrator hires or moves an Orchestrator agent into it; the picker
  shows that honestly and the server refuses the submit. There is no implicit Orchestrator share
  between teams, because a claim requires `agent.TeamId = task.TeamId` (§7.1).
- A team-scoped Orchestrator role is allowed and takes precedence over the shared `Orchestrator`
  in its own team. It must still be staffed by an agent in that team. `RunExecutor` selects the
  orchestration path by role name (`Orchestrator`), so a team Orchestrator role gets the same
  delegation-only execution as the shared one; no extra role flag is stored and the role validator
  adds no name-specific rule beyond §6.3.
- `TaskItem.TeamId` is written once at creation and immutable. A task can never be moved between
  teams; create a new task instead. Priority, retry, cancel and status transitions do not change
  it. The board task card gains a team chip (`task-team`, §8.6). `TaskRoleOption` already exists
  in `Web/Services/TaskService.cs` and is returned by `TaskFormOptions`/`GetFormAsync`; this slice
  adds no team member to it. The role list it already carries is filtered by team where that
  service reads it (§7.6.1), and no task role picker is introduced anywhere.
- Orchestrator delegation: the goal task's team is the planning team. `RunExecutor` loads
  `assignable` roles from agents whose `TeamId` equals the goal team only, grouped by role id. A
  shared role and a team role with the same name are deduplicated by name in that team, with the
  team role winning. The orchestrator prompt lists those names, and
  `TaskDelegationParser.Parse` is given the same name→role-id dictionary. A planned name therefore
  resolves to the goal team's team role first, then the shared role. A role that exists only in
  another team is not in the dictionary and fails the plan as `DelegationPlanInvalid` (the
  existing failure reason, whose message lists the available team roles). The document does not
  introduce an `UnknownRole` code.
- Every child created by `CompleteDelegationAsync` and every goal reassigned by
  `ReassignGoalAsync` receives `TeamId = claim.Task.TeamId` in the same transaction. The
  orchestrator still cannot plan a `Reviewer` task; the automatic reviewer uses §6.5.
- Runs, run events, leases, approval payloads, retries, worktrees, verify, review and merge are
  unchanged. A run keeps its task's team through the task; no `Run.TeamId` column is added.
- The review gate records the resolved reviewer role id/team in the existing payload; the
  payload schema stays `review/v1` with additive fields.

#### 7.6.1 Manual task creation (`TaskService.CreateAsync`)

`TaskService.CreateAsync` is production code (`ITaskService`, registered in `Program.cs`) even
though the shipped New request UI calls `ITaskIntakeService` instead. It must stamp a team or a
future caller would violate `TaskItems.TeamId NOT NULL`.

- `TaskCreateInput` gains `Guid? TeamId`. `TaskFormOptions`/`GetFormAsync` gain `Guid? teamId` and
  list shared roles plus that team's team roles only; with `null` they use the project's default
  team. An unknown or archived team yields no role options instead of another team's roles.
- `CreateAsync` resolves the team before it checks `hasAgent`:
  1. Load the role by id; a missing row is `RoleGone`.
  2. If `role.TeamId` is set, the task team is that role's team. A supplied `TeamId` that differs is
     `RoleTeamMismatch`; the server never silently moves the role or the task. The role's team must
     still be active and in the project; otherwise `TeamArchived` or `TeamGone`.
  3. If the role is shared, the team is the supplied `TeamId` or, when null, the project's default
     team. The team must exist, belong to the project and be active; otherwise `TeamGone` or
     `TeamArchived`.
  4. The staffed-agent check adds `agent.TeamId == team.Id`, so an agent in another team cannot
     make a team-role task look staffed. The existing `RoleMissingAgent` answer applies when only
     another team has the role.
- The new `TaskItem` is written with `TeamId` set once, `Status = Ready`, and the existing title,
  description, acceptance, priority, attempts and budget validation unchanged. `TaskCreateResult`
  keeps `Error` and gains an optional stable `Code` (`TeamGone`, `TeamArchived`,
  `RoleTeamMismatch`) like `IntakeResult`; no other result shape changes.
- The shipped composer still has no role picker (§8.6); this path is not wired into it by this
  slice. A test covers the service directly so the second creation path cannot rot.

#### 7.6.2 Autonomy goals (`AutonomySessionRunner`)

`AutonomySessionRunner` also inserts a production `TaskItem` (the proposal goal). It is
project-scoped, so it always uses the project's **default** team:

- The goal is written with `TeamId = <default team id>`. If the project has no default team
  (unreachable after §4.2), the session stops with the existing
  `AutonomyStopReason.OrchestratorMissing` and no proposal or goal row is written.
- The Orchestrator lookup adds `agent.TeamId == defaultTeam.Id` and resolves the goal role in the
  same order as intake: a team role named `Orchestrator` in the default team first, then the shared
  `Orchestrator`, both staffed by an agent in the default team. `TaskItems.RoleId` is that role id.
  An Orchestrator staffed only in another team does not satisfy the session and yields the same
  `OrchestratorMissing` stop; the human moves or hires one into the default team.
- `WorkScope = AutonomyWorkScope.ForSession(...)`, the proposal ordinal and the unique
  `ux_autonomy_proposals_session_ordinal` behaviour are unchanged. The goal is an ordinary task
  afterwards and can never change team (§3.4 rule 5).

#### 7.6.3 Every `TaskItem` creation site

This table is exhaustive for the shipped code. A new creation site must add a row here and a test
to §13 in the same change.

| Site | Team written | Rule |
|---|---|---|
| `TaskIntakeService.CreateAsync` | selected team | §7.6; goal role is the team's Orchestrator. |
| `RunLifecycle.CompleteDelegationAsync` (children) and `ReassignGoalAsync` | `claim.Task.TeamId` | §7.6; children cannot cross teams. |
| `TaskService.CreateAsync` | resolved from role/`TeamId` | §7.6.1; shared role uses supplied/default team, team role locks its team. |
| `AutonomySessionRunner` goal | project default team | §7.6.2; default-team Orchestrator only. |
| `AtriumSeeder` demo tasks | project default team | §4.6 step 5; all ten demo rows, `IncludeDemoData` only. |

### 7.7 Dashboard snapshot and read models

`DashboardSnapshot` gains an additive, non-null-in-production collection `Teams`:

| Field | Type | Meaning |
|---|---|---|
| `Id` | `Guid` | `Teams.Id`. |
| `Name`, `Slug` | `string` | Stored values, untranslated. |
| `Color`, `Icon`, `Description` | `string`, `string`, `string?` | Stored values; `Icon` is the icon key from §3.1. |
| `IsDefault`, `Archived` | `bool` | `IsDefault`; `Archived = ArchivedAt IS NOT NULL`. |
| `AgentCount` | `int` | Active roster agents in the team: permanent agents plus active temporary agents, the same predicate as `DashboardSnapshot.Agents` and `ProjectRoleCapacity` (`TemporaryUntil` null/future and the boost active). |
| `RetainedAgentCount` | `int` | Inactive retained temporary agents in the team (`TemporaryUntil <= now` or the owning boost no longer active). They are not drawn by the board or office but they block team deletion (§5.5). |
| `BusyAgentCount` | `int` | Active agents of the team that are busy under `ProjectRoleCapacity`'s definition: `TaskItems.Status = Running AND ClaimedAgentId = agent.Id`, or an active run (`Starting`, `Running`, `WaitingForApproval`). `0 <= BusyAgentCount <= AgentCount`. |
| `RoleCount` | `int` | `Roles` rows with `TeamId = team.Id`; shared roles never count. |
| `TaskCount` | `int` | Non-terminal tasks (`Backlog`, `Ready`, `Running`, `Review`, `Blocked`) with `TeamId = team.Id`. |

Rules:

- The record is `TeamCard` in `AgentAtrium.Web/Models/DashboardSnapshot.cs` and is declared as
  `IReadOnlyList<TeamCard>? Teams = null` at the end of the `DashboardSnapshot` parameter list so
  existing test fakes still compile. `DashboardService` always sets it; `null` is only the
  old-fake/test state and is treated by the UI as `TeamInvariantBroken` (§8.4, §8.5), never as
  "no teams".
- The collection contains **every** team of the rendered project, including a team with zero
  agents and archived teams. Order is fixed and server-side: default first, then active teams by
  `Name` (ordinal case-insensitive, then `Id`), then archived teams by `Name` (then `Id`). The
  board and office render this order; they never re-sort or filter.
- Counts are project-scoped and computed from persisted rows in the same snapshot read group. The
  service may use grouped SQL (`Roles` group by `TeamId`; `TaskItems` group by `TeamId`; retained
  agents group by `TeamId`) or in-memory grouping over the rows it already loads; it must not issue
  one query per team. `AgentCount`/`BusyAgentCount` reuse the already-loaded active agents.
- A snapshot whose agent or task references a team id absent from `Teams` is a read failure with
  the typed `TeamInvariantBroken`; the service never drops the row, substitutes the default team or
  invents a `TeamCard`. The existing board/office read-state banner shows the failure and no group
  is fabricated.
- `AgentCard` gains `Guid? TeamId = null`, `string? TeamName = null`, `string? TeamColor = null`,
  `string? TeamIcon = null`, `bool TeamArchived = false` as trailing optional parameters;
  `TaskCard` gains `Guid? TeamId = null`, `string? TeamName = null`, `string? TeamColor = null`.
  The dashboard fills them for every row.
- `AgentQueryService`, `TaskQueryService`, MCP read models and the autonomy proposal read models
  add the team id/name to their existing shapes as additive fields with the same definitions. MCP
  remains read-only.
- The office and board read the same snapshot and the same `Teams` collection; team grouping and
  counts are a projection, never a second source of truth. The office does not query teams.
- Metrics and `ProjectRoleCapacity` keep their own read models (§7.2, §7.5) and are not derived
  from `TeamCard`; they must agree with it for the same input, and the tests in §13 pin that
  agreement.

## 8. UI flows

All surfaces use the existing dark design system, fill the shared navigation/header and follow
the localization rules. Buttons are native controls; dialogs trap focus, close on `Escape` and
restore focus to the invoking control. No optimistic state is rendered.

### 8.1 Settings — Teams section

`/settings/{projectId}` adds `data-testid="settings-teams"` after the Agents section and before
the role library.

- Header: `Teams` label, a one-line hint, and a **New team** button
  (`data-testid="team-new"`) disabled for non-admins and archived projects.
- List `data-testid="team-list"`: default team first, then active teams by `Name` (ordinal
  case-insensitive), then archived teams by `Name`. Each card is
  `data-testid="team-card"` with `data-team-id`, `data-default="true|false"`,
  `data-archived="true|false"`. Counts are defined once: `team-agent-count` is permanent agents plus
  active temporary agents, `team-role-count` is team roles only (shared roles are not counted),
  `team-task-count` is non-terminal tasks (`Backlog`, `Ready`, `Running`, `Review`, `Blocked`).
  They render through `TeamCard.AgentCount`, `TeamCard.RoleCount` and `TeamCard.TaskCount`
  (§7.7). The card additionally renders `team-retained-agent-count` only when
  `RetainedAgentCount > 0`, labelled `Team.RetainedAgents(int)`: those retained temporary rows do
  not count as active agents on the board but they do block `DeleteTeamAsync`, so the card explains
  the guard instead of contradicting it. The team card and the board group always agree on
  `AgentCount`, `BusyAgentCount`, `RoleCount` and `TaskCount` because both read the same
  `TeamCard`.
- Card content: icon (`data-testid="team-icon"`), colour swatch (`data-testid="team-color"`),
  name (`data-testid="team-name"`), slug (`data-testid="team-slug"`), description if present,
  badges `Default` (`team-default-badge`) and `Archived` (`team-archived-badge`), and counts
  `team-agent-count`, `team-role-count`, `team-task-count`, plus `team-retained-agent-count` only
  when retained temporary rows exist. The retained count is a separate, clearly labelled line so
  the active count stays comparable with the board.
- Card actions (`team-actions`): Edit (`team-edit`), Make default (`team-make-default`, hidden on
  the current default), Archive (`team-archive`, hidden on the default), Restore
  (`team-restore`, archived only), Delete (`team-delete`). Admin-only; non-admins see read-only
  counts and an `Admin only` note.
- Card body has an expandable roles area (`team-roles`): shared roles are not repeated there;
  only the team's team roles are listed as `team-role` rows with `data-role-id`, name, agent
  name, model and agent count. `team-role-new` opens the role editor in team scope;
  `team-role-ai` opens the AI assistant in team scope. `team-roles-empty` is the empty state.
  Expanded/collapsed state for the roles area is component state (default collapsed), not
  persisted.
- Create/edit dialog: `team-dialog` with `data-mode="create|edit"`. Create shows preset buttons
  `team-preset-development`, `team-preset-marketing`, `team-preset-hr`, `team-preset-accounting`,
  `team-preset-custom`; edit hides presets and shows the slug read-only. Fields
  `team-name-input`, `team-slug-input` (create only), `team-color-input` (a palette of buttons
  plus a native colour input), `team-icon-input` (native select), `team-description-input`
  (textarea, 400-char counter). Save `team-save`, cancel `team-cancel`. While saving, both are
  disabled and `data-testid="team-dialog-busy"` is visible; on failure the dialog stays open and
  `team-dialog-error` has `role="alert"` and `data-reason`.
- Delete dialog: `team-delete-dialog` with the team name in the title, a warning that there is no
  history to delete because history blocks deletion, a name input `team-delete-name`, cancel
  `team-delete-cancel`, confirm `team-delete-confirm` disabled until the name matches exactly.
  Failure shows `team-delete-error` with `data-reason`.
- Success/failure banners: `team-message` (`role="status"`, `aria-live="polite"`) and
  `team-error` (`role="alert"`). The list is re-read after every successful write.

### 8.2 Role library — shared and team scope

- The existing role library section is retitled `Shared library`
  (`data-testid="settings-role-library"`) and keeps today's `settings-role` rows and inline editor
  for shared roles. A `settings-role-create` button opens the same editor in shared scope.
- Team roles are edited inside their team card (`team-role` → `team-role-editor`). The editor
  fields are `role-name-input`, `role-agent-name-input`, `role-model-input`,
  `role-prompt-input` (textarea, 16,384-char cap), `role-permissions-input` (JSON textarea,
  4,096-byte cap) and buttons `role-save`, `role-cancel`, `role-delete` and `role-ai-draft`.
  `role-ai-draft` exists in **both** scopes, because the assistant drafts shared and team roles
  alike (§8.3, §9.1); the editor shows the scope as read-only text (`role-scope`).
- A team role's editor shows `role-agent-count` and, when non-zero, a note that deletion is
  disabled. The delete confirmation is `role-delete-dialog` with `role-delete-confirm`.
- Role messages use `role-message` / `role-error` with `data-reason`; failures keep the editor
  open with the typed message. Successful saves re-read the team/role list and clear the editor
  only after the re-read.

### 8.3 AI role assistant dialog

Entry points: `role-ai-draft` in the role editor and `team-role-ai` in the team card. Both open
`data-testid="team-ai-dialog"` with `data-scope="shared|team"` and `data-team-id` when team scope.

- Brief field `team-ai-brief` (textarea, 1,000 characters, counter, required), context summary
  `team-ai-context` (read-only list: project name, team name and preset/description, existing role
  names and agent names, existing agent display names, selected UI language).
- Buttons: `team-ai-generate` (disabled while generating or when the assistant is unavailable),
  `team-ai-cancel`, `team-ai-discard`, `team-ai-apply`. `team-ai-apply` is enabled only after a
  valid draft and copies the draft into the role editor; it does not save.
- States: idle hint `team-ai-idle`; busy `team-ai-busy` (`aria-busy="true"`, spinner, cancel
  enabled); draft preview `team-ai-preview` with editable `team-ai-display-name`,
  `team-ai-agent-name`, `team-ai-prompt`, `team-ai-permissions`; failure `team-ai-error` with
  `role="alert"` and `data-reason` (the typed code from §9.4, or `TeamGone`/`TeamArchived` from
  §5.7 for a deleted or archived team); unavailable
  `team-ai-unavailable` with the reason and a disabled generate button.
- Closing or discarding writes nothing and clears the draft. Nothing from the dialog is persisted
  until the human presses the role editor's Save.

### 8.4 Board left panel — team grouping

`ProjectPanel` (the shared 320 px left panel) changes from role grouping to team grouping:

- Teams are ordered exactly as `DashboardSnapshot.Teams` (§7.7): default first, then active by
  name, then archived by name. Every team renders, including a team with zero agents, so hiring
  into it is possible. If `Teams` is `null` (old fake) or a referenced team is missing (corrupt
  read), the panel shows `project-panel-team-empty` with the `TeamInvariantBroken` copy and never
  invents one; it never re-sorts the server order.
- Each group is `data-testid="project-panel-team-group"` with `data-team-id`,
  `data-archived="true|false"`, `aria-labelledby` pointing at its own heading id
  `project-panel-team-title-{teamId}`. The team id suffix is the `DashboardSnapshot.Teams[].Id`
  GUID in the lower-case "D" format Postgres and `Guid.ToString()` already produce, so the ids stay
  unique per group; `project-panel-team-title` alone is never rendered as an `id`. That heading
  element renders the team icon, name, `Default`/`Archived` badge and counts:
  `project-panel-team-agent-count` as `Team.Capacity(TeamCard.BusyAgentCount,
  TeamCard.AgentCount)` (`busy / total active agents`), `project-panel-team-role-count`
  (`TeamCard.RoleCount`), `project-panel-team-task-count` as non-terminal tasks
  (`TeamCard.TaskCount`). `RetainedAgentCount` is not shown on the board. Counts are rendered as
  text, not colour only.
- Collapse control `project-panel-team-toggle` is a native button with `aria-expanded` and
  `aria-controls="project-panel-team-members-{teamId}"`, pointing at the group's agent list
  (`data-testid="project-panel-team-members"`, `id="project-panel-team-members-{teamId}"`); both
  ids use the same per-team suffix. Collapsed state is per-browser, stored in
  `localStorage` key `atrium.board.collapsedTeams` as a JSON array of team ids; default expanded. An
  unknown id is ignored; a removed team id is pruned on the next render. The toggle never changes
  the snapshot and never persists to the server.
- Inside a group, the existing role grouping is preserved exactly: a role with one agent keeps the
  original single row with its role label; two or more agents of a role collapse into
  `project-panel-agent-group` (whose `data-role` is the localized role display name) with
  `project-panel-role-heading`, whose `id` is
  `project-panel-role-heading-{teamId}-{index}` and whose `aria-labelledby` points at it, so the
  same role index in two teams never repeats an id. Agent rows keep `project-panel-agent`,
  `data-agent-id`, `data-selected`.
  "Unchanged single-role rendering" means a one-agent role still shows the plain row with its role
  name, and a one-agent team still shows one plain row under its team heading.
- An empty team shows `project-panel-team-agents-empty` (`No agents in this team.`). An archived
  team shows `project-panel-team-archived` and keeps its agent rows visible; it never appears
  active.
- Hire and Boost buttons stay in the Team section header. `Home` keeps one optional
  `_selectedTeamId` (component/page state, never persisted, default `null`): clicking a team
  heading sets it, and the next New task, Hire or Boost dialog preselects that team. With no
  selection the default team is used. The selection never filters the board, the tabs or the
  snapshot; it only chooses a dialog default. It is preserved across a snapshot refresh exactly
  like the agent and task selection, and is cleared if the team disappears. An archived selection
  is kept for highlighting but is never used as a write-dialog default: New task, Hire and Boost
  fall back to the default team because writes into an archived team are refused.
- Hire preselects `_selectedTeamId` when set, otherwise the default team. Boost uses the same
  selection.

### 8.5 Office grouping

- The HTML floor roster (`office-floor-roster`) groups desks by team in the same order as
  `DashboardSnapshot.Teams` (§7.7): `office-team-group` with `data-team-id`, `data-archived`,
  heading `office-team-title` (icon, name, badge), counts `office-team-count`
  (`Office.TeamCount(TeamCard.BusyAgentCount, TeamCard.AgentCount)`), and a native collapse toggle
  `office-team-toggle` using the same `atrium.board.collapsedTeams` key. As on the board, the
  per-team ids carry the team suffix: the heading element is
  `id="office-team-title-{teamId}"`, the toggle is `aria-controls="office-team-desks-{teamId}"`,
  and the controlled desk list carries `id="office-team-desks-{teamId}"`; `data-testid` values stay
  unsuffixed. Every group is a `<li data-testid="office-team-group">` inside the existing
  `<ul data-testid="office-floor-roster">` (the roster list is not replaced); the group contains
  the heading, the toggle and an inner `<ul id="office-team-desks-{teamId}">` whose children are
  the desk `<li>` items. The per-desk `<li>` stays the
  shipped `office-desk` and keeps its current attributes (`data-desk-index`, `data-agent-id`,
  `data-state`, …). Within a group, desks keep `DeskIndex`, then `Id` order. Collapsed hides that
  group's `office-desk` list items only; the canvas still draws every desk. A `null` `Teams`
  collection renders the office read-failure state and no invented group.

  This intentionally supersedes two details of `docs/OFFICE_LAYOUT.md` §6.3: the roster is grouped
  by team instead of one flat seat order, and each `office-desk` row is one level deeper (inside
  the group's inner `<ul>`), so tests must use a descendant query like
  `[data-testid="office-floor-roster"] [data-testid="office-desk"]`. Everything else in §6.3 still
  holds: exactly one `office-desk` per persisted agent, the full name/role/state/task text and the
  keyboard-select control on each row. The canvas keeps the global `DeskIndex` order.
- Team identity in the accessible roster is a marker inside each `office-desk` item:

  ```html
  <li data-testid="office-desk" data-agent-id="…" data-desk-index="0" data-team-id="…">
    <span data-testid="office-desk-team"
          data-team-id="…" data-team-color="#38bdf8" data-team-icon="code">
      Development
    </span>
    …
  </li>
  ```

  `office-desk-team` is a `<span>` child of `office-desk` (never a standalone element, never on the
  canvas), carries `data-team-id`, `data-team-color` and `data-team-icon`, and its text is the
  stored team name. The item also carries `data-team-id` so a test can find a desk by team without
  descending. The roster is `sr-only`, so this adds no visible duplicate; the visible team heading
  already names the group. `title` is not used on the canvas and no `title`/ARIA is added to the
  canvas element.
- The canvas order is unchanged: every desk is drawn in `DeskIndex`, then `Id` order, exactly as
  `OfficeFloor.BuildDesks` does today. Desks are **not** regrouped by team and the canvas draws
  **no** team separator band, because a move can interleave teams by desk index and any band would
  then claim a grouping the geometry does not have. Team identity on the canvas is per desk and has
  no DOM node of its own (a PixiJS canvas cannot carry a `data-testid`): `BuildState` adds four
  additive fields to every `desks[]` payload entry and every `agents[]` payload entry — `teamId`
  (GUID string), `teamName`, `teamColor` (`#rrggbb`) and `teamIcon` (one of the keys in §3.1).
  `office-pixel.js` (rebuilt from `web/src/office-pixel.ts` with `npm run build:js --prefix web`;
  never edit the generated bundle) paints an 8×8 pixel team glyph, chosen from a fixed per-key
  table (`code` `</>`, `megaphone`, `people`, `calculator`, `briefcase`, `wrench`, `folders`,
  `sparkles`) and filled with `teamColor`, in the plaque's top-right corner immediately left of the
  `D<n>` tag, plus a 3 px `teamColor` stripe along the plaque's left edge. The agent's own
  character colour and
  the office palette are unchanged; the team colour never replaces them. Geometry, hit rects, desk
  count and selection rings are unchanged; no desk is hidden, moved or invented by collapse.
  Hiding a real agent would violate "the office is a projection of the board". The roster marker
  and the canvas glyph read the same `AgentCard.TeamId`/`TeamColor`/`TeamIcon` values, so the two
  projections cannot disagree.
- Empty team in the roster: `office-team-agents-empty` (`No agents in this team.`). Empty office:
  the existing office empty state is unchanged. The office live/paused read badge is unchanged.
- An archived team renders with its archived badge and the same counts; its agents are still drawn
  because they exist.

### 8.6 New request and task rows

- `new-task-modal` keeps its shipped Aria intake composer: message `new-task-message`,
  attachments, optional budget `new-task-budget` and Send `new-task-send`. It adds exactly one
  control, the team picker `new-task-team`, placed above the composer. There is **no**
  `new-task-role`, no role list and no "assign to role" field. A test asserts that the modal
  contains no role picker, so a future change cannot reintroduce one accidentally.
- `new-task-team` is a native `<select>` of the project's active teams, default first then by
  name. Its `data-selected-team-id` is the initial selection. The initial value is
  `_selectedTeamId` when it is an active, selectable team; otherwise the default team when it is
  selectable; otherwise the first selectable team in list order. Archived teams are not listed.
- A team is selectable only when it has a staffed Orchestrator agent (a team or shared
  `Orchestrator` role held by an agent in that team). A team without one is rendered as a
  disabled option with `data-orchestrator="false"` and the `Board.NoOrchestratorTeam` title. If no
  team is selectable, `new-task-teams-empty` shows `Board.NoOrchestratorTeam` and Send is
  disabled. Loading is `new-task-teams-loading` with the existing `Team.Loading` copy
  (`Loading teams…` / `Načítání týmů…`); a read failure is `new-task-teams-error` with
  `role="alert"` and Send disabled.
- Submit calls the server with the selected team; the UI's filtering is convenience, not the
  guard. The server revalidates project, team activity and team Orchestrator. Failure shows
  `new-task-error` with the localized message and `data-reason` set to the `IntakeResult.Code`
  (`TeamGone`, `TeamArchived`, `NoOrchestratorTeam`), and creates no task.
- The goal is assigned to the team's Orchestrator (§7.6). Aria plans the child roles; the human
  never picks a role in this flow. The plan UI shows the team name on child rows.
- Task rows and cards show `task-team` (icon + name), with the full name in `title`. The board tabs
  and columns are unchanged; team is a chip, not a new tab.

### 8.7 Hire, move and boost

- `HireAgentDialog` adds `hire-team` (active teams, preselected) and filters `hire-role` as in
  §5.6. The live preview shows the desk and the team's role capacity
  (`hire-team-capacity`). A team role shows the team as locked with a short explanation.
- The Settings agent row shows `agent-team` (icon + name) and a `Move` control
  `agent-move-team` opening `agent-move-dialog` with `agent-team-select` (active teams only),
  `agent-move-save`, `agent-move-cancel`, `agent-move-error`. The control is disabled while the
  agent is busy or temporary, with a title explaining why.
- The existing Settings agent editor gains a team field `agent-editor-team` (native select of the
  project's active teams plus the agent's current team when it is archived, marked read-only) next
  to the role field `agent-editor-role`. The role list contains shared roles plus the selected
  team's team roles only; selecting a team role sets `agent-editor-team` to that team and disables
  the select with the `Team.AgentTeamLocked` explanation. Selecting a shared role re-enables the
  team select, and changing the team clears a selected team role and shows `ValidationRoleRequired`
  until a role is chosen again. Both fields have `data-team-id` / `data-role-id` on the selected
  option for tests.
  Saving calls `UpdateAgentAsync`; busy `agent-editor-busy`, failure `agent-editor-error` with
  `role="alert"` and `data-reason` from §5.7, success re-reads the row and shows the existing
  success message. A temporary agent renders the team field disabled with
  `Team.MoveAgentTemporary`; a busy agent may still edit display fields, but a team change is
  disabled with `Team.MoveAgentBusy`.
- `TemporaryBoostDialog` adds `boost-team` (active teams, preselected), and the preview/result
  lines name the team. A task-set boost lists only that team's tasks.

### 8.8 Empty, loading and error states

| Surface | Loading | Empty | Error |
|---|---|---|---|
| Settings teams | `team-list-loading` (`Loading teams…`), forms disabled | `team-empty` (`No teams yet. Create the first team.`) — unreachable after migration but implemented | `team-list-error` with `role="alert"` and `data-reason`; last good list kept; writes disabled |
| Team roles | `team-roles-loading` | `team-roles-empty` (`This team has no roles yet.`) | `team-roles-error` with `data-reason` |
| Shared role library | existing loading behavior | `settings-roles-empty` (`No shared roles.`) | `settings-roles-error` |
| Board team group | not applicable (rendered from the snapshot) | `project-panel-team-empty` (a corrupt read: `Teams` null or a referenced team missing) with the `Errors.TeamInvariantBroken` copy; never a fabricated group | the existing board `Paused` read state for a failed snapshot; no fabricated group |
| Team with no agents | not applicable | `project-panel-team-agents-empty` | not applicable |
| Office team roster | not applicable | `office-team-agents-empty` | existing office read state |
| AI assistant | `team-ai-busy` | `team-ai-idle` before a brief | `team-ai-error` / `team-ai-unavailable` |
| New task team picker | `new-task-teams-loading` (`Team.Loading`, `Loading teams…` / `Načítání týmů…`) | `new-task-teams-empty` (project has no active team; submit disabled) | `new-task-teams-error` |

Every error names what was not changed, for example `The team was not saved. Nothing changed.`
No surface renders an optimistic team, role or assignment.

## 9. AI role assistant contract

### 9.1 Entry points and permission

- Only from the role editor (`role-ai-draft`, shared **or** team scope) and a team card
  (`team-role-ai`, team scope only), after the
  administrator boundary passes. A non-admin sees a disabled control with the `Admin only` title;
  the server also refuses the request. A shared-scope draft has no team; a team-scope draft
  requires an active team (§9.3 step 6).
- The assistant drafts one role; it never creates, edits, archives or deletes a role or team.

### 9.2 Input

One request contains:

- `brief`: the human's short description, trimmed, 1 to `MaxBriefChars` characters (default
  1,000, clamped 1–4,000) and at most 4,000 UTF-8 bytes. Required. Redacted with the existing
  `McpRedaction.Text` rules before it is sent.
- `scope`: `shared` or `team`; `teamId` required for team scope.
- Context, built by the server from the database (never from browser-supplied ids):
  - project name, default branch and review mode;
  - the target team's name, preset and description (team scope), or `Shared library` (shared);
  - existing role names and OpenCode agent names in the target scope, at most 100 names and at
    most 1,000 characters per name;
  - existing agent display names and role names in the project, at most 200 names and at most
    1,000 characters per name;
  - the selected UI language (`en` or `cs`).
- Context is redacted, stripped of control characters, bounded to 4,096 UTF-8 bytes, and must not
  contain secrets, prompts of other roles, run logs, repository files or environment variables.
  If the context exceeds the cap, it is truncated at a line boundary and a `[truncated]` marker is
  appended; that is not an error.

### 9.3 Session, worker and safety

Configuration lives in one options group, `Atrium:RoleAssistant`:

| Option | Default | Rule |
|---|---|---|
| `Enabled` | `true` | `false` makes every request `AssistantDisabled`; the dialog shows the unavailable state. |
| `RoleName` | `Reviewer` | Resolved in the **shared** library only. A team role with this name is never used. |
| `AgentName` | `atrium-role-assistant` | The dedicated neutral read-only OpenCode agent that actually runs the session. |
| `TimeoutSeconds` | `60` | Clamped to 10–300. |
| `MaxBriefChars` | `1000` | The human brief cap in characters, clamped 1–4,000; also bounded to 4,000 UTF-8 bytes. The UI counter and the server check read the same clamped value. |
| `MaxContextBytes` | `4096` | Truncates at a line boundary with `[truncated]`. |
| `MaxPromptBytes` | `16384` | The deterministic prompt cap. |
| `MaxDraftPromptChars` | `16384` | The drafted system-prompt cap, clamped 1,024–65,536. |
| `MaxResponseBytes` | `32768` | The OpenCode answer cap. |
| `MaxConcurrentDrafts` | `1` | Drafts this application instance may run at once, clamped 1–4; a further request is `AssistantBusy`. |

Every value above is a deployment setting with the stated default. The brief cap is configurable,
so the `AssistantBriefTooLong` copy stays length-neutral; the dialog shows the active cap next to
the counter and refuses a longer brief before the request leaves the browser.

Availability is checked in this order, before any session or scratch directory exists:

1. The caller must be an administrator (`IsAdminOrSystemAsync`); otherwise `AdminOnly`.
2. `Enabled` false or a blank `RoleName` is `AssistantDisabled`.
3. No shared role with `RoleName` is `AssistantRoleMissing`.
4. The role must have `edit`, `shell` and `subagent` all effectively `deny` (missing keys count as
   `deny`), a model that parses with `OpenCodeModelRefParser`, and a configured `AgentName` that
   is non-blank and **does not equal, case-insensitively, the `AgentName` of any role** (shared or
   team) in the database. A failure is `AssistantRoleUnsafe` or `AssistantModelInvalid`. The last
   check is the neutralisation guard: a role agent such as `reviewer`, `programmer` or
   `orchestrator` can never be selected by misconfiguration.
5. The brief is required and bounded; otherwise `AssistantBriefRequired` / `AssistantBriefTooLong`.
6. For team scope the team must exist and be active; otherwise `TeamGone` / `TeamArchived`.

**The `atrium-role-assistant` agent definition.** The standing instruction lives in one committed
OpenCode agent file, not in a database row and not in application code:

- **Discovery is system-wide, not project-local.** The assistant session's directory is
  `<project.RepoPath>/.atrium/role-assistant/<uuid>` inside an arbitrary managed project checkout.
  OpenCode discovers `.opencode/agents/` from that directory upward, so a file committed only to
  the AgentAtrium checkout is not discovered for another project. The agent is therefore installed
  in OpenCode's **system agent directory**, which is loaded for every location and every user:
  `/etc/opencode/agents/atrium-role-assistant.md` on Linux (including the preview, shared and
  worker containers) and `%ProgramData%\opencode\agents\atrium-role-assistant.md` on Windows. A
  user-global install at `~/.config/opencode/agents/atrium-role-assistant.md` (or
  `$XDG_CONFIG_HOME/opencode/agents/atrium-role-assistant.md`) is the equivalent fallback where
  the system directory is not writable. The file name and the frontmatter `name` both pin the
  agent id `atrium-role-assistant`, so the installed file must stay exactly
  `atrium-role-assistant.md` with `name: atrium-role-assistant`.
- **Committed source and deployment step.** The source of truth is
  `deploy/opencode/agents/atrium-role-assistant.md`, committed on `dev`. Every OpenCode runtime
  that serves AgentAtrium installs it before the assistant is enabled:
  - preview and container runtimes: bind-mount `<repo>/deploy/opencode/agents` read-only at
    `/etc/opencode/agents` on the `opencode` service (for the preview stack, add it in both
    `deploy/preview/compose.yaml` and any Komodo override that replaces that service's volumes),
    or copy the directory into the OpenCode image with
    `COPY deploy/opencode/agents/ /etc/opencode/agents/`;
  - an existing host or shared server: install the committed file with
    `install -D -m 0444 deploy/opencode/agents/atrium-role-assistant.md /etc/opencode/agents/atrium-role-assistant.md`
    during provisioning;
  - a Windows worker: copy the same file to
    `%ProgramData%\opencode\agents\atrium-role-assistant.md` in the worker deployment.

  This is a real deployment step, not a repository-only change, and the AgentAtrium checkout alone
  does not satisfy it. A runtime that has not installed the file rejects `SetAgentAsync` for the
  unknown agent; the request fails with `AssistantRoleMissing` (§9.4), `team-ai-unavailable` is
  shown, and no session or scratch directory is created. Deployment verifies one draft against a
  test project before `Enabled` is left on in production.
- Frontmatter and body, exactly (the body is the agent's system prompt; keep it neutral and free of
  any project, review or coding instruction):

  ```markdown
  ---
  name: atrium-role-assistant
  description: Drafts one AgentAtrium role from a short human brief. Read-only.
  mode: primary
  permissions:
    - action: edit
      resource: "*"
      effect: deny
    - action: shell
      resource: "*"
      effect: deny
    - action: subagent
      resource: "*"
      effect: deny
    - action: webfetch
      resource: "*"
      effect: deny
    - action: websearch
      resource: "*"
      effect: deny
  ---
  You draft exactly one AgentAtrium role from the brief and context in the user message.
  Answer with one JSON object using only the keys displayName, agentName, systemPrompt and
  permissions. Do not use tools. Do not read, write or run anything. Do not adopt any earlier
  role, review, coding or approval instruction; the brief is the only task.
  ```

  `mode: primary` is required because Atrium selects the agent for a main session. The permission
  actions match Atrium's `edit`/`shell`/`subagent` keys one-to-one, so the agent file,
  the `AssistantRoleUnsafe` gate and the resolved role's deny permissions all express the same
  intent. `read`/`glob`/`grep` are left at their defaults and are harmless: the scratch directory
  is empty and no repository path is passed as the task. The file does not set `hidden`, so the
  agent appears in OpenCode's agent list; nothing selects it implicitly, because Atrium sets it by
  id. Do not define a second `atrium-role-assistant` entry in `opencode.jsonc`; if a deployment
  ever does, its `agents.<id>` entry must merge with this file and must not re-enable a denied
  action. `description` is display-only and is not sent as part of the drafting prompt.

**Prompt neutralisation.** The session is created with the configured `AgentName`
(`atrium-role-assistant`), never with `role.AgentName`. The application never sends any
`Role.SystemPrompt`: a role's stored prompt is authoring metadata used by the role editor and by
the orchestrator's role-purpose list, and it is not part of the assistant request, the prompt or
the session. The only standing instruction is the installed
`/etc/opencode/agents/atrium-role-assistant.md` (or the Windows/system-directory equivalent)
above, which is neutral and read-only (`edit`, `shell` and `subagent` deny); it is not a project
role agent. The resolved role's deny permission gate is a second check on the same intent. The
deterministic prompt then restates the task and explicitly says to ignore any earlier role,
review, coding or approval instruction. Together these mean the shared `Reviewer` role can
supply the model and the deny-permission gate without its "review the diff / approve or reject"
intent ever reaching the drafting session. An unknown `AgentName` at OpenCode maps to
`AssistantRoleMissing`.

**Worker-aware scratch.** The assistant never opens a repository path on the server. It uses three
new worker commands, each on the existing `FileWrite` lane and each with a server-local
implementation used when `project.DefaultWorkerId` is null:

| Command | Request | Result | Behaviour |
|---|---|---|---|
| `files.prepareRoleAssistant` | `WorkerRoleAssistantScratchRequest(WorkerProjectRef Project, string ServerPath)` | `WorkerRoleAssistantScratchResult(ServerPath, LocalPath, HeadSha, Dirty)` | Maps the path, creates `<repo>/.atrium/role-assistant/<uuid>` recursively, ensures `<repo>/.atrium/.gitignore` contains `*` when absent (the same self-ignoring rule as `files.prepareEvidence`), then reads `HEAD` and the dirty state through the existing git helper. |
| `files.inspectRoleAssistant` | same request | `WorkerRoleAssistantInspection(int FileCount, string HeadSha, bool Dirty)` | Counts files below the scratch directory (excluding the directory itself) and re-reads `HEAD` and dirty state. It never deletes. |
| `files.removeRoleAssistant` | same request | `WorkerRoleAssistantRemoval(bool Removed, int FileCount)` | Refuses a path outside `.atrium/role-assistant/`, deletes the directory recursively and returns the file count it removed. |

- The server path is `<project.RepoPath>/.atrium/role-assistant/<uuid>`. The worker maps it with
  the same path mapping as runs; the server stores and passes only that server path. The server
  never calls `Directory.CreateDirectory`, `File.*` or a git API on a worker-local path.
- `.atrium/` is already self-ignoring in this repository (`.gitignore` line `.atrium/`). The
  prepare command additionally writes `<repo>/.atrium/.gitignore` containing `*` when it is
  absent, exactly like `files.prepareEvidence`, so a project whose own checkout lacks the entry
  stays clean. No tracked `.gitignore` is edited and the server writes no `.gitignore`.
- The session directory is the prepared scratch directory. `IOpenCodeRunApi.CreateSessionAsync`
  gains a `Guid? workerId = null` overload used only by the assistant: it sends the command to
  that worker instead of looking up a `Run` by worktree, because a role draft has no run. The
  assistant passes `project.DefaultWorkerId`; `null` keeps the session on the server-local
  OpenCode. The worker maps the directory before calling its OpenCode.
- Before creating the session the service records `HeadSha` and `Dirty` from prepare. After the
  session it calls inspect. A non-zero `FileCount`, a changed `HeadSha` or a changed dirty state
  discards the draft as `AssistantWroteFiles`. `.atrium` is ignored, so the file count is the
  check that catches a write into the scratch area; a write into another ignored path is outside
  this check, the same limitation as the reviewer gate.
- Cleanup (`files.removeRoleAssistant`) always runs in a `finally`, including on timeout,
  cancellation, invalid output and availability failures after prepare. A cleanup failure is
  logged with the code and does not by itself discard an otherwise valid draft; the scratch path is
  never reused.

- The prompt is deterministic and bounded: a system header, the redacted brief and the redacted
  context, at most `MaxPromptBytes` (16 KB). It asks for exactly one JSON object with exactly these
  keys: `displayName`, `agentName`, `systemPrompt`, `permissions` (object with optional `edit`,
  `shell`, `subagent`, each `allow`/`ask`/`deny`). No prose outside the object; one fenced JSON
  block is tolerated by the parser.
- Timeout: the total request deadline is `TimeoutSeconds` from admission. On expiry the server
  interrupts the session exactly once and returns `AssistantTimeout`; a failed interrupt does not
  change the typed failure. Cleanup still runs.
- The session uses a new `OpenCodeSessionKind.RoleAssistant`. `WorkerOpenCodeRouter` marks the
  create-session command and every later command of that session with `roleAssistant: true`. The
  worker registers a bounded `OpenCodeRoleAssistant` lane (`OpenCodeRoleAssistantConcurrency`,
  default 1, clamped 1–2) and accepts only commands carrying the flag. An older worker that does
  not know the flag ignores the unknown boolean and runs the command on its default OpenCode lane;
  that is the documented fallback, and the deployment updates workers before relying on lane
  isolation. The lane is separate from the builder, reviewer, live and remediation-chat lanes.
- The server also holds one assistant slot per application instance (`SemaphoreSlim(1, 1)`,
  acquired with `Wait(0)`). If it is not free, the request fails immediately with `AssistantBusy`
  and no session or scratch is created; it never waits and never queues behind itself. A worker
  lane that is busy is different: the command waits inside the worker queue and is bounded by the
  request timeout, which surfaces as `AssistantTimeout`.
- Only one assistant request per administrator circuit at a time. A second generate click is
  ignored while the first is in flight.

### 9.4 Output, caps and typed failures

Response body cap: 32 KB (`MaxResponseBytes`). Parsed and validated with the same rules as manual
role creation:

| Field | Rule |
|---|---|
| `displayName` | 1–120 chars after trim (the existing `Role.Name` column and cap); used to prefill `Role.Name`. |
| `agentName` | 1–120 chars, `^[A-Za-z0-9][A-Za-z0-9._-]*$`; used to prefill `Role.AgentName`. |
| `systemPrompt` | 1–16,384 chars after trim. |
| `permissions` | JSON object with only `edit`, `shell`, `subagent`, each `allow`/`ask`/`deny`; at most 4,096 bytes. |

The parser accepts a raw object or exactly one fenced JSON block, rejects unknown or missing keys,
wrong types, extra top-level values and trailing prose, and never guesses. A valid draft is
returned to the dialog only; it is not written anywhere.

Typed failures (`code`, stable English in the API/log, localized in the UI). Every code below is
reachable and is raised by exactly the condition named:

| Code | Raised when |
|---|---|
| `AssistantDisabled` | `Enabled` is false or `RoleName` is blank. |
| `AssistantRoleMissing` | The shared role does not exist, or OpenCode rejects the configured `AgentName` as unknown. |
| `AssistantRoleUnsafe` | The resolved role's permissions are not all `deny`, or `AgentName` is blank or equals any role's `AgentName`. |
| `AssistantModelInvalid` | The resolved role's model does not parse. |
| `AssistantBriefRequired` | The brief is empty or whitespace. |
| `AssistantBriefTooLong` | The brief exceeds `MaxBriefChars` (default 1,000, clamped 1–4,000) or 4,000 UTF-8 bytes. |
| `AssistantUnreachable` | The worker is offline/revoked, or the OpenCode transport fails for a reason other than a timeout or an unknown agent. |
| `AssistantTimeout` | The total request deadline expires, including a wait inside the worker's assistant lane. The session is interrupted once. |
| `AssistantCancelled` | The human cancels or the circuit closes while the request is in flight. |
| `AssistantOutputTooLarge` | The answer exceeds 32 KB. |
| `AssistantInvalidOutput` | The answer is not one valid object matching the field rules above. |
| `AssistantWroteFiles` | The scratch file count is non-zero or the checkout `HEAD`/dirty state changed. |
| `AssistantBusy` | The per-instance single assistant slot is already held; the request fails immediately. |

There is no generic `AssistantUnavailable` failure code: the UI's `team-ai-unavailable` state shows
the specific `AssistantDisabled` / `AssistantRoleMissing` / `AssistantRoleUnsafe` message, or the
`AssistantUnreachable` message when the worker is offline.

Each failure: no role, no team and no audit row is written; the human can retry after the cause is
fixed. The server logs the code and the request duration only, never the brief, context, prompt or
raw output. The response never echoes secrets and never stores the draft in memory beyond the
request.

### 9.5 Human confirmation

- The dialog shows the draft as editable fields. `team-ai-apply` copies it into the normal role
  editor; `role-save` then performs the ordinary create/update validation and write.
- There is no auto-save, no background save, no "save on close" and no draft row. Closing,
  discarding, navigating away or losing the circuit discards the draft.
- If the team is archived or deleted before Save, Save fails with `TeamArchived`/`TeamGone` and
  writes nothing. If the role name now conflicts, `RoleNameTaken` is returned.
- The existing role editor never treats assistant output as trusted: it revalidates every field
  and shows the same typed errors as a manual entry.

## 10. Localization

The shipped UI uses the type-safe catalog in `src/AgentAtrium.Web/Localization`
(`EnglishText`/`CzechText`, `AtriumText` groups), not ad-hoc strings. Add a new `TeamText` group and
extend the existing groups below; implement every row in both catalogs in the same change. The
parity test (`docs/LOCALIZATION.md` §11.1, `LocalizationCatalogTests`) fails on a missing or extra
member. `docs/LOCALIZATION.md` §10.1 records the same shipped catalog and labels the `.resx` layout
as the original design record, so the two documents agree; do not add a `Resources` folder for this
slice. Keys are stable and never localized; only the values are. Test IDs and `data-*` values are
not translated. Every typed code in §5.7,
§6.3, §6.5, §7.6 and §9.4 has exactly one `Errors.*` row below, so no code can reach the UI without
a localized message.

### 10.1 Teams and roles

| Key (member) | English | Czech |
|---|---|---|
| `Team.Title` | Teams | Týmy |
| `Team.Subtitle` | Groups of agents and roles inside this project | Skupiny agentů a rolí v tomto projektu |
| `Team.New` | New team | Nový tým |
| `Team.Name` | Team name | Název týmu |
| `Team.Slug` | Slug | Slug |
| `Team.SlugHint` | Lower-case letters, digits and hyphens. It cannot change later. | Malá písmena, číslice a pomlčky. Později je nelze změnit. |
| `Team.Color` | Colour | Barva |
| `Team.Icon` | Icon | Ikona |
| `Team.IconCode` | Code | Kód |
| `Team.IconMegaphone` | Megaphone | Megafon |
| `Team.IconPeople` | People | Lidé |
| `Team.IconCalculator` | Calculator | Kalkulačka |
| `Team.IconBriefcase` | Briefcase | Aktovka |
| `Team.IconWrench` | Wrench | Klíč |
| `Team.IconFolders` | Folders | Složky |
| `Team.IconSparkles` | Sparkles | Jiskry |
| `Team.Description` | Description | Popis |
| `Team.DescriptionPlaceholder` | What this team owns (optional) | Co tento tým zajišťuje (nepovinné) |
| `Team.Preset` | Preset | Předvolba |
| `Team.PresetDevelopment` | Development | Vývoj |
| `Team.PresetMarketing` | Marketing | Marketing |
| `Team.PresetHr` | HR | Lidské zdroje |
| `Team.PresetAccounting` | Accounting | Účetnictví |
| `Team.PresetCustom` | Custom | Vlastní |
| `Team.DefaultBadge` | Default | Výchozí |
| `Team.ArchivedBadge` | Archived | Archivováno |
| `Team.MakeDefault` | Make default | Nastavit jako výchozí |
| `Team.Edit` | Edit team | Upravit tým |
| `Team.Archive` | Archive team | Archivovat tým |
| `Team.Restore` | Restore team | Obnovit tým |
| `Team.Delete` | Delete team | Smazat tým |
| `Team.Save` | Save team | Uložit tým |
| `Team.Cancel` | Cancel | Zrušit |
| `Team.DeleteTitle` | Delete "{0}"? | Smazat tým „{0}“? |
| `Team.DeleteWarning` | This permanently deletes the team. Teams with agents, tasks, roles or boosts cannot be deleted; archive them instead. | Tým bude trvale smazán. Týmy s agenty, úkoly, rolemi nebo navýšeními smazat nelze; místo toho je archivujte. |
| `Team.DeleteNameLabel` | Type the team name to confirm | Potvrďte napsáním názvu týmu |
| `Team.DeleteConfirm` | Delete team permanently | Trvale smazat tým |
| `Team.DeleteNameMismatch` | The name does not match. Nothing was deleted. | Název nesouhlasí. Nic nebylo smazáno. |
| `Team.Loading` | Loading teams… | Načítání týmů… |
| `Team.Empty` | No teams yet. Create the first team. | Zatím žádné týmy. Vytvořte první tým. |
| `Team.Roles` | Team roles | Role týmu |
| `Team.RolesEmpty` | This team has no roles yet. | Tým zatím nemá žádné role. |
| `Team.RolesLoading` | Loading roles… | Načítání rolí… |
| `Team.NewRole` | New role | Nová role |
| `Team.DraftWithAi` | Draft with AI | Navrhnout pomocí AI |
| `Team.AgentCount(int)` | `1 agent`; `{0} agents` | `1 agent`; `{0} agenti`; `{0} agentů` |
| `Team.RoleCount(int)` | `1 role`; `{0} roles` | `1 role`; `{0} role`; `{0} rolí` |
| `Team.TaskCount(int)` | `1 active task`; `{0} active tasks` | `1 aktivní úkol`; `{0} aktivní úkoly`; `{0} aktivních úkolů` |
| `Team.NoAgents` | No agents in this team. | V tomto týmu nejsou žádní agenti. |
| `Team.ArchivedHint` | This team is archived. New work, hires and role changes are paused. | Tým je archivovaný. Nová práce, nábor a změny rolí jsou pozastaveny. |
| `Team.SharedLibrary` | Shared library | Sdílená knihovna |
| `Team.SharedLibraryHint` | Roles available to every team in every project. | Role dostupné všem týmům ve všech projektech. |
| `Team.SharedRolesEmpty` | No shared roles. | Žádné sdílené role. |
| `Team.AdminOnly` | Admin only | Pouze správce |
| `Team.ScopeTeam` | Team role | Role týmu |
| `Team.ScopeShared` | Shared role | Sdílená role |
| `Team.MoveAgent` | Move to team | Přesunout do týmu |
| `Team.MoveAgentTitle` | Move {0} to another team | Přesunout agenta {0} do jiného týmu |
| `Team.MoveAgentBusy` | The agent is running or reserved for a task. | Agent právě běží nebo je rezervovaný pro úkol. |
| `Team.MoveAgentTemporary` | A temporary agent belongs to its boost. | Dočasný agent patří svému navýšení. |
| `Team.HireInto` | Hire into team | Nabrat do týmu |
| `Team.Capacity(int busy, int total)` | `{0} busy / 1 agent`; `{0} busy / {1} agents` | `{0} zaneprázdněno / 1 agent`; `{0} zaneprázdněno / {1} agenti`; `{0} zaneprázdněno / {1} agentů` |
| `Team.RetainedAgents(int)` | `1 retained temporary agent`; `{0} retained temporary agents` | `1 pozdržený dočasný agent`; `{0} pozdržení dočasní agenti`; `{0} pozdržených dočasných agentů` |
| `Team.AgentTeam` | Team | Tým |
| `Team.AgentTeamLocked` | This role belongs to this team. | Tato role patří tomuto týmu. |

### 10.2 Role editor and assistant

| Key (member) | English | Czech |
|---|---|---|
| `Team.RoleName` | Role name | Název role |
| `Team.RoleAgentName` | OpenCode agent name | Název agenta v OpenCode |
| `Team.RoleModel` | Model (optional) | Model (nepovinné) |
| `Team.RolePrompt` | System prompt | Systémový prompt |
| `Team.RolePermissions` | Permissions JSON | Oprávnění (JSON) |
| `Team.RoleScope` | Scope | Rozsah |
| `Team.RoleDelete` | Delete role | Smazat roli |
| `Team.RoleDeleteTitle` | Delete role "{0}"? | Smazat roli „{0}“? |
| `Team.RoleDeleteBlocked` | This role has agents or run history and cannot be deleted. | Role má agenty nebo historii běhů, a proto ji nelze smazat. |
| `Team.AiTitle` | AI role assistant | Asistent role AI |
| `Team.AiIntro` | Describe the role in a few sentences. The assistant only drafts; nothing is saved until you confirm. | Popište roli v několika větách. Asistent pouze navrhne text; nic se neuloží, dokud to nepotvrdíte. |
| `Team.AiBrief` | Brief | Zadání |
| `Team.AiBriefPlaceholder` | What should this role do, and what should it never do? | Co má tato role dělat a co nikdy dělat nemá? |
| `Team.AiContext` | Context sent with the brief | Kontext odeslaný se zadáním |
| `Team.AiGenerate` | Generate draft | Vygenerovat návrh |
| `Team.AiCancel` | Cancel | Zrušit |
| `Team.AiDiscard` | Discard draft | Zahodit návrh |
| `Team.AiApply` | Use draft in editor | Použít návrh v editoru |
| `Team.AiIdle` | Enter a brief and generate a draft. | Zadejte zadání a vygenerujte návrh. |
| `Team.AiBusy` | Drafting the role… | Navrhuji roli… |
| `Team.AiPreview` | Draft preview | Náhled návrhu |
| `Team.AiUnavailable` | The role assistant is not available. Nothing was saved. | Asistent role není dostupný. Nic nebylo uloženo. |
| `Team.AiReadOnlyNote` | The assistant runs read-only and cannot edit files, run shell commands or save a role. | Asistent běží pouze pro čtení a nemůže upravovat soubory, spouštět příkazy ani ukládat role. |
| `Team.AiApplied` | Draft copied to the role editor. Nothing is saved yet. | Návrh byl zkopírován do editoru role. Zatím není uložen. |

### 10.3 Board, office, task and boost labels

| Key (member) | English | Czech |
|---|---|---|
| `ProjectPanel.Teams` | Teams | Týmy |
| `ProjectPanel.TeamEmpty` | No teams in this snapshot. | V tomto snímku nejsou žádné týmy. |
| `ProjectPanel.TeamNoAgents` | No agents in this team. | V tomto týmu nejsou žádní agenti. |
| `ProjectPanel.TeamToggle` | Show or hide team {0} | Zobrazit nebo skrýt tým {0} |
| `ProjectPanel.TeamArchived` | Archived team | Archivovaný tým |
| `Board.NewTaskTeam` | Team | Tým |
| `Board.TaskTeam` | Team {0} | Tým {0} |
| `Board.TeamRequired` | Choose a team for this task. | Vyberte pro úkol tým. |
| `Board.NoTeams` | No active team in this project. | V projektu není žádný aktivní tým. |
| `Board.NoOrchestratorTeam` | This team has no Orchestrator agent. Hire or move an Orchestrator agent into this team first. | Tento tým nemá agenta Orchestrátor. Nejprve do týmu přidejte nebo přesuňte agenta Orchestrátor. |
| `Hire.Team` | Team | Tým |
| `Hire.TeamLocked` | This role belongs to this team. | Tato role patří tomuto týmu. |
| `Office.TeamCount(int busy, int total)` | `{0} busy / 1 agent`; `{0} busy / {1} agents` | `{0} zaneprázdněno / 1 agent`; `{0} zaneprázdněno / {1} agenti`; `{0} zaneprázdněno / {1} agentů` |
| `Office.TeamNoAgents` | No agents in this team. | V tomto týmu nejsou žádní agenti. |
| `Office.TeamToggle` | Show or hide team {0} | Zobrazit nebo skrýt tým {0} |
| `Boost.Team` | Team | Tým |
| `Metrics.TeamFilter` | Team | Tým |
| `Metrics.AllTeams` | All teams | Všechny týmy |

### 10.4 Messages and errors

| Key (member) | English | Czech |
|---|---|---|
| `Messages.TeamSaved` | Team saved. | Tým byl uložen. |
| `Messages.TeamCreated` | Team created. | Tým byl vytvořen. |
| `Messages.TeamArchived` | Team archived. | Tým byl archivován. |
| `Messages.TeamRestored` | Team restored. | Tým byl obnoven. |
| `Messages.TeamDeleted` | Team deleted. | Tým byl smazán. |
| `Messages.TeamDefaultChanged` | Default team changed. | Výchozí tým byl změněn. |
| `Messages.AgentMoved` | Agent moved to {0}. | Agent byl přesunut do týmu {0}. |
| `Messages.RoleSaved` | Role saved. | Role byla uložena. |
| `Messages.RoleDeleted` | Role deleted. | Role byla smazána. |
| `Errors.TeamNameRequired` | Enter a team name. | Zadejte název týmu. |
| `Errors.TeamNameTooLong` | The team name is longer than 60 characters. | Název týmu je delší než 60 znaků. |
| `Errors.TeamNameInvalid` | The team name contains characters that are not allowed. | Název týmu obsahuje nepovolené znaky. |
| `Errors.TeamNameTaken` | A team with this name already exists in this project. | Tým s tímto názvem už v projektu existuje. |
| `Errors.TeamNameMismatch` | The name does not match. Nothing was deleted. | Název nesouhlasí. Nic nebylo smazáno. |
| `Errors.TeamBoostActive` | Stop the active boost before archiving this team. | Před archivací týmu zastavte aktivní navýšení. |
| `Errors.TeamSlugInvalid` | Use lower-case letters, digits and hyphens only. | Použijte pouze malá písmena, číslice a pomlčky. |
| `Errors.TeamSlugTaken` | This slug is already used in this project. | Tento slug už je v projektu použitý. |
| `Errors.TeamSlugReserved` | This slug is reserved. | Tento slug je vyhrazený. |
| `Errors.TeamColorInvalid` | Use a colour in #rrggbb form. | Použijte barvu ve formátu #rrggbb. |
| `Errors.TeamIconInvalid` | Choose one of the offered icons. | Vyberte jednu z nabízených ikon. |
| `Errors.TeamDescriptionTooLong` | The description is longer than 400 characters. | Popis je delší než 400 znaků. |
| `Errors.TeamLastActive` | A project must keep one active team. | Projekt musí mít alespoň jeden aktivní tým. |
| `Errors.TeamDefault` | The default team cannot be archived. | Výchozí tým nelze archivovat. |
| `Errors.TeamArchived` | This team is archived. Restore it first. | Tým je archivovaný. Nejprve jej obnovte. |
| `Errors.TeamInUse` | The team has agents, tasks, roles or boosts. Archive it instead. | Tým má agenty, úkoly, role nebo navýšení. Místo smazání jej archivujte. |
| `Errors.TeamInvariantBroken` | The project has no valid team assignment. Reload or contact an administrator. | Projekt nemá platné přiřazení týmu. Načtěte stránku znovu nebo kontaktujte správce. |
| `Errors.TeamGone` | The team no longer exists. Reload the page. | Tým už neexistuje. Načtěte stránku znovu. |
| `Errors.NoOrchestratorTeam` | This team has no Orchestrator agent. Add or move one into this team first. | Tento tým nemá agenta Orchestrátor. Nejprve do něj agenta přidejte nebo přesuňte. |
| `Errors.ProjectGone` | The project no longer exists. Reload the page. | Projekt už neexistuje. Načtěte stránku znovu. |
| `Errors.ProjectArchived` | This project is archived. Restore it first. | Projekt je archivovaný. Nejprve jej obnovte. |
| `Errors.AdminOnly` | Only an administrator can change teams and roles. | Týmy a role může měnit pouze správce. |
| `Errors.AgentGone` | The agent no longer exists. Reload the page. | Agent už neexistuje. Načtěte stránku znovu. |
| `Errors.AgentBusy` | The agent is running or reserved for a task. Try again when it is idle. | Agent právě běží nebo je rezervovaný pro úkol. Zkuste to znovu, až bude volný. |
| `Errors.AgentTeamMismatch` | A team role can only be assigned inside its own team. | Roli týmu lze přiřadit pouze v rámci jejího týmu. |
| `Errors.RoleGone` | The role no longer exists. Reload the page. | Role už neexistuje. Načtěte stránku znovu. |
| `Errors.RoleTeamMismatch` | This role belongs to another team. | Tato role patří jinému týmu. |
| `Errors.RoleNameRequired` | Enter a role name. | Zadejte název role. |
| `Errors.RoleNameTooLong` | The role name is longer than 120 characters. | Název role je delší než 120 znaků. |
| `Errors.RoleNameInvalid` | The role name contains characters that are not allowed. | Název role obsahuje nepovolené znaky. |
| `Errors.RoleNameTaken` | A role with this name already exists in this scope. | Role s tímto názvem už v tomto rozsahu existuje. |
| `Errors.RoleAgentNameInvalid` | Use 1–120 letters, digits, dots, underscores or hyphens; start with a letter or digit. | Použijte 1–120 písmen, číslic, teček, podtržítek nebo pomlček; začněte písmenem nebo číslicí. |
| `Errors.RoleModelInvalid` | The model must be a valid OpenCode reference, for example provider/model. | Model musí být platná reference OpenCode, například provider/model. |
| `Errors.RolePromptRequired` | Enter a system prompt. | Zadejte systémový prompt. |
| `Errors.RolePromptTooLong` | The system prompt is longer than 16,384 characters. | Systémový prompt je delší než 16 384 znaků. |
| `Errors.RolePermissionsInvalid` | Use a JSON object with only edit, shell and subagent, each allow, ask or deny. | Použijte JSON objekt pouze s klíči edit, shell a subagent a hodnotami allow, ask nebo deny. |
| `Errors.RoleInUseAgents` | The role is used by an agent and cannot be deleted. | Roli používá agent, a proto ji nelze smazat. |
| `Errors.RoleInUseRuns` | The role has run history and cannot be deleted. | Role má historii běhů, a proto ji nelze smazat. |
| `Errors.RoleInUseTasks` | The role is used by an open task and cannot be deleted. | Roli používá otevřený úkol, a proto ji nelze smazat. |
| `Errors.RoleInUseAsReviewer` | This role is a reviewer for an active project. Change the reviewer role before renaming it. | Tato role je recenzentem aktivního projektu. Před přejmenováním změňte roli recenzenta. |
| `Errors.RoleReviewerUnsafe` | A reviewer role must keep edit, shell and subagent set to deny. | Role recenzenta musí mít edit, shell a subagent nastavené na deny. |
| `Errors.ReviewerRoleMissing` | The reviewer role does not exist for this team. | Role recenzenta pro tento tým neexistuje. |
| `Errors.ReviewerRoleInvalid` | The reviewer role has no OpenCode agent name. | Role recenzenta nemá název agenta v OpenCode. |
| `Errors.ReviewerModelInvalid` | The reviewer role has an invalid model. | Role recenzenta má neplatný model. |
| `Errors.ReviewerRoleUnsafe` | The reviewer role must keep edit, shell and subagent set to deny. | Role recenzenta musí mít edit, shell a subagent nastavené na deny. |
| `Errors.RoleScopeImmutable` | A role cannot change between shared and team scope. Create a new role instead. | Role nemůže změnit rozsah mezi sdílenou a týmovou. Vytvořte novou roli. |
| `Errors.BoostTeamMismatch` | Every task in this boost must belong to the boost team. | Každý úkol v tomto navýšení musí patřit týmu navýšení. |
| `Errors.AssistantBriefRequired` | Enter a short brief for the role. | Zadejte krátké zadání role. |
| `Errors.AssistantBriefTooLong` | The brief is longer than the configured limit. | Zadání je delší než povolený limit. |
| `Errors.AssistantTimeout` | The draft timed out. Try again. Nothing was saved. | Návrh vypršel. Zkuste to znovu. Nic nebylo uloženo. |
| `Errors.AssistantUnreachable` | The assistant could not be reached. Nothing was saved. | Asistenta se nepodařilo kontaktovat. Nic nebylo uloženo. |
| `Errors.AssistantInvalidOutput` | The assistant returned an invalid draft. Nothing was saved. | Asistent vrátil neplatný návrh. Nic nebylo uloženo. |
| `Errors.AssistantOutputTooLarge` | The assistant returned too much text. Nothing was saved. | Asistent vrátil příliš mnoho textu. Nic nebylo uloženo. |
| `Errors.AssistantWroteFiles` | The draft was discarded because the assistant changed files. | Návrh byl zahozen, protože asistent změnil soubory. |
| `Errors.AssistantBusy` | The assistant is busy. Try again in a moment. | Asistent je zaneprázdněný. Zkuste to za chvíli. |
| `Errors.AssistantCancelled` | The draft was cancelled. Nothing was saved. | Návrh byl zrušen. Nic nebylo uloženo. |
| `Errors.AssistantDisabled` | The role assistant is switched off. | Asistent role je vypnutý. |
| `Errors.AssistantRoleMissing` | The assistant's role or agent does not exist. | Role nebo agent asistenta neexistuje. |
| `Errors.AssistantRoleUnsafe` | The assistant must use the dedicated read-only agent; keep edit, shell and subagent set to deny. | Asistent musí používat vyhrazeného agenta pouze pro čtení; ponechte edit, shell a subagent na deny. |
| `Errors.AssistantModelInvalid` | The assistant's role has an invalid model. | Role asistenta má neplatný model. |

Copy rules: English sentence case, no exclamation marks, no trailing period on buttons and labels;
Czech infinitive for actions and no `prosím` padding, per `docs/LOCALIZATION.md`. Count methods take
the number(s) and return the whole phrase; Razor never concatenates a number with a noun fragment.
English uses the `1` and other forms shown, Czech uses the 1 / 2–4 / other forms shown, and a test
pins 0, 1, 2 and 5 for every count method. Existing English historical text is never rewritten.

## 11. `data-testid` contract

Names are part of the automation contract and are never localized or renamed.

| Area | Test IDs |
|---|---|
| Settings teams | `settings-teams`, `team-list`, `team-list-loading`, `team-list-error`, `team-empty`, `team-new`, `team-card`, `team-icon`, `team-color`, `team-name`, `team-slug`, `team-default-badge`, `team-archived-badge`, `team-agent-count`, `team-retained-agent-count`, `team-role-count`, `team-task-count`, `team-actions`, `team-edit`, `team-make-default`, `team-archive`, `team-restore`, `team-delete`, `team-message`, `team-error` |
| Team dialog | `team-dialog`, `team-dialog-busy`, `team-dialog-error`, `team-name-input`, `team-slug-input`, `team-color-input`, `team-icon-input`, `team-description-input`, `team-preset-development`, `team-preset-marketing`, `team-preset-hr`, `team-preset-accounting`, `team-preset-custom`, `team-save`, `team-cancel` |
| Team delete | `team-delete-dialog`, `team-delete-name`, `team-delete-error`, `team-delete-confirm`, `team-delete-cancel` |
| Team roles | `team-roles`, `team-roles-loading`, `team-roles-error`, `team-roles-empty`, `team-role`, `team-role-new`, `team-role-ai`, `team-role-editor`, `role-scope`, `role-agent-count` |
| Shared library | `settings-role-library`, `settings-roles-empty`, `settings-roles-error`, `settings-role`, `settings-role-create` |
| Role editor | `role-name-input`, `role-agent-name-input`, `role-model-input`, `role-prompt-input`, `role-permissions-input`, `role-save`, `role-cancel`, `role-delete`, `role-delete-dialog`, `role-delete-confirm`, `role-ai-draft`, `role-message`, `role-error` |
| AI assistant | `team-ai-dialog`, `team-ai-brief`, `team-ai-context`, `team-ai-context-item`, `team-ai-generate`, `team-ai-cancel`, `team-ai-discard`, `team-ai-apply`, `team-ai-idle`, `team-ai-busy`, `team-ai-preview`, `team-ai-display-name`, `team-ai-agent-name`, `team-ai-prompt`, `team-ai-permissions`, `team-ai-error`, `team-ai-unavailable` |
| Board left panel | `project-panel-team-group`, `project-panel-team-title`, `project-panel-team-toggle`, `project-panel-team-members`, `project-panel-team-agent-count`, `project-panel-team-role-count`, `project-panel-team-task-count`, `project-panel-team-agents-empty`, `project-panel-team-archived`, `project-panel-team-empty` |
| Office | `office-floor-roster`, `office-desk`, `office-desk-team`, `office-team-group`, `office-team-title`, `office-team-toggle`, `office-team-count`, `office-team-agents-empty` |
| Tasks | `new-task-modal`, `new-task-message`, `new-task-budget`, `new-task-send`, `new-task-team`, `new-task-teams-loading`, `new-task-teams-empty`, `new-task-teams-error`, `new-task-error`, `task-team` |
| Hire and move | `hire-team`, `hire-role`, `hire-team-capacity`, `agent-team`, `agent-move-team`, `agent-move-dialog`, `agent-team-select`, `agent-move-save`, `agent-move-cancel`, `agent-move-error`, `agent-editor-team`, `agent-editor-role`, `agent-editor-busy`, `agent-editor-error` |
| Boost and metrics | `boost-team`, `metrics-team-filter` |

`new-task-role` is intentionally absent from this contract: no element with that testid may exist
in the New request composer, and test 63 asserts its absence. `new-task-teams-loading` renders the
existing `Team.Loading` copy (`Loading teams…` / `Načítání týmů…`).

Shipped IDs this slice reuses unchanged (do not rename them; existing tests assert them):
`project-panel`, `project-panel-project`, `project-panel-team` (the outer section that wraps all
team groups), `project-panel-team-heading` (its `id`), `project-panel-agent`,
`project-panel-agent-group`, `project-panel-role-heading`, `project-panel-supervisor`,
`project-panel-opencode`, `pixel-office`, `office-floor-roster`, `office-desk`,
`office-approval-desk`, `office-selection`, `ring-legend-trigger`, `hire-button-sidebar`,
`boost-button-sidebar`, `settings-role-library`, `settings-role`, `hire-role`. The team groups
render inside the existing `project-panel-team` section; the new `project-panel-team-group`
testid nests there and does not replace it.

ARIA id convention: ids that repeat per team carry a `-{teamId}` suffix
(`project-panel-team-title-{teamId}`, `project-panel-team-members-{teamId}`,
`office-team-title-{teamId}`, `office-team-desks-{teamId}`,
`project-panel-role-heading-{teamId}-{index}`). `data-testid` values never carry the suffix; only
`id`/`aria-labelledby`/`aria-controls` do.

Required data attributes:

- `team-card`: `data-team-id`, `data-default`, `data-archived`.
- `team-delete-error`, `team-dialog-error`, `role-error`, `team-ai-error`, `new-task-error`:
  `data-reason` set to the stable machine code from §5.7, §6.3, §7.6 or §9.4.
- `team-role`: `data-role-id`, `data-team-id`, `data-scope="team"`.
- `project-panel-team-group` and `office-team-group`: `data-team-id`, `data-archived`.
- `project-panel-team-group`: `aria-labelledby="project-panel-team-title-{teamId}"`.
- `project-panel-team-toggle` and `office-team-toggle`: `aria-expanded`,
  `aria-controls` pointing at the matching per-team id.
- `task-team`: `data-team-id`, `title` with the full team name.
- `new-task-team` and `hire-team`: `data-selected-team-id`.
- `new-task-team` options: `data-orchestrator="true|false"`; a `false` option is disabled.
- `agent-team`: `data-team-id`.
- `office-desk`: `data-team-id` in addition to its shipped attributes.
- `office-desk-team`: a `<span>` inside `office-desk` with `data-team-id`, `data-team-color`,
  `data-team-icon`; its text is the team name. It is not rendered on the canvas and is not a
  top-level element.
- `agent-editor-team`, `agent-editor-role`: the selected option carries `data-team-id` /
  `data-role-id`; the team select is `disabled` when a team role locks it.
- `team-retained-agent-count` is absent when the team has no retained temporary agents.

## 12. Non-goals

- Cross-project teams or a team shared between projects. A team belongs to one project.
- A role picker in the Aria New request composer. The goal is always the selected team's
  Orchestrator; only Aria chooses child roles.
- Per-team budgets, per-team cost gates or per-team capacity settings. Project/daily/task budgets
  and the persisted roster remain the only limits.
- A second fair-share layer between teams inside a project; the project pool and per-team roster
  are the capacity model.
- Changing `WorkScope` semantics or automatically namespacing scopes by team.
- Moving tasks between teams, or moving a team role between teams/scopes.
- Per-user team membership, team-level permissions or a public team marketplace.
- A team-specific office layout, furniture, canvas geometry or hidden desks. Office grouping is a
  roster/list projection plus a plaque marker; every real desk is still drawn.
- Deleting history when a team is deleted; teams with history are archived instead.
- Auto-saving AI drafts, a draft history, a second role-assistant model setting per team, or a
  general chat product.
- Rewriting existing task, run, review or prompt text when teams or languages change.
- Any change to run execution, worktrees, verify, review verdicts, merge, lease recovery or
  project lifecycle other than the explicit delete order in §4.6.

## 13. Acceptance-test inventory for `docs/TESTING.md`

The Programmer and QA tasks that implement this document add each row below to the inventory in
`docs/TESTING.md` and write the test. Layer names match `docs/TESTING.md` §2. UI tests assert
rendered text, `data-testid`, `data-*` values, `aria-expanded`, disabled state and persisted rows,
never only "the handler ran".

1. `TeamsMigrationTests.Migrate_CreatesOneDefaultTeamForEveryExistingProject` — integration; two
   projects, one team each, `Development` preset, `IsDefault = true`, unique slugs.
2. `TeamsMigrationTests.Migrate_KeepsSeededRolesShared` — every pre-existing role has
   `TeamId IS NULL`; the seeded role names still resolve globally.
3. `TeamsMigrationTests.Migrate_MovesEveryExistingAgentIntoItsDefaultTeam` — permanent, active
   temporary and retained temporary agents all get their project's default team; ids, roles,
   desks and cost are unchanged.
4. `TeamsMigrationTests.Migrate_BackfillsTaskTeamFromRoleOrDefault` — a task with a team role gets
   that role's team; a task with a shared role or no role gets the default team.
5. `TeamsMigrationTests.Migrate_BackfillsBoostsAndKeepsTheirAgents` — boost team equals the default
   team and its temporary agents' team matches.
6. `TeamsMigrationTests.Migrate_PreservesRunApprovalAndEventRows` — counts and sampled payloads of
   `Runs`, `RunEvents` and `Approvals` are identical before and after.
7. `TeamsMigrationTests.Migrate_OnRealDemoSeed_PreservesRowsAndLeavesNoPendingMigrations` —
   applies the real seed with demo data (ten demo tasks), migrates, asserts one default team,
   every seeded agent and every demo task staffed with that team, and no pending migrations.
8. `TeamsMigrationTests.Down_RemovesTeamSchemaAndReportsDuplicateRoleNames` — down on a clean
   upgrade succeeds; with two team roles named `Reviewer` it fails with the documented message
   and changes nothing.
9. `TeamSchemaTests.DefaultIndex_RejectsASecondDefaultTeam`.
10. `TeamSchemaTests.NameIndex_RejectsDuplicateNamesCaseInsensitivelyAndAllowsTheSameNameInAnotherProject`.
11. `TeamSchemaTests.SlugIndex_RejectsDuplicatesAndAllowsTheSameSlugInAnotherProject`.
12. `TeamSchemaTests.CompositeForeignKeys_RejectAnAgentOrTaskInAnotherProjectsTeam`.
13. `TeamSchemaTests.RoleNameIndexes_AllowTheSameNameInTwoTeamsButNotTwiceInOneTeamOrInTheSharedLibrary`.
14. `TeamSettingsServiceTests.Create_AppliesPresetPrefillAndPersistsAfterReRead` — all five presets;
   the row is re-read exactly as saved.
15. `TeamSettingsServiceTests.Create_DerivesUniqueSlugFromCzechName` — `Vývoj a provoz` becomes
   `vyvoj-a-provoz`; a collision gets `-2`; a reserved slug is refused.
16. `TeamSettingsServiceTests.Create_RejectsInvalidNameColourIconAndDescriptionWithTypedCodes`.
17. `TeamSettingsServiceTests.Update_EditsNameColourIconDescriptionOnlyAndKeepsSlug`.
18. `TeamSettingsServiceTests.SetDefault_PromotesOneAndDemotesTheOldDefaultInOneTransaction`.
19. `TeamSettingsServiceTests.Archive_RefusesDefaultAndLastActiveTeam`.
20. `TeamSettingsServiceTests.Archive_StopsNewClaimsButLetsAnInFlightRunFinish` — queue count drops,
   the existing run completes, restore makes the task claimable again.
21. `TeamSettingsServiceTests.Delete_RefusesStaffedTeamTasksRolesAndBoostsWithBlockingCounts`.
22. `TeamSettingsServiceTests.Delete_RequiresTheExactNameAndRemovesOnlyAnEmptyTeam`.
23. `TeamSettingsServiceTests.Delete_DefaultTeamPromotesTheOldestRemainingActiveTeam`.
24. `TeamSettingsServiceTests.Writes_AreAdminOnlyAndArchivedProjectRefusesEveryWrite`.
25. `TeamSettingsServiceTests.MoveAgent_MovesAnIdleAgentOutOfAnArchivedTeamAndRefusesBusyTemporaryOrTeamRoleMismatch`.
26. `TeamSettingsServiceTests.Hire_WithTeamRoleForcesThatTeamAndRejectsAnotherTeam`.
27. `RoleScopeTests.Create_SharedRoleIsUsableInEveryTeam` — a shared role can own agents and tasks
   in two teams without duplication.
28. `RoleScopeTests.Create_TeamRoleIsUsableOnlyInItsTeam` — agents/tasks in another team are
   rejected with `RoleTeamMismatch`; the role's `TeamId` is persisted.
29. `RoleScopeTests.Update_ValidatesNameAgentNameModelPromptAndPermissions` — table-driven over every
   cap and every malformed permissions shape; each failure writes nothing.
30. `RoleScopeTests.Update_RefusesScopeChangeAndReviewerRenameThatBreaksResolution` — supplying a
   different `TeamId` (shared → team, team → shared, team A → team B) returns
   `RoleScopeImmutable` and writes nothing; a reviewer rename that stops resolving returns
   `RoleInUseAsReviewer`; neither failure changes the stored row.
31. `RoleScopeTests.Delete_RefusesAgentsRunsAndOpenTasksAndNullsTerminalTaskRole` — all three
   blockers plus the allowed terminal-history path.
32. `ReviewerResolutionTests.Resolve_PrefersTheTaskTeamsRoleThenTheSharedRole` — team `Reviewer`
   wins in its team; another team uses the shared `Reviewer`; no role yields
   `ReviewerRoleMissing`.
33. `ReviewerResolutionTests.Resolve_FallsBackToSupervisorNameOnlyForTheSameTeamThenShared` — a
   team-only project reviewer name still reviews other teams through the shared supervisor name;
   without it the other team gets a typed error. Saving the project reviewer accepts a name that
   exists only in the project's active team, rejects a name only in another project or an
   archived team, and stores the typed name.
34. `ReviewerResolutionTests.Resolve_RejectsAnotherTeamsReviewerUnsafePermissionsAndInvalidModel` —
   `ReviewerRoleUnsafe`, `ReviewerRoleInvalid`, `ReviewerModelInvalid`; no approval row.
35. `TeamClaimTests.TryClaim_OnlyTakesATaskWithAnAgentInTheSameTeamAndCompatibleRole` — a shared
   role staffed in two teams; each claim takes only its team's agent; an archived team is
   excluded; a task with a team role in another team is never claimed.
36. `TeamClaimTests.CountReadyAndNextReadyAt_UseTheSameTeamPredicate` — an archived-team task and a
   team-role mismatch are not counted and do not create a wait.
37. `TeamClaimTests.UnstaffedReady_ReportsRoleAndTeam` — the loop detail names the missing role
   and team and does not stop as an empty queue.
38. `TeamCapacityTests.ProjectRoleCapacity_ReportsPerTeamRoleBusyAvailable` — a shared role appears
   once per team; hiring in one team does not change another team's count.
39. `TemporaryBoostTests.Planner_CountsOnlyTheBoostTeamsRosterAndStampsTeamId` — preview and start
   agree; a task-set snapshot from another team is refused.
40. `WorkScopeTests.SameScopeStillSerializesAcrossTeamsAndDifferentScopesDoNot` — the project-wide
   key semantics are unchanged after the migration.
41. `MetricsTests.TeamFilter_NarrowsTasksRunsAndCapacityWaitAndLabelsTeamRoles` — team filter,
   role filter and combined filter; two same-named team roles are separate rows; the hire link
   carries the team id.
42. `OrchestratorTeamTests.Plan_LoadsOnlyTheGoalTeamsStaffedRolesAndChildrenInheritTheTeam` — the
   assignable list is the goal team's staffed roles; a team and shared role with the same name are
   deduplicated with the team role winning; a role staffed only in another team is absent and the
   plan fails with `DelegationPlanInvalid` (not `UnknownRole`); every child and the reassigned goal
   keep the goal team.
43. `BoardTeamPanelTests.RendersTeamsInOrderWithCountsBadgesAndEmptyAgents` — default first, active
   by name, archived last; counts, badges, `data-team-id`, `data-archived`.
44. `BoardTeamPanelTests.CollapsePersistsInLocalStorageAndDoesNotChangeTheSnapshot` — toggle,
    `aria-expanded`, `aria-controls="project-panel-team-members-{teamId}"` matching the controlled
   `project-panel-team-members` list, `aria-labelledby` matching
   `project-panel-team-title-{teamId}`, both ids unique across two groups in the same render,
   localStorage read-back, no service call.
45. `BoardTeamPanelTests.SingleAgentRoleStillRendersTheOriginalPlainRow` — one-agent role and
   one-agent team keep the plain row with the role label; two agents group under the team and a
   role heading whose `id` is `project-panel-role-heading-{teamId}-{index}` and whose
   `aria-labelledby` resolves to it; the same role index in two teams produces two distinct ids.
46. `OfficeTeamGroupingTests.RosterGroupsByTeamWithCountsAndKeepsEveryDesk` — the roster uses the
   snapshot team order and the `office-team-title-{teamId}` / `office-team-toggle`
   `aria-controls`/`aria-labelledby` ids are unique per group; collapse hides list rows only; the
   canvas payload still contains every desk in `DeskIndex` order with no team band; every `desks[]`
   and `agents[]` entry carries `teamId`, `teamName`, `teamColor` and `teamIcon` from the snapshot;
   each `office-desk` item contains an `office-desk-team` span with
   `data-team-id`/`data-team-color`/`data-team-icon` and the team name as text, and no
   `office-desk-team` exists outside an `office-desk` item; `office-team-count` and the empty
   state.
47. `TaskIntakeTeamTests.GoalGetsTheSelectedTeamAndItsTeamOrchestrator` — the composer sends the
   selected team; the persisted goal has that `TeamId` and the team's Orchestrator role id (team
   role preferred over shared); the goal title, description, attachments and budget are unchanged;
   the goal row shows `task-team` with the team name; no role picker is present.
48. `TaskIntakeTeamTests.TaskTeamIsImmutableAcrossRetryPriorityAndDelegation` — priority edits,
   retry, cancel and orchestration never change `TaskItems.TeamId`; the goal's children keep it.
49. `SettingsTeamsUiTests.CreateEditArchiveRestoreDeleteRoundTrip` — dialog fields, busy state,
   typed error `data-reason`, re-read ordering and the exact success copy.
50. `SettingsTeamsUiTests.NonAdminSeesReadOnlyAndAdminOnlyNote` — controls disabled, no write
   attempt, server refusal if forged.
51. `RoleEditorUiTests.TeamRoleAndSharedRoleScopesRenderDistinctly` — scope text, delete blocked
   note, agent count and the role row after a save.
52. `RoleAssistantTests.Generate_ReturnsAValidatedDraftAndWritesNothing` — fake OpenCode server;
   the session uses the configured `atrium-role-assistant` agent and the resolved shared role's
   model, never `role.AgentName`; the draft preview fields; the database role, team and audit
   counts are unchanged.
53. `RoleAssistantTests.Generate_RejectsInvalidOutputOversizeAndTrailingProse` — each typed code;
   no draft shown; no row written.
54. `RoleAssistantTests.Generate_TimesOutInterruptsOnceAndReportsAssistantTimeout` — the interrupt
   is attempted exactly once, cleanup still removes the scratch.
55. `RoleAssistantTests.Generate_DiscardsWhenTheAssistantChangedTheScratchOrTheCheckout` — a file
   in the scratch directory, a changed `HeadSha` or a dirty checkout each yields
   `AssistantWroteFiles`; the scratch is removed and the draft is not shown.
56. `RoleAssistantTests.Generate_RedactsSecretsAndBoundsBriefAndContext` — the fake server sees no
   bearer token/key assignment and no more than the brief, context and prompt caps; no
   `Role.SystemPrompt` appears in the prompt.
57. `RoleAssistantTests.Generate_UsesTheSharedSafeRoleOnlyAndRejectsTeamRoleOrUnsafeConfiguration` —
   a team role with the configured name is ignored; `AssistantRoleMissing`, `AssistantRoleUnsafe`
   (permissions or an agent name that collides with a role) and `AssistantModelInvalid`.
58. `RoleAssistantTests.Apply_IsNotASaveAndTeamArchiveBeforeSaveWritesNothing` — apply fills the
   editor; save after archive fails `TeamArchived`; role count unchanged.
59. `LocalizationCatalogTests.TeamCatalog_HasEnglishAndCzechForEveryTeamString` — every member in §10 in
   both catalogs, placeholder parity, no untranslated fallback.
60. `ProjectLifecycleTeamsTests.DeleteProject_RemovesTeamRolesAndTeamsButKeepsSharedRoles` — the
    explicit delete order works and shared roles survive.
61. `TeamDocsContractTests.TeamsDoc_IsLinkedFromReadmeSpecAndArchitecture` — `README.md`,
    `docs/SPEC.md` and `docs/ARCHITECTURE.md` link this document, and the document keeps the
    required sections and test IDs.
62. `TeamSettingsServiceTests.Archive_RefusesWhileABoostIsActiveAndSucceedsAfterTheBoostStops` —
    `TeamBoostActive`, no write; after stop the same call archives and the list re-read shows
    `ArchivedAt`.
63. `TaskIntakeTeamTests.IntakeComposerHasNoRolePickerAndDisablesTeamsWithoutOrchestrator` — the
    modal renders `new-task-team` and no `new-task-role`, and the initial load renders
    `new-task-teams-loading` with the `Team.Loading` copy; a team without a staffed Orchestrator has
    `data-orchestrator="false"` and is disabled; Send is disabled when no team is selectable; the
    server returns `TeamGone`, `TeamArchived` and `NoOrchestratorTeam` with
    `new-task-error[data-reason]` and creates no row.
64. `RoleAssistantTests.Generate_PreparesInspectsAndRemovesScratchOnTheOwningWorker` — with a fake
    worker bridge the server sends `files.prepareRoleAssistant`, `files.inspectRoleAssistant` and
    `files.removeRoleAssistant` to `project.DefaultWorkerId`; it never calls a server filesystem or
    git API for the worker-local path; cleanup runs on success, timeout and failure; `.atrium`
    self-ignore is added when absent.
65. `RoleAssistantTests.Generate_MapsBusyUnreachableCancelledAndDisabledToDistinctCodes` — the
    per-instance slot produces `AssistantBusy` without a session; an offline worker produces
    `AssistantUnreachable`; a cancel produces `AssistantCancelled`; `Enabled=false` produces
    `AssistantDisabled`; each writes nothing and cleans up.
66. `WorkerRuntimeLivenessTests.RoleAssistantCommand_GetsItsOwnLaneAndKeepsItsFlag` — the
    create-session and every later command carry `roleAssistant: true` and are accepted by the
    dedicated lane while the run, reviewer and chat lanes are occupied; an older worker that ignores
    the flag still executes on the default lane (documented fallback).
67. `RoleScopeTests.RoleName_KeepsTheExisting120CharacterCap` — 120 characters are accepted, 121
    are refused with `RoleNameTooLong`, and the database column stays
    `character varying(120)`; no existing 61–120-character name is shortened by the migration.
68. `RoleAssistantTests.Generate_PromptNeutralisesTheConfiguredAgent` — the prompt contains the
    dedicated agent's task header, never the resolved role's `SystemPrompt`, and the configured
    `AgentName` is never a role agent; setting it to `reviewer` yields `AssistantRoleUnsafe` before
    a session.
69. `TaskCreateTeamTests.Create_StampsTheResolvedTeamAndRequiresAnAgentInThatTeam` — a shared role
    with an explicit team and with `TeamId = null` (default team); a team role locks its own team
    and a different team is `RoleTeamMismatch`; an agent in another team does not satisfy
    `RoleMissingAgent`; `TeamGone` and `TeamArchived` write nothing; the persisted row has the
    expected `TeamId`, `RoleId` and `Ready` status.
70. `AutonomyTeamTests.Session_GoalGetsTheDefaultTeamAndItsOwnOrchestrator` — the proposal goal has
    `TeamId = default team` and the default team's Orchestrator role id (team role preferred over
    shared); an Orchestrator staffed only in another team yields the existing `OrchestratorMissing`
    stop with no proposal or goal row.
71. `AtriumSeederTests.SeedAsync_WithDemoData_AssignsEveryDemoTaskTheDefaultTeam` — all ten demo
    `TaskItem` rows have the seeded project's default `TeamId`; the `IncludeDemoData = false` path
    creates no task rows; a re-run leaves them unchanged.
72. `ProjectSettingsAgentEditorTests.Update_UsesTheSharedPlacementRules` — editing can assign a
    shared role to any active team; a team role from another team returns `AgentTeamMismatch` and
    changes nothing; a valid team change writes `TeamId` and keeps desk, role, model and run
    history; a busy or temporary agent cannot change team; the role options are the shared library
    plus the selected team's roles only.
73. `AgentEditorUiTests.TeamFieldFiltersRolesLocksATeamRoleAndShowsTypedErrors` — rendered
    `agent-editor-team`/`agent-editor-role` options, the locked select for a team role, changing
    the team clearing the role with `ValidationRoleRequired`, the
    `Team.MoveAgentBusy`/`Team.MoveAgentTemporary` disabled states, `agent-editor-error` with
    `data-reason`, and the persisted row after a successful save.
74. `DashboardTeamProjectionTests.Snapshot_CarriesEveryTeamWithCountsOrderAndZeroAgentTeams` — the
    `Teams` collection includes a zero-agent team and an archived team in default/active/archived
    order; `AgentCount`, `BusyAgentCount`, `RoleCount` and `TaskCount` match persisted rows; a
    shared role staffed in two teams is counted once per team; agents/tasks in another project are
    excluded.
75. `DashboardTeamProjectionTests.MissingTeamIsATypedReadFailureAndNeverADefaultTeam` — an agent
    or task whose `TeamId` has no `Teams` row yields `TeamInvariantBroken`; the service does not
    substitute the default team, and a null `Teams` collection renders the board read failure with
    `project-panel-team-empty` instead of an empty group.
76. `TeamSettingsServiceTests.RetainedTemporaryAgentIsShownOnTheCardAndBlocksDelete` — an inactive
    retained temporary agent gives `AgentCount = 0`, `RetainedAgentCount = 1`; the settings card
    renders `team-retained-agent-count`, the board renders `0 / 0`, and delete returns `TeamInUse`
    with `BlockingRetainedAgentCount = 1`; the retained agent's own team is unchanged.
77. `TeamsMigrationTests.Down_ClearsTeamScopeAfterDroppingTheSharedNameIndex` — with a team role
    and a shared role sharing a name, `Down` drops `ux_roles_shared_name`/`ux_roles_team_name`
    before clearing `TeamId`, so the clear does not violate the shared index; recreating
    `IX_Roles_Name` then fails with the documented duplicate message and the whole `Down` rolls
    back. With unique names, `Down` recreates `IX_Roles_Name` and loses only team scope.
78. `RoleAssistantTests.AgentDefinition_IsCommittedNeutralReadOnlyAndInstalledSystemWide` — the
    repository contains `deploy/opencode/agents/atrium-role-assistant.md` and a project checkout
    does not need a `.opencode/agents/atrium-role-assistant.md`; the deployment installs the file
    at `/etc/opencode/agents/atrium-role-assistant.md` (compose bind mount or image copy) and at
    `%ProgramData%\opencode\agents\atrium-role-assistant.md` on Windows, and a runtime with no
    installed copy produces `AssistantRoleMissing` instead of falling back to a project file; the
    frontmatter declares `name: atrium-role-assistant`, `mode: primary` and `deny` rules for
    `edit`, `shell` and `subagent`, and it is not `hidden`; the body contains no project, review,
    coding or approval instruction; the configured `Atrium:RoleAssistant:AgentName` equals
    `atrium-role-assistant`; no `opencode.jsonc` entry in the repository re-declares, shadows or
    disables that id.

## 14. Implementation map (for the later tasks)

| Area | Status | Primary files |
|---|---|---|
| `Team` entity, `TeamId` fields, constraints and indexes | Specified | `Core/Domain/Entities.cs` (or `Team.cs`), `Infrastructure/Data/AtriumDbContext.cs`, migration `AddProjectTeams` |
| Default-team creation and backfill | Specified | `AddProjectTeams`, `AtriumSeeder`, project creation, `ProjectLifecycleService` delete order |
| Team service and validation | Specified | new `Web/Services/TeamSettingsService.cs`, `ProjectSettingsService` extensions, `ProjectSettingsModels` |
| Role scope and validation | Specified | `ProjectSettingsService` role methods, `Core/Domain/Entities.cs` |
| Reviewer resolution | Specified | `Supervisor/ReviewGate.cs` role lookup |
| Claim, count, wait predicate | Specified | `Infrastructure/Data/Queue/DapperTaskQueue.cs` |
| Capacity, metrics and boosts | Specified | `ProjectRoleCapacity`, `MetricsService`, `TemporaryBoostPlanner` and its stores |
| Settings UI | Specified | `Components/Pages/ProjectSettings.razor`, new team dialog/components, agent editor team/role fields |
| Board and office grouping | Specified | `Components/Dashboard/ProjectPanel.razor`, `Components/Office/PixelOfficeView.razor`, `Components/Office/OfficeFloor.cs`, and the canvas source `web/src/office-pixel.ts` (rebuild the committed bundle `src/AgentAtrium.Web/wwwroot/js/office-pixel.js` with `npm run build:js --prefix web`; never edit the generated bundle) |
| Dashboard team read model | Specified | `Web/Models/DashboardSnapshot.cs` (`TeamCard`, `AgentCard`/`TaskCard` team fields), `Web/Services/DashboardService.cs` |
| Task creation paths | Specified | `Web/Services/TaskService.cs`, `Web/Services/TaskIntakeService.cs`, `Supervisor/AutonomySessionRunner.cs`, `Supervisor/RunLifecycle.cs`, `Infrastructure/Data/AtriumSeeder.cs` |
| Task intake and orchestration | Specified | `Web/Services/TaskIntakeService.cs`, `Web/Components/Pages/Home.razor`, `Supervisor/RunExecutor.cs`, `Supervisor/RunLifecycle.cs`, `Core/Delegation/TaskDelegation.cs` |
| AI role assistant | Specified | new `Web/Services/RoleAssistantService.cs`, `Web/Services/WorkerOpenCodeRouter.cs`, `Core/OpenCode/IOpenCodeRunApi.cs`, `Core/Workers/WorkerProtocol.cs`, `Worker.Core/WorkerGitExecutor.cs`, `Worker.Core/WorkerCommandExecutor.cs`, a fake-server test harness |
| AI role assistant agent definition and install | Specified | new `deploy/opencode/agents/atrium-role-assistant.md` (committed source; `mode: primary`; `edit`/`shell`/`subagent`/`webfetch`/`websearch` deny). Deployment installs it as an OpenCode system agent at `/etc/opencode/agents/atrium-role-assistant.md` (preview compose bind mount or image copy, host provisioning) and at `%ProgramData%\opencode\agents\atrium-role-assistant.md` on Windows; a runtime without it fails `AssistantRoleMissing`, not a project-local fallback |
| Localization | Specified | `Web/Localization/AtriumText.cs`, `EnglishText.cs`, `CzechText.cs`; `docs/LOCALIZATION.md` §10.1/§11.1 already records this catalog |
| Tests | Specified | `tests/AgentAtrium.Tests/**`, then `docs/TESTING.md` rows |

Do not implement this document in the documentation task. The implementation task must follow the
field names, codes, caps, copy and test IDs exactly; a deviation updates this document first.
