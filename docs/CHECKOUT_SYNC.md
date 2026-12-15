# Project checkout sync and review recovery runbook

The review gate merges a reviewed run into the project's shared checkout on
`Project.DefaultBranch`. That checkout is also the base every automatic sync and every
deployment sees. A stale or diverged checkout is therefore not a cosmetic problem: the gate
would integrate reviewed work into the wrong base, the build would fail, and the same branch
would be retried until the board stops moving.

This runbook covers five related parts:

1. the review preflight that refuses a stale merge target,
2. the explicit sync/repair action for the shared checkout and auto-sync branches,
3. stale auto-sync pull requests that must not silently keep the forge dirty,
4. the no-progress guard that stops retry churn until the cause is repaired,
5. the hosted platform service that inspects, repairs, pushes and opens the auto-sync PR without a
   local watchdog script.

## 1. Review preflight

Every merge (human or autonomous) inspects the checkout first. The inspection is read-only.

```bash
curl -s http://localhost:5000/api/projects/<projectId>/checkout
```

The response has a typed `state`:

| `state` | Meaning | Merge allowed? |
|---|---|---|
| `Ready` | On `DefaultBranch`, clean, and not behind its remote-tracking default. | yes |
| `RepositoryMissing` | `RepoPath` is missing or is not a git checkout. | no |
| `WrongBranch` | Another branch or a detached `HEAD`. | no |
| `DirtyCheckout` | Uncommitted changes. | no |
| `BehindRemote` | The local default has no unique commits and is behind its remote (`Ahead=0`, `Behind>0`). | no |
| `DivergedFromRemote` | Local and remote both moved (`Ahead>0`, `Behind>0`). | no |

The remote-tracking ref comes from `@{upstream}`, then `branch.<default>.remote` /
`branch.<default>.merge`, then `origin/<default>`. A checkout with no remote-tracking ref is
`Ready`: it cannot be behind a remote that was never fetched.

When the state is not `Ready`:

- a **human** approve returns `409` with `error = preflight_failed` and a message naming the
  reason. The task stays in `Review`; the worktree and branch are kept.
- an **autonomous** approve blocks the task with `TaskStopReason.ReviewCheckoutNotReady`, writes
  the reason into the decision payload (`ErrorCode`) and `StopDetail`, and emits
  `review.preflight_failed`.

Nothing is requeued and nothing is merged. Repair the checkout, then retry.

## 2. Repair the shared checkout

```bash
curl -s -X POST http://localhost:5000/api/projects/<projectId>/sync \
  -H 'content-type: application/json' \
  -d '{"replaceStaleAutoSyncBranches":true}'
```

The review merge and this sync both write the shared checkout. They are serialized through the
same process-wide `ProjectCheckoutMutationGate`, so a human sync cannot race an autonomous merge
in the same working tree.

`SyncCheckoutAsync` does the following, in order:

1. Inspect the checkout. A missing repository, a wrong branch or a dirty checkout is a typed
   blocker; no branch is touched.
2. Resolve the default branch's remote and run `git fetch --prune <remote>` (bounded, no credential
   prompt). A fetch failure is a typed `RemoteUnavailable` blocker and nothing is merged from a
   stale remote-tracking ref.
3. Inspect again and, if the checkout is `BehindRemote` or `DivergedFromRemote`, integrate the
   refreshed remote default. A strictly-behind checkout is fast-forwarded (`--ff-only`); a diverged
   checkout is merged (`--no-ff`). A fast-forward leaves the local default level with its remote,
   so no empty auto-sync PR is opened. A conflict aborts the merge, leaves the checkout clean and
   returns `Blocker = MergeConflict` with the conflicting paths. A killed or timed-out merge runs
   the same abort/reset/clean cleanup as the review merge and returns `Blocker = MergeTimeout`
   with the original `HEAD` and no `MERGE_HEAD`. Local commits are never reset.
4. List `chore/auto-sync-*` branches. For each stale local branch (tip is not the current
   default head), create `atrium-backup/<branch>-<utc timestamp>`, then delete the stale branch.
   The backup is the restore point. If a matching `origin/chore/auto-sync-*` (or another
   remote-tracking counterpart) exists, the branch was pushed and its pull request may still be
   open; that remote branch is recorded and the result is the typed
   `AutoSyncPullRequestOpen` blocker in §3. Remote-tracking auto-sync branches are also scanned
   on their own: a stale branch left on the remote by an earlier sync is reported the same way
   even when the local copy is already gone. A remote branch at the current default head is the
   active auto-sync branch and is not reported.
5. If the local default is ahead of its remote and no current auto-sync branch exists and no
   stale remote counterpart was found, create one fresh `chore/auto-sync-<utc timestamp>` branch
   at the current local head. The hosted platform service pushes it and opens the PR; the explicit
   API action only repairs the checkout.
