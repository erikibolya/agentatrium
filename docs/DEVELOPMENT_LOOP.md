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
- The Builder works only in its worktree and never pushes.
- The Reviewer is read-only and runs the tests independently.
- A review round is capped at two. The third failure escalates to the human.
- CI must be green before a merge to `dev`.
- `main` merges and releases always need an explicit human yes.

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

The Reviewer reports in this shape:

```md
Verdict: APPROVE | REQUEST_CHANGES | BLOCK
Summary:
Findings:
- [blocker|major|minor|nit] path:line — issue — required fix
Tests run:
Residual risk:
```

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
