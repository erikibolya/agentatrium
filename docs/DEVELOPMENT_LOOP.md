# AgentAtrium — development loop

This is how AgentAtrium is built: one orchestrator, a small roster of specialist agents, and a deterministic handoff between them. The loop is deliberately boring. The interesting part is the product.

## 1. Roles

| Role | Agent | Writes code | May push | Purpose |
|---|---|---|---|---|
| **Orchestrator** | main session | only integration/docs | yes, feature branches | Intake, task cards, worktrees, assignment, PR/CI, human interface |
| **Scout** | `explore` | no | no | Read-only recon: code map, impact, risks, existing tests |
| **Architect** | `general` | no | no | Technical plan, acceptance criteria, edge cases, test plan |
| **Builder** | `general` | yes | no | Implement and test one task in one worktree |
| **Reviewer** | `general` | no | no | Independent review, run tests, verdict with file:line findings |
| **QA** | `general` | tests only | no | Independent test author/runner, UI/e2e, regression reproduction |
| **Security Auditor** | `general` | no | no | Threat model, secrets, permissions, injection, resource use |
| **Scribe** | `general` | docs only | no | README, changelog, test inventory, runbooks |
| **CI Watcher** | `general` | no | no | Read-only GitHub Actions watch; reports final state and failing log |
| **Human** | you | — | — | Product decisions, main merges, releases, budgets, security exceptions |

The orchestrator does not write feature code. A small integration fix or a docs-only change may be done directly, but the default is to assign it.

## 2. Task sizing

Use the smallest roster that can do the job well.

| Size | Typical scope | Roster |
|---|---|---|
| **S** | one file, ≤50 lines, no schema/UI | Builder + Reviewer |
| **M** | 2–5 files, tests | Scout + Builder + Reviewer |
| **L** | cross-cutting, schema, UI, new subsystem | Scout + Architect + Builder + Reviewer + QA |
| **Critical** | auth, secrets, permissions, deploy, data loss | L + Security Auditor |
| **Docs** | README, spec, runbook | Scribe (or Orchestrator) + Reviewer |

Timeboxes: S 1 hour, M 4 hours, L 1 day. If a task exceeds its box, stop and report instead of grinding.

## 3. Worktrees and branches

- The main checkout `D:\dev\AgentAtrium` stays on `dev` and is used for orchestration.
- Every task gets a worktree: `D:/dev/AgentAtrium-worktrees/<slug>`. Use forward slashes in Git Bash commands; backslash paths get mangled by `git worktree add`.
- Branch names: `feat/<slug>`, `fix/<slug>`, `docs/<slug>`, `test/<slug>`, `chore/<slug>`.
- One worktree per task. Never let two agents edit the same worktree.
- The Builder commits locally. The Orchestrator pushes the branch.
- After merge, remove the worktree and delete the feature branch.

Example:

```bash
git worktree add -b feat/opencode-event-client \
  D:/dev/AgentAtrium-worktrees/opencode-event-client dev
```

## 4. The loop

```
Intake
  -> Scout (optional)
  -> Task card
  -> Builder
  -> Reviewer
       -> REQUEST_CHANGES -> Builder (max 2 rounds) -> Reviewer
       -> APPROVE
  -> QA / Security (when the task size requires it)
  -> Orchestrator: rebase, push, PR to dev
  -> CI Watcher
  -> merge to dev (green + approved)
  -> Retro: docs, test inventory, metrics
  -> main/release (human yes)
```

Rules:

- The Orchestrator writes the task card before any Builder starts.
- A goal can be closed without work when the Orchestrator returns `already_done`, `duplicate` or
  `blocked` with evidence. The goal becomes Done/Cancelled/Blocked and no child task is created.
- The Builder works only in its worktree and never pushes.
- The Reviewer is read-only and runs the tests independently.
- A review round is capped at two. The third failure escalates to the human.
- CI must be green before a merge to `dev`.
- `main` merges and releases always need an explicit human yes.

### Review gate and merge policy (M3)

AgentAtrium's own loop mirrors this process:

- A verified run stays in `Review`; the supervisor starts a read-only reviewer session in the run
  worktree. The reviewer verdict is evidence; the project's **review mode** decides what happens
  next.
