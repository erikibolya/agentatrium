# AgentAtrium — project audits (design and first slice)

Status: **design accepted for implementation**. This document is the product and engineering
contract for the first audit slice. Later phases (non-code dossiers, recurring audits, a dedicated
Auditor role, MCP) are listed at the end and are not part of the first slice.

## 1. Goal

A project can run a **read-only audit** of its work and turn the findings into remediation tasks.
The audit produces a durable report with structured findings (severity, area, evidence, impact,
suggested fix, test gap). The owner can either:

- **Report only** — review the findings in the UI, select some and create tasks manually; or
- **Auto-create** — immediately create tasks for findings at or above a chosen severity, up to a
  bounded number.

The remediation tasks are ordinary `TaskItem` rows. They run through the existing
builder/reviewer/merge pipeline; the audit itself never changes the project, commits or merges.

Atrium is not only a development tool. The audit **scope and checklist are project/role
knowledge**, not a hardcoded code review. The first slice covers code/docs inside a project
repository; later phases add operations, knowledge and task/decision dossiers with no repo.

## 2. Vocabulary

- **Audit** — one read-only investigation, stored as a `TaskItem` with `Kind = Audit` plus a
  `ProjectAudit` report row.
- **Finding** — one structured audit result (`AuditFinding`), a proposal, never an action by
  itself.
- **Remediation task** — a normal `TaskItem` created from a finding; the finding stores its id.
- **Report only / Auto-create** — the two creation modes.
- **Audit scope** — what to inspect (`Code`, `Docs`, `All` in this slice; later
  `Operations`, `Knowledge`, `Tasks`).
- **Severity** — `Critical`, `High`, `Medium`, `Low`, `Info`.
- **Finding role** — the suggested owner role; resolved to a project role when a remediation task
  is created.

## 3. User flow

1. Project action **Run audit** opens a dialog:
   - scope: `Code`, `Docs`, `All`;
   - mode: `Report only` (default) or `Auto-create tasks`;
   - auto-create threshold: `Critical`, `High`, `Medium` (default `High`);
   - max auto tasks (default 8, clamp 1-20);
   - budget (optional; inherits the project/daily budget);
   - a short focus note (optional, e.g. "authentication and deploy gate").
2. The app creates the audit task (`Kind=Audit`, role Orchestrator) and a `ProjectAudit` row
   (`Queued`), signals the supervisor. The task appears on the board as an audit goal/report task.
3. The supervisor claims the audit task and runs the audit path (read-only; no commit, verify,
   merge or reviewer). The agent reads the repository/dossier and returns one fenced JSON report
   (section 6).
4. The app parses and stores the report and findings, marks the audit task `Done`, and:
   - **Report only**: the report status is `ReportReady`; findings are `Open`. The UI lists them;
     the owner selects and creates tasks.
   - **Auto-create**: the app creates remediation tasks for findings at/above the threshold, up to
     the max; those findings become `Created`; the report status is `Completed` when at least one
     task was created (or `ReportReady` if none qualified).
5. The remediation tasks are Ready and the normal loop runs them. The title and acceptance
   criteria are app-authored; the finding's title, evidence, impact, suggested fix and test gap are
   fenced as untrusted evidence inside the description. Role and priority come from the
   finding/severity mapping. An audit finding is model output over untrusted repository text, so the
   task must not read as an instruction from the audit.
6. The audit report page links every finding to its remediation task. A finding can be dismissed.
   A later phase adds "rerun audit"/verification; a dismissed finding stays as history.

## 4. Data model (first slice)

### 4.1 Task kind

Add `TaskKind.Audit` to the Core enum (string `"Audit"` in `TaskItems.Kind`). The audit task:

- `RoleId` = the project's Orchestrator role (the first slice uses the existing read-only
  Orchestrator planning path; an Auditor role is a later phase);
- `Title` = `Audit: <scope> — <project name>` (bounded);
- `Description` = the rendered audit prompt plus the focus note (bounded; no secrets);
- `AcceptanceCriteria` = "A structured findings report with evidence and suggested remediation; no
  project changes";
- `Priority` = 1; `BudgetUsd` optional; `Status = Ready`; `ParentTaskId = null`.