6. Inspect again and report `Before`, `After`, `ReplacedBranches`, `CreatedBranches`,
   `BackupBranches`, `OpenPullRequestBranches` and `Conflicts`.

Typical outcomes:

| `outcome` | Meaning |
|---|---|
| `UpToDate` | Checkout current with its remote; no stale auto-sync branch. |
| `Synchronized` | The refreshed remote default was fast-forwarded (behind only) or merged (diverged) into the local default. |
| `AutoSyncBranchReplaced` | One or more stale auto-sync branches were backed up and replaced. |
| `AutoSyncPullRequestOpen` | Local default repaired and any stale local auto-sync branch backed up, but a remote auto-sync branch still exists (with or without its local copy); close or supersede its PR, then sync again. |
| `NoRemote` | No remote-tracking default exists; nothing to synchronize. |
| `Blocked` | Typed `blocker` (`RepositoryMissing`, `WrongBranch`, `DirtyCheckout`, `RemoteUnavailable`, `MergeConflict`, `MergeTimeout`, `MergeFailed`, `AutoSyncBranchReplacementFailed`); local work is never discarded without a backup. |

### Manual fallback

If the API cannot run (app down), do the same by hand in the project checkout. Keep the backup
branch before deleting anything:

```bash
cd /path/to/project
git status --porcelain                 # must be empty
git branch --show-current              # must be the default branch
git fetch --prune origin
git merge --ff-only origin/<default>   # strictly behind: no merge commit
git merge --no-ff origin/<default>     # diverged: abort on conflict, fix by hand
git branch atrium-backup/auto-sync-$(date -u +%Y%m%d%H%M%S) chore/auto-sync-<stale>
git branch -D chore/auto-sync-<stale>
git branch chore/auto-sync-$(date -u +%Y%m%d%H%M%S) HEAD   # only when local is ahead
```

Never force-push, never `reset --hard` away local commits, and never delete an auto-sync branch
without the `atrium-backup/*` copy.

## 3. Stale auto-sync PRs

An open auto-sync PR that is dirty, failing or based on an old `dev` must not block local
synchronization indefinitely. The sync merges `origin/<default>` into the local default first, so
local `dev` is never silently left behind. It then backs up the stale local branch and deletes
it.

The sync cannot close a pull request in the forge. It scans both local stale
`chore/auto-sync-*` branches and their remote-tracking counterparts, including a stale remote
branch whose local copy an earlier sync already removed. When it finds a matching
remote-tracking auto-sync branch, it returns `Outcome = AutoSyncPullRequestOpen`,
`Blocker = AutoSyncPullRequestOpen`, and names the remote branch in both `Message` and
`OpenPullRequestBranches`. It deliberately does **not** create a second local auto-sync branch
while the old PR can still be open, so the forge does not get a duplicate PR.

The hosted platform service now performs this recovery automatically: it backs up and closes the
stale PR, deletes the remote branch only after the backup exists, syncs again and publishes a fresh
branch. The manual path remains for an operator when the platform service is disabled:

1. Read `OpenPullRequestBranches` from the sync response (or `GET .../checkout` for the local
   state).
2. Back up the stale branch, close or supersede the named PR in the forge UI, then delete the
   remote branch. The stale local branch is already backed up as `atrium-backup/*`; nothing was
   lost.
3. Run `POST .../sync` again. With no remote counterpart left, it creates one fresh
   `chore/auto-sync-*` branch from the current local default; the platform service pushes it and
   opens the new PR.

If the replacement itself cannot be done (dirty checkout, merge conflict, timeout), the sync
returns `Blocked` with a typed reason and changes nothing without a backup. The local default
must never be silently left ahead of or behind its remote: `GET .../checkout` always reports
`Ahead`/`Behind`, and `BehindRemote`/`DivergedFromRemote` also appear as the review preflight
reason.

## 4. A failed merge must not loop

Each automatic merge attempt is keyed by
`<default branch>@<default head>#<reviewed commit>`. Before a retry the coordinator counts
earlier `review.merge_failed`, `review.auto_merge_failed` and `review.integration_exhausted`
events with the same key. At `Supervisor:MaxRepeatedMergeFailures` (default 1) it refuses the
retry and blocks the task with `TaskStopReason.ReviewMergeFailed` and
`RepeatedMergeFailure`. The branch and worktree are kept. A first exhausted integration in
Autonomous mode is different: it returns the task to `Ready` once with the reviewer findings and
integration output (`IntegrationRemediation`, bounded by `Supervisor:MaxIntegrationRemediations`)
so the programmer can rebase and fix the merged tree; a repeated failure blocks.

A merge conflict, a failed integration verify (build failure) and an unexpected merge failure use
this guard. Repairing the default branch changes its head, so the key changes and one deliberate
retry is allowed. A watchdog that simply reopens the same run cannot replay the stale base.