- **Reviewer reject or reviewer output error is never a human decision.** The supervisor computes a
  deterministic SHA-256 feedback signature over the verdict, typed error, reviewer
  summary/feedback and the blocker/major findings (sorted; timestamps and ids ignored). A **new**
  signature is progress: the task returns to `Ready` automatically with the reviewer evidence and a
  backoff. The **same** signature beyond `Supervisor:ReviewFeedbackSameSignatureLimit` (default 1)
  is a stall: the task is never requeued blindly. It is split by the project Orchestrator into a
  smaller remediation goal whose existing delegation lifecycle creates `Ready` child tasks, and the
  original task becomes `Blocked` with `TaskStopReason.ReviewFeedbackSplit`; a split that cannot be
  created safely (depth exhausted, no Orchestrator, autonomy session, splitting disabled) blocks
  with `ReviewFeedbackStalled`. Two or more blocker findings on distinct files are split
  immediately. The hard `AgentAttempts` budget is unchanged, the distinct-feedback cap is
  `Supervisor:ReviewFeedbackMaxDistinctAttempts` (default 4), the multiple-blocker trigger is
  `Supervisor:ReviewFeedbackMultipleBlockerLimit` (default 2), and the split depth is bounded by
  `Supervisor:ReviewFeedbackMaxSplitDepth` (default 1) so a stalled goal can never split forever.
  The next builder prompt always carries the most recent rejected review's reviewer findings,
  reviewer feedback and typed error, so a new signature becomes concrete retry guidance. When a
  rejecting reviewer returns structured findings without separate feedback or summary text, the
  task's persisted retry detail also names those findings instead of falling back to a generic
  "without feedback" message. Rejections are never sent to a human while the task has agent budget
  left and the signature is progressing. (The core signature/retry/split coordinator predates this
  task; the regression test for the two-distinct-then-repeated sequence runs on the base commit too,
  while its findings-only guidance case fails on the base code.)
  A reviewer **configuration or run-evidence** failure is different: the reviewer never ran, a
  builder retry cannot repair it, and the task is blocked immediately with
  `TaskStopReason.ReviewerConfigFailed` and the reviewer error code for a human. An unreadable
  stored `review` payload is the same terminal attention state with `MalformedApprovalPayload` in
  the stop detail, so the corrupt row leaves `Review` instead of retrying forever.
- **Reviewer approve** is the only path a human sees:
  - `Human` mode (default): the task stays in `Review` for an explicit human approve/reject.
  - `Autonomous` mode: the supervisor merges the verified commit into the project default branch,
    moves the task to `Done`, prunes the worktree/branch and records an `auto-approved` decision.
    A merge conflict is first integrated automatically: the default branch is merged into the run
    branch, content conflicts are resolved, the project verify command runs and the merge is
    retried up to `Supervisor:IntegrationAttempts` times. These integration attempts are not agent
    attempts. An unresolved conflict first returns the task to `Ready` with the reviewer findings
    and the integration output for one bounded remediation; a repeated failure blocks the task with
    `ReviewMergeFailed`. A verify failure after a successful integration, or a repeated stale-base
    merge failure, is returned to the builder with bounded `Supervisor auto-repair guidance:` while
    `Supervisor:AutoRepairSameFailureLimit` (same failure signature) and
    `Supervisor:AutoRepairMaxAttempts` (per task) allow it; the same branch/worktree is reused. Only
    an exhausted signature/backstop, a spent remediation or a non-repairable failure blocks the task
    with `ReviewMergeFailed`; it never silently waits.
- A human rejects only reviewer-approved work and must give feedback. Approve merges the run branch
  into the project default branch and prunes only after a successful merge. AgentAtrium never
  auto-merges `main`/`master`, and it refuses a dirty or wrong-branch checkout.
- A merge conflict is automatically integrated and retried before it is reported. If every
  integration attempt fails, Human mode returns a typed, aborted, visible failure and the task
  stays in `Review`; Autonomous mode returns the task to `Ready` once with the reviewer findings and
  integration output, then blocks a repeated failure. The worktree and branch are kept. A prune
  failure after a merge is visible and
  retried by a repeated approve; it does not undo the merge.
- A second approve/reject is idempotent; a pending reviewer, stale run or conflicting decision is
  a 409/no-op. A successful prune retry emits `review.pruned` and never re-merges.