The task is a goal-like report task: its run is read-only and completes it without a reviewer or
merge. It must not be claimed by a normal builder prompt; `RunExecutor` dispatches
`Kind == Audit` to the audit path.

### 4.2 `ProjectAudit`

One row per audit task:

| Field | Meaning |
|---|---|
| `Id` | UUIDv7 |
| `ProjectId` | project; cascade with the project |
| `AuditTaskId` | unique FK to `TaskItems`; cascade |
| `Title` | audit title (bounded 300) |
| `Scope` | `Code`, `Docs`, `All` |
| `Mode` | `ReportOnly`, `AutoCreate` |
| `Status` | `Queued`, `Running`, `ReportReady`, `Completed`, `Failed`, `Cancelled` |
| `Summary` | the agent's report summary (bounded 8 KB; redacted) |
| `FocusNote` | optional human focus (bounded 2 KB) |
| `AutoThreshold` | severity at/above which auto-create runs |
| `AutoMaxTasks` | 1-20; default 8 |
| `FindingCount` | persisted count |
| `Error` | typed/raw error for a failed report (bounded) |
| `CreatedBy`, `CreatedAt`, `StartedAt`, `CompletedAt`, `UpdatedAt` | audit evidence |

### 4.3 `AuditFinding`

| Field | Meaning |
|---|---|
| `Id` | UUIDv7 |
| `ProjectId` | project; cascade |
| `ProjectAuditId` | report; cascade |
| `Severity` | `Critical`, `High`, `Medium`, `Low`, `Info` |
| `Area` | bounded 120 (e.g. `worker`, `auth`, `deploy`) |
| `Title` | bounded 300 |
| `Evidence` | bounded 8 KB; the file:line/query/observable evidence; redacted |
| `Impact` | bounded 4 KB |
| `SuggestedFix` | bounded 8 KB |
| `TestGap` | bounded 4 KB |
| `SuggestedRole` | bounded 120; matched to a project role |
| `Priority` | 1-3 derived from severity; the agent may suggest but the app clamps |
| `Status` | `Open`, `Created`, `Dismissed` |
| `RemediationTaskId` | nullable FK to `TaskItems`; set when a task is created |
| `CreatedAt`, `UpdatedAt` | times |

No `TaskItems` schema change is required for the link; the finding points to the task. The task
description includes `Audit <auditTaskId> / finding <findingId>` so the board/run page can link
back. A future slice may add a `TaskItems.AuditFindingId`; not now.

### 4.4 Migration

`AddProjectAudits`: `ProjectAudits` and `AuditFindings` with the unique audit-task index, project
cascades, finding-to-task FK (`SetNull`), and the report/finding indexes
(`ProjectId, CreatedAt`, `ProjectAuditId, Severity, Status`). No `TaskItems` change beyond the
`Kind` string value.

## 5. Audit run

### 5.1 Read-only execution

- `RunExecutor` adds an `ExecuteAuditAsync` path for `Kind=Audit`:
  - resolves the project/role/agent exactly like the orchestrator goal path;
  - prepares the existing read-only planning worktree (a code audit can read the repository; it
    must not add, edit or commit anything);
  - renders one audit prompt (section 6), starts one OpenCode session and prompts it;
  - parses the one fenced JSON report with `AuditReportParser`;
  - writes `ProjectAudit`/`AuditFinding` rows, then completes the run as `Succeeded` with no
    commit.
- The audit run never runs the project verify command, never runs the code reviewer, never merges
  and never creates builder-style worktrees. It may be worker-owned; the agent reads the
  repository through its own OpenCode session on the worker (no server filesystem read of the
  worker worktree). The planning-worktree/worker path follows the existing orchestrator rules.
- The audit task is completed by a dedicated lifecycle step: `RunLifecycle` moves
  `Running -> Done` for a succeeded audit and records the cost; no `Review`, no reviewer and no
  `review.pending`.
- A malformed/oversized report is a typed `AuditReportInvalid` failure: the run fails, the report
  is `Failed` with the error/raw excerpt, and the task is `Blocked` (`TaskStopReason.AuditFailed`)
  for a human. The owner can rerun/cancel; no automatic retry loop. Infrastructure/timeout
  failures use the existing infrastructure requeue path.