Before that guard is allowed to block a merge/verify failure, `AutoRepairPolicy` returns the task
to `Ready` with bounded merge guidance while `Supervisor:AutoRepairSameFailureLimit` (default 2)
for the same deterministic failure signature and `Supervisor:AutoRepairMaxAttempts` (default 8) for
the task remain. The signature hashes the error code, default head and branch, verify exit code,
normalized verify errors and conflict file set from the latest durable merge events, so a new
default head, conflict or verify error is a new key and may repair again. Each repair writes one
`review.auto_repair` event and keeps the same branch/worktree for the next builder run. Only an
exhausted signature/backstop or a non-repairable failure blocks.

The default head is read from the checkout that owns the project: a worker-backed project reads it
with `git.resolveBranchHead` on its worker, never from a server-local clone. If the worker cannot
return the head, the decision fails closed with `DefaultBranchHeadUnavailable` and a
`ReviewCheckoutNotReady` stop rather than silently skipping the cap.

`review.preflight_failed` is deliberately **not** part of that key. Cleaning a dirty checkout or
checking out the default branch repairs the merge target without moving its head, so counting
preflight events would permanently refuse the recovered checkout. The preflight failure already
blocks the task; it does not requeue work.

A preflight failure is never requeued as an infrastructure failure. Only reviewer infrastructure
failures (worker/OpenCode lane, timeout, evidence) use the infrastructure budget, and merge/verify
failures use the separate bounded auto-repair budget.

### Retrying a Blocked task

A preflight failure leaves the task `Blocked` immediately. A merge/verify failure is first returned
to `Ready` by the auto-repair policy; it blocks only after the same-signature or per-task limit is
reached. For a blocked task the only legal next transition is `Blocked -> Ready` through the
board's **Retry** action (a new run). There is no "reopen the same run into Review" transition.
Before retrying:

- repair the checkout (`POST .../sync`, or clean/check out by hand), and
- if the branch conflicts with the repaired default, the retry's guidance asks the builder to merge
  the current default and keep both sides; the existing worktree/branch is kept after a failed
  merge.

In **Human** review mode a preflight failure leaves the task in `Review` (nothing is blocked),
so after the repair the human approves the same reviewed run again.

## 5. No-progress guard

When the loop has been running for `Supervisor:NoProgressWindowMinutes` (default 240; `0` or
negative disables) and no task reached `Done` in that window while work is waiting, the
supervisor stops with `LoopStopReason.NoProgress`. The detail lists the `Ready`/`Running`/active
run counts, whether a review was due, and the last `Done` timestamp (or `StartedAt`).

This is deliberately not an automatic retry. The loop stays `Stopped`; a human repairs the cause
(usually a stale checkout, a failing verify command or an unresolved merge) and presses Start.
The keep-alive path only restarts `QueueEmpty`, never `NoProgress`.

## 6. Platform auto-sync service

The platform, not a local Python watchdog, keeps each worker's integration checkout in sync.
`ProjectSyncService` is a hosted background service (`ProjectSync` configuration section, default
poll 60 seconds). On every pass it:

1. Loads every active project that has a `DefaultWorkerId`.
2. Skips a project while one of its runs is `Starting`, `Running` or `WaitingForApproval`, while
   the supervisor holds an in-flight claim for it, or while the deployment drain is active. It never
   restarts the app and never kills a run.
3. Inspects the checkout **through the worker** (`git.inspectCheckout`). A missing repository, a
   wrong branch or a dirty checkout is a typed `Blocked` result; nothing is touched.