- **Visual evidence.** The builder writes screenshots and a small `manifest.json` with titles and
  captions into the ignored `.agentatrium/evidence` folder. The review gate copies them into the
  project's `.atrium/evidence/<run>` store. The run page renders a gallery; images are served by
  `/api/runs/{runId}/evidence/...`. Missing evidence for a visible UI change is reviewer feedback.
- The review and loop HTTP endpoints follow the first-party cookie boundary: anonymous API calls
  return `401` and pages redirect to `/login`. See `docs/AUTH.md`.
- `/settings` is the in-app project configuration surface: project fields, review mode, reviewer
  role, the agent roster, per-agent model overrides, the auto-sync publish policy and the role
  library (shared plus team-scoped, see `docs/TEAMS.md`). No agent name,
  model or reviewer choice should be hardcoded in the UI or deployment; edit it there.
- **Auto-sync publish policy.** Each project persists `PublishPolicy` (`Stable` default, or
  `Rapid`) with Rapid thresholds `PublishBatchMinCommits` (default 5, bounds 1–100) and
  `PublishBatchMaxAgeMinutes` (default 60, bounds 1–1440). Stable keeps the historical per-task
  auto-sync PR whenever local default is ahead and quiet. Rapid batches reviewed local commits into
  one auto-sync PR until the pending count reaches the minimum, the oldest unpublished commit
  reaches the maximum age, the deterministic idle flush fires (no active run/in-flight claim and no
  `Ready` queue), or a human presses **Publish now**. The policy affects only `ProjectSyncService`
  publishing; local review, the reviewer gate, verify, autonomous merge into the local default,
  CI/deploy gates, no-force-push and no-`main`/`master` rules are unchanged. Pending batch state is
  durable in `ProjectSyncStates` and survives restart; see `docs/CHECKOUT_SYNC.md` §6.

### Loop stop gate: infrastructure failures

- The project loop's `RepeatedFailure` gate stops only on a consecutive streak of real
  task-attributable failures that spent an agent attempt. Budget exhaustion and the loop deadline
  remain independent stop gates and are never bypassed.
- Infrastructure-shaped runs are excluded from the consecutive-failure streak and retry on the
  task's separate `Supervisor:MaxInfrastructureFailures` budget: worker/OpenCode offline or
  unavailable, lease expiry/loss, worktree repair failures, verify timeouts and a verify build
  stopped by a locked worktree DLL (`MSB3026`/`MSB3027`, stored as `Infrastructure` by the executor
  and recognized in legacy `VerifyFailed` feedback by the gate). `RunFailureClassifier` is the one
  shared definition for the lifecycle, queue recovery, supervisor stop gate, platform maintenance
  and autonomy session streak; the streak queries all use its single EF-translatable
  `IsTaskAttributableRun` predicate, and the in-memory `IsInfrastructure(reason, feedback)` check
  compiles and evaluates that same expression tree so the reason set and the case-insensitive
  `MSB3026`/`MSB3027` marker match cannot drift.
- An infrastructure-only streak therefore keeps the project loop Running (and an autonomy session
  Running); only the task's own infrastructure budget can block that task. A real agent failure
  streak such as `VerifyFailed` compile/test errors or `OpenCodeFailed` still stops the loop with
  `RepeatedFailure`.

## 5. Task card

Every task starts as a card. Keep it short enough to read in one screen.

```md
# Task <id>: <title>

Status: draft | ready | in-progress | review | blocked | done
Size: S | M | L | critical
Branch: feat/<slug>
Worktree: D:/dev/AgentAtrium-worktrees/<slug>
Owner: Builder

## Goal

One paragraph. What changes for the user or the system?

## Non-goals

- What this task explicitly does not do.

## Acceptance criteria

- [ ] Testable criterion.
- [ ] Testable criterion.

## Test plan

- Unit:
- Integration:
- UI/e2e:

## Files and areas

- Likely touched:
- Must not touch:

## Dependencies

- Other tasks, services or decisions.

## Budget and timebox

- Timebox:
- Max review rounds: 2

## Risks

- Risk and mitigation.
```

A copy lives in `docs/loop/TEMPLATE.md`.

## 6. Handoff reports