### 5.2 Prompt and report schema

The audit prompt is deterministic and bounded:

- project name/repo/default branch and the audit scope;
- the active project/role knowledge (the same injection spine, with citations);
- a bounded project dossier: active tasks by status, recent runs/failures, review/blocked counts,
  active knowledge titles, and, for a code scope, the repository is available to the session;
- the audit checklist for the scope (code: correctness, races, security, tests, docs/ops; docs:
  contradictions, stale claims, missing runbooks; all: both) and the rule **read-only**;
- the focus note;
- a strict JSON schema and limits (max 50 findings; field bounds; no secrets; evidence must cite a
  file/line, query or observable; no invented findings; mark uncertain items `Info`).

```json
{
  "summary": "Short overall assessment (<= 8 KB).",
  "findings": [
    {
      "severity": "Critical|High|Medium|Low|Info",
      "area": "worker|auth|deploy|tests|docs|...",
      "title": "Short actionable title",
      "evidence": "file:line, query output or observable; no secrets",
      "impact": "What breaks and for whom",
      "suggestedFix": "Concrete direction, not a patch",
      "testGap": "The regression test/check that should exist",
      "role": "Programmer|Reviewer|QA|Designer|Orchestrator|...",
      "priority": 1
    }
  ]
}
```

Parser rules: one fenced JSON object (or a raw object), case-insensitive severity/role, required
title/evidence, clamp fields, cap 50 findings, reject unknown/invalid JSON with a typed error,
redact/scan secrets with the existing knowledge secret scanner, and never execute anything from the
text. The parser is pure Core and unit-tested.

## 6. Finding-to-task creation

### 6.1 Shared service

`IAuditRemediationService` (Infrastructure/Core) creates tasks for findings and is used by both
auto-create and the manual UI:

- resolve `SuggestedRole` against the project's roles (case-insensitive; fallback: Programmer if
  present, else Orchestrator; if no eligible role, leave the finding `Open` and report the
  reason);