4. Runs the worker-side `git.syncCheckout`: fetches and prunes the default branch's remote so a
   remote that advanced (including after this platform's own auto-sync PR merged) is visible,
   fast-forwards a strictly-behind local default, merges a diverged one, backs up any stale local
   auto-sync branch, and creates one fresh `chore/auto-sync-<utc timestamp>` branch only when the
   local default is genuinely ahead. The inspection also returns the unpublished commit range with
   commit timestamps so the oldest unpublished commit age is durable git evidence.
5. Applies the project **publish policy**. Local review, the reviewer gate, per-task verify and the
   autonomous merge into the local default branch are never changed by this policy; only the
   auto-sync branch/PR publication is batched.
   - **Stable (default):** the historical behavior. Whenever the local default is ahead of its
     remote and the project is quiet, push the branch (`git.push`, never `--force`) and ask the
     worker's authenticated `gh` to create the pull request (`forge.publishAutoSync`). The PR body
     states that the branch is reviewer-approved local dev and CI is the gate.
   - **Rapid (batched):** still fetch/sync the local checkout and track pending commits every tick,
     but never create, replace or close an auto-sync PR on a quiet tick. The tick records a typed
     `Batching` report and publishes one fresh auto-sync PR only when a trigger fires:
     `Count` (pending unpublished commits reaches the project minimum, default 5, bounds 1–100),
     `Age` (the oldest unpublished commit is at least the project maximum age, default 60 minutes,
     bounds 1–1440), `IdleFlush` (deterministic idle condition: **no active run/in-flight claim and
     no task in `Ready`**, i.e. the queue and runs are quiet), or `Manual` (a human Publish now).
   - The pending batch is the commits after an open auto-sync PR's head when git supplied the
     unpublished range; once that PR is open at the current head it is reused without a second
     publish. While new reviewed commits merge behind an open PR, Rapid waits and does not churn
     the PR; the old PR is superseded only when a batch trigger/manual publish fires.
6. When the sync reports a stale `origin/chore/auto-sync-*` branch, the platform supersedes it:
   the worker creates and pushes an `atrium-backup/*` ref (`forge.supersedeAutoSync`), closes the old
   PR, deletes the old remote branch only after the backup exists, then syncs again and publishes a
   fresh branch. A failure at any step is a typed `Failed` result; the backup and the old branch are
   retained for inspection. In Rapid mode this supersede path is reached only at a batch publish
   boundary, never per task or tick.
7. Reuses the active branch and its open PR for the same head, so repeated ticks and repeated
   Publish now calls are idempotent and do not create a new branch or a duplicate PR. Switching
   policies is safe: Stable always uses the existing per-task supersede path, and Rapid keeps an
   open PR until its own batch boundary.

The worker needs normal git push credentials for the repository and an authenticated `gh` in its
`PATH`/profile. A missing `gh`, a rejected push or an unauthenticated forge fails the typed report
with the command's message; it never reports a clean sync. No local Python or server-side checkout
path is involved for a worker-owned project. No PR branch is ever force-pushed and `main`/`master`
are never auto-merged or pushed by this path.

### Durable batch state and Publish now

The last typed report **and** batch state are persisted in PostgreSQL (`ProjectSyncStates`, one
row per project): policy, pending unpublished commit count, oldest pending commit timestamp,
waiting reason/next trigger timestamp, last trigger, last publish time, open PR branch/head/URL,
manual publish request timestamps and actor. The in-memory `ProjectSyncStateStore` is only a fast
path; the settings page, API and `DashboardService` reload the durable row after a restart.

- `GET /api/projects/{id}/sync-state` exposes the report plus `publishPolicy`,
  `publishBatchMinCommits`, `publishBatchMaxAgeMinutes`, `pendingCommitCount`,
  `oldestPendingCommitAt`, `waitingReason`, `nextTriggerAt`, `lastTrigger`, `lastPublishAt` and the
  manual request/completion timestamps. `state` adds `Batching` to the existing names
  (`UpToDate`, `Synchronized`, `Published`, `Superseded`, `Busy`, `Disabled`, `NoWorker`, `NoRemote`,
  `Blocked`, `Failed`).
- `POST /api/projects/{id}/publish-now` forces publication of the current pending batch through the
  existing auto-sync PR path. The request is recorded durably before work starts; it is idempotent
  when already up to date or an open PR already covers the head, serialized with the hosted tick,
  and returns `409` with the typed state when the project is busy/blocked/failed.
- The project settings page (`/settings/{projectId}`) edits `PublishPolicy` and the Rapid thresholds
  and shows the durable batch state. The shared board/office project panel shows the policy,
  pending count/age, next trigger/waiting reason and a **Publish now** button.

The explicit `POST /api/projects/{id}/sync` action remains available for an operator and repairs
the checkout in place, but it does not push or open a PR. When the platform service is disabled,
use the manual recovery steps below.

## Recovery checklist

1. `GET /api/projects/{id}/checkout` — read the typed state. `GET /api/projects/{id}/sync-state`
   shows the platform's last run.
2. Dirty or wrong branch: clean it or check out the default branch. The sync refuses to touch a
   dirty checkout.
3. Behind/diverged: `POST /api/projects/{id}/sync`; confirm `After.state = Ready` and inspect the
   backup branches if anything was replaced.
4. If the sync returns `AutoSyncPullRequestOpen`, close or supersede the PR named in
   `OpenPullRequestBranches`, then run the sync again to create a fresh auto-sync branch.
5. If the task is `Review` (Human mode preflight refusal), approve the same run again after the
   repair. A dirty/wrong-branch repair does not need a new default head.
6. If the task is `Ready` with `IntegrationRemediation`, the next run already carries the
   rebase instruction and integration output; check that the task branch is fixed. If the task is
   `Blocked` with `ReviewCheckoutNotReady`/`ReviewMergeFailed`, repair the checkout and the task
   branch, then use **Retry** on the board (`Blocked -> Ready`, a new run). Do not reopen the old
   run into `Review`.
7. If the loop is `Stopped` with `NoProgress`, fix the named cause and Start the loop.