The Builder reports in this shape:

```md
Status: done | blocked | needs-info
Branch:
Commit:
Files changed:
Tests run:
Evidence:
Risks:
Open questions:
```

The Reviewer reports in this shape. The machine-readable reviewer returns the JSON below; the
human-facing report keeps the same meaning:

```md
Verdict: APPROVE | REQUEST_CHANGES | BLOCK
Summary:
Findings:
- [blocker|major|minor|nit] path:line — issue — required fix
Tests run:
Residual risk:
```

The reviewer JSON stored on the `Approvals` row (`Kind="review"`, `schema="review/v1"`):

```json
{
  "verdict": "approve | reject",
  "summary": "one short paragraph with the decision and the evidence",
  "findings": [
    { "file": "relative/path", "line": 42, "severity": "blocker | major | minor | nit", "message": "what is wrong and what must change" }
  ],
  "feedback": "actionable feedback for the next attempt; required when verdict is reject"
}
```

A malformed verdict is a typed reviewer output error, not an approval. The supervisor returns the
task to `Ready` automatically while the feedback signature is new (or blocks it at the attempt
budget); when the same signature repeats beyond
`Supervisor:ReviewFeedbackSameSignatureLimit` it splits the task instead of retrying the same
requirement. A reviewer configuration or run-evidence failure (`ReviewerRoleMissing`,
`ReviewerModelInvalid`, `WorktreeMissing`, `BranchMissing`, `CommitMissing`) is not a builder
failure: the task is blocked with `TaskStopReason.ReviewerConfigFailed` and the reviewer error code
for a human, and no builder attempt is spent. An unreadable stored `review` payload blocks the same
way with `MalformedApprovalPayload`; a malformed verdict remains a retryable reviewer output error.
A decision is stored as `Kind="review.decision"` with the actor, time, feedback, reviewer evidence
snapshot, the feedback signature/repeat count and the merge/prune or split outcome. A split decision
also stores the new Orchestrator goal id; the goal description carries the original task, the
reviewed branch/worktree/commit, the reviewer findings/feedback and the stall signature, and its
`task.split` event links the source task and goal (the delegation lifecycle later links the child
tasks with the same event type and their ids).

The CI Watcher reports only:

```md
State: PASS | FAIL | TIMEOUT
Run:
Failing check:
Last 30 log lines:
```

## 7. Guardrails

- **No secrets.** Never commit `.env`, tokens or credentials.
- **No push from Builder or Reviewer.** The Orchestrator pushes.
- **No edits outside the assigned worktree.**
- **No destructive commands** outside the worktree.
- **No silent scope expansion.** If the task needs schema, CI, auth or security changes, flag it first.
- **No new dependencies** without a short justification.
- **No fake UI state.** The office and board must reflect real state.
- **Stop early.** A blocked report is better than a wrong merge.

## 8. Definition of done

A task is done when:

1. Every acceptance criterion is met.
2. Tests are added or updated and pass.
3. `dotnet build` and `dotnet test` pass.
4. Web assets build if the UI changed.
5. The Reviewer approved.
6. CI is green.
7. `docs/TESTING.md` and any relevant docs are updated.
8. No secrets or unrelated changes are in the diff.
9. The PR is merged to `dev`; the worktree and branch are cleaned up.

## 9. Metrics

- Cycle time per task.
- Review rounds per task.
- CI first-pass rate.
- Rework rate (changes requested / tasks).
- Escalations to the human.
- Cost/tokens per task once OpenCode usage is wired.

## 10. First pilot

**M1.1 — OpenCode event client.**

- Scope: a read-only SSE client, a fake SSE test server, parsing and reconnect tests.
- Roster: Builder + Reviewer.
- Exit: `dotnet build` and `dotnet test` green; reviewer approves; PR to `dev`.
- This pilot validates the loop before we use it for the supervisor.

## 11. Open decisions

- Should QA be a separate agent on every M task, or only on L/critical?
- Should the Reviewer be allowed to edit tests? Current bias: no; findings go back to the Builder.
- Should the Orchestrator use a separate Architect for every L task, or only when the design is unclear?
- How much of the loop should be automated by AgentAtrium itself once M2 exists? Current bias: keep the human-facing loop in OpenCode; automate the product loop later.