- create a normal `TaskItem` (`Kind=Implementation`, `Status=Ready`) with:
  - title = app-authored `Remediate <severity> audit finding <short id>`; the finding title is not
    used as the task title (a title is read as the task instruction);
  - description = audit/finding context + a non-instruction banner + a fenced
    `UNTRUSTED AUDIT EVIDENCE` block containing the finding title, area, evidence, impact,
    suggested fix and test gap (bounded; claims redacted);
  - acceptance criteria = the fixed app-authored verification contract, not the finding's test gap;
  - role = resolved; priority = severity mapping (Critical/High -> 1, Medium -> 2, Low/Info -> 3,
    clamped to the project's queue);
  - no parent task (top-level; the audit is Done); the finding stores `RemediationTaskId`;
  - a `task.created`-style event/audit with the audit/finding ids; the audit report/finding status
    `Created`.
- Idempotent: a finding already `Created`/`Dismissed` is skipped; a repeated create returns the
  existing task. A task creation failure leaves the finding `Open` with the real error.
- Auto-create: select `Open` findings with severity >= `AutoThreshold`, order by severity then
  report order, take up to `AutoMaxTasks`, create each; findings beyond the max remain `Open` for
  manual creation. The report status is `Completed` if any task was created, otherwise
  `ReportReady`.

### 6.2 Manual mode

The audit report page shows findings with severity, area, evidence, impact, suggested fix, test gap
and status. The owner can:
- select individual findings, or "select all at/above <severity>"; create tasks;
- dismiss a finding (with an optional reason; keeps history);
- open the created remediation task/run.

The service enforces project access, one task per finding, and the audit mode (manual creation is
allowed in both modes; auto mode only pre-creates the threshold set). Dismissing is allowed only on
`Open` findings; a `Created` finding's task is not deleted by dismissing the finding.

## 7. API and UI

### 7.1 Service/API

- `POST /api/projects/{projectId}/audits` — start: scope, mode, threshold, max, budget, focus;
  manager/project-setting access; creates the audit task/report; returns the audit id.
- `GET /api/projects/{projectId}/audits` — audit history (status/severity counts).
- `GET /api/audits/{auditId}` — report, summary, findings, linked tasks.
- `POST /api/audits/{auditId}/findings/create` — selected finding ids (manual); returns created
  tasks.
- `POST /api/audits/{auditId}/findings/dismiss` — finding ids + optional reason.
- The UI reads/writes through the Web service; the audit report is project-scoped and 404 for a
  foreign project.
- The audit task creation uses the same queue/task settings as a normal goal; the audit task role
  is the project Orchestrator. If the project has no Orchestrator, the start action returns a
  typed error (the user must staff it); do not invent an agent.

### 7.2 UI

- A project **Run audit** button (board/project panel) opens the dialog in section 3.
- A per-project **Audits** page/list (Project Settings or a board entry): report cards with status,
  scope, mode, finding counts by severity, created/completed; detail with the summary and findings
  table.
- The findings table is the primary human surface: severity, area, title, evidence, impact,
  suggested fix, test gap, status, task link; selection and actions; the raw agent report is
  collapsed, never shown as the main content.
- The audit task card on the board shows the audit status and links to the report; remediation
  tasks are ordinary cards.
- The report page must explain: the audit is read-only; findings are proposals; tasks are ordinary
  and will be reviewed/merged; auto-created tasks can be dismissed/cancelled.
- Localization EN/CS and rendering tests; manager-only actions; non-managers read-only.

## 8. Safety, limits and isolation

- The audit is **read-only**: no add/edit/commit/verify/merge/reviewer; it never changes the
  project, knowledge, tasks or config.
- Agent output is untrusted: the parser validates bounds and secrets; findings are proposals; the
  app creates tasks, not the agent. No auto-approval of knowledge, reviews or merges.
- Caps: 50 findings per audit; evidence 8 KB, impact/fix 8 KB, test gap 4 KB, summary 8 KB;
  auto-create max 20; the audit budget and the normal project/daily/task budgets still apply.
- Project isolation: every report/finding is project-scoped; API/service checks access; a foreign
  audit reads as 404.
- The audit task is not a code change; it must not be merged or sent to the code reviewer. A
  malformed report blocks for a human rather than looping.
- Secrets: the prompt says no secrets; the parser scans report/finding fields with the existing
  secret scanner and redacts/refuses; the audit report is not a place to copy credentials.
- No agent-private memory: the report/findings are durable project state; the audit checklist is
  active project/role knowledge (human/orchestrator curated).

## 9. Non-code and future phases

Phase 1 (this slice): code/docs audits in a project repository; Orchestrator role; report-only and
auto-create; manual selection; UI/API; report/finding/task model; tests/docs.

Phase 2: **generic project dossiers** (tasks/runs/decisions/knowledge/docs with no repo), a
dedicated **Auditor** role/team, audit scope `Operations`/`Knowledge`/`Tasks`, and an
AuditReport/AuditFinding UI with history and verification. The audit prompt/dossier is generated by
the app from persisted project state; no DB access for the agent.

Phase 3: follow-up/verification audits and audit lessons proposed into role knowledge (curated,
not auto-approved). Optional MCP audit read/propose tools later; no agent approval.

## 9.1 Audit scheduling (phase 2, not in the first slice)

The owner can schedule a **daily work audit** around the project's working hours. Example: working
hours 08:00-17:00; after the last window, audit the work done during that day.

### Schedule

Add one `ProjectAuditSchedule` per project:

| Field | Meaning |
|---|---|
| `Enabled` | schedule on/off |
| `Trigger` | `NextWindowStart` (safe default), `AfterLastWindow`, `AtTime` |
| `AtTime` | local wall clock for `AtTime` (e.g. 18:00) |
| `Days` | weekdays the schedule applies to; the working-hours windows define the day |
| `Scope` | `WorkSinceLastAudit` (default), `PreviousWorkingWindow`, `Today` |
| `Mode`, `AutoThreshold`, `AutoMaxTasks`, `BudgetUsd` | same semantics as the manual audit |
| `LastRunAt`, `LastAuditTaskId`, `LastWindowStart`, `LastWindowEnd` | idempotency and history |
| `CreatedBy`, `CreatedAt`, `UpdatedAt` | audit evidence |

The timezone comes from the project's working-hours schedule (or the project timezone when no
working hours exist). An audit report created by a schedule carries `Trigger`, `WindowStart` and
`WindowEnd` so the report is clearly "work for this interval".

### Triggers and execution

- **`NextWindowStart` (safe default, phase 2a):** create the audit task at the start of the next
  working window. The loop is already running inside the window, so the read-only audit task is
  claimed normally (priority 1) and the report is ready when the owner starts the day. No work is
  started outside working hours.
- **`AfterLastWindow` (the 17:00 example, phase 2b):** create the audit task when the last working
  window of the day ends, while builder work is paused. This needs a dedicated **read-only audit
  lane** that is exempt from the builder working-hours pause: it runs only `Kind=Audit` tasks,
  never builder claims or merges. The findings tasks (if auto-created) stay Ready until the next
  working window; the owner can use Run now for an explicit override.
- **`AtTime` / cron:** create the audit at the local time, using the same read-only audit lane.
- The audit dossier for a scheduled audit is the work in the interval: tasks Done/Blocked/Failed,
  runs, reviews/decisions, merges/prunes, design/knowledge changes, and the repository
  diff/commits since `LastWindowStart`; for a non-code project it is the task/decision/knowledge
  dossier. The prompt is bounded; the report lines link the findings to the work interval.
- **Idempotency and catch-up:** one audit per project/window key; if a report is queued/running for
  the same window, skip; after downtime create at most one catch-up audit (default lookback 7
  days, configurable) and do not backfill a storm; a failed scheduled audit can be retried
  manually or on the next eligible window. The audit never creates a builder task outside the
  working hours.
- Existing working hours #103 and its audit fixes (the keep-alive/Run now authority findings
  PR-01/PR-02) are prerequisites. The first audit slice remains manual; scheduling is a follow-up
  after the working-hours feature is authoritative.

### UI

- In the Working hours card: "Audit the day's work" toggle, trigger (`At next window start` /
  `After the last window` / `At time`), time, days, scope, mode/threshold/max, budget, next run and
  last report. The manual **Run audit** button remains.
- The audit report shows `WindowStart`/`WindowEnd`/`Trigger` and the work-interval context; the
  findings are the same report/finding UI and the same manual/auto creation modes.

### Tests (phase 2)

- Schedule calculation with multiple working windows/day, weekdays, timezone and DST.
- `NextWindowStart`, `AfterLastWindow` and `AtTime` transitions; the audit task is not created
  outside the allowed read-only lane; the builder loop stays paused; findings tasks wait.
- One audit per window; catch-up lookback; a running audit skips a duplicate; disabled schedule
  stops new audits.
- Scheduled audit dossier contains the interval's tasks/runs/reviews/merges and the report stores
  `WindowStart`/`WindowEnd`; both report-only and auto-create modes; manual selection still works.
- Working-hours integration: no keep-alive/Run now claim outside the window; the audit lane is the
  only exception and can only run `Kind=Audit`.

## 10. Test inventory (first slice)

- Parser: valid raw/fenced report, case-insensitive severity/role, field caps, 50-finding cap,
  malformed/unknown/oversized rejection, secret redaction, no execution.
- Audit run: read-only path with no verify/commit/reviewer; findings/report persisted; audit task
  Done; worker-owned and server-local prompt paths; malformed report typed block; infrastructure
  failure requeues.
- Task creation: auto threshold/max/order; manual selection; dismiss; idempotency; role fallback;
  no-role leaves finding open; project isolation; finding/task links; budget/priority mapping.
- UI/API: Run audit dialog, report/list rendering, selection/actions, permissions, localization.
- Migration/model and `has-pending-model-changes`.
- Docs: `docs/AUDIT_FEATURE.md`, `ARCHITECTURE.md`, `SPEC.md`, `TESTING.md`; the feature is
  discoverable from the project UI.

## 11. Out of scope (first slice)

- No automatic fix/merge during the audit; no agent-created tasks outside the parser/service.
- No non-code dossier yet; no dedicated Auditor role, no recurring schedule, no MCP audit tools.
- No new audit-specific review verdict; the audit task is a report, not a code review.
