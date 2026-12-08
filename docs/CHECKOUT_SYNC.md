# Project checkout sync and review recovery runbook

The review gate merges a reviewed run into the project's shared checkout on
`Project.DefaultBranch`. That checkout is also the base every automatic sync and every
deployment sees. A stale or diverged checkout is therefore not a cosmetic problem: the gate
would integrate reviewed work into the wrong base, the build would fail, and the same branch
would be retried until the board stops moving.

This runbook covers three related parts:

1. the review preflight that refuses a stale merge target,
2. the explicit sync/repair action for the shared checkout and auto-sync branches,
3. the no-progress guard that stops retry churn until the cause is repaired.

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

Nothing is requeued and nothing is merged. Repair the checkout, then approve again.

## 2. Repair the shared checkout

```bash
curl -s -X POST http://localhost:5000/api/projects/<projectId>/sync \
  -H 'content-type: application/json' \
  -d '{"replaceStaleAutoSyncBranches":true}'
```

`SyncCheckoutAsync` does the following, in order:

1. Inspect the checkout. A missing repository, a wrong branch or a dirty checkout is a typed
   blocker; no branch is touched.
2. If the checkout is `BehindRemote` or `DivergedFromRemote`, merge the remote-tracking default
   into the local default (`--no-ff`). A conflict aborts the merge, leaves the checkout clean and
   returns `Blocker = MergeConflict` with the conflicting paths. Local commits are never reset.
3. List `chore/auto-sync-*` branches. For each stale branch (tip is not the current default
   head), create `atrium-backup/<branch>-<utc timestamp>`, then delete the stale branch. The
   backup is the restore point.
4. If the local default is ahead of its remote and no current auto-sync branch exists, create one
   fresh `chore/auto-sync-<utc timestamp>` branch at the current local head. The external sync
   can open a new PR from it.
5. Inspect again and report `Before`, `After`, `ReplacedBranches`, `CreatedBranches`,
   `BackupBranches` and `Conflicts`.

Typical outcomes:

| `outcome` | Meaning |
|---|---|
| `UpToDate` | Checkout current with its remote; no stale auto-sync branch. |
| `Synchronized` | Remote merged into the local default. |
| `AutoSyncBranchReplaced` | One or more stale auto-sync branches were backed up and replaced. |
| `NoRemote` | No remote-tracking default exists; nothing to synchronize. |
| `Blocked` | Typed `blocker` (`RepositoryMissing`, `WrongBranch`, `DirtyCheckout`, `RemoteUnavailable`, `MergeConflict`, `AutoSyncBranchReplacementFailed`); nothing was discarded. |

### Manual fallback

If the API cannot run (app down), do the same by hand in the project checkout. Keep the backup
branch before deleting anything:

```bash
cd /path/to/project
git status --porcelain                 # must be empty
git branch --show-current              # must be the default branch
git fetch origin
git merge --no-ff origin/<default>     # abort on conflict, fix by hand
git branch atrium-backup/auto-sync-$(date -u +%Y%m%d%H%M%S) chore/auto-sync-<stale>
git branch -D chore/auto-sync-<stale>
git branch chore/auto-sync-$(date -u +%Y%m%d%H%M%S) HEAD   # only when local is ahead
```

Never force-push, never `reset --hard` away local commits, and never delete an auto-sync branch
without the `atrium-backup/*` copy.

## 3. Stale auto-sync PRs

An open auto-sync PR that is dirty, failing or based on an old `dev` does not have to block
synchronization indefinitely. The local repair above removes the stale source branch (with a
backup) and creates a fresh branch from the current local default. Close the stale PR in the
forge UI; the fresh branch can open a new PR.

If the replacement cannot be done (dirty checkout, merge conflict, unreachable remote), the sync
returns `Blocked` with a typed reason. Do not close the stale PR until the blocker is fixed; the
response is the evidence of what must be repaired.

The local default must never be silently left ahead of or behind its remote. `GET .../checkout`
reports `Ahead`/`Behind`; `BehindRemote`/`DivergedFromRemote` also appear as the review
preflight reason.

## 4. A failed merge must not loop

Each automatic merge attempt is keyed by
`<default branch>@<default head>#<reviewed commit>`. Before a retry the coordinator counts
earlier merge/integration/preflight failures with the same key. At
`Supervisor:MaxRepeatedMergeFailures` (default 1) it refuses the retry and blocks the task with
`TaskStopReason.ReviewMergeFailed` and `RepeatedMergeFailure`. The branch and worktree are kept.

Repairing the default branch changes its head, so the key changes and one deliberate retry is
allowed. This is the only way the same reviewed commit is retried; a watchdog that simply reopens
the run cannot replay the stale base.

A merge conflict and a failed integration verify (build failure) use the same guard. They are
never requeued as infrastructure failures; only reviewer infrastructure failures
(worker/OpenCode lane, timeout, evidence) are retried on the infrastructure budget.

## 5. No-progress guard

When the loop has been running for `Supervisor:NoProgressWindowMinutes` (default 240; `0` or
negative disables) and no task reached `Done` in that window while work is waiting, the
supervisor stops with `LoopStopReason.NoProgress`. The detail lists the `Ready`/`Running`/active
run counts, whether a review was due, and the last `Done` timestamp (or `StartedAt`).

This is deliberately not an automatic retry. The loop stays `Stopped`; a human repairs the cause
(usually a stale checkout, a failing verify command or an unresolved merge) and presses Start.
The keep-alive path only restarts `QueueEmpty`, never `NoProgress`.

## Recovery checklist

1. `GET /api/projects/{id}/checkout` — read the typed state.
2. Dirty or wrong branch: clean it or check out the default branch. The sync refuses to touch a
   dirty checkout.
3. Behind/diverged: `POST /api/projects/{id}/sync`; confirm `After.state = Ready` and inspect the
   backup branches if anything was replaced.
4. Close the stale auto-sync PR; open a fresh PR from the new `chore/auto-sync-*` branch.
5. Approve the reviewed run again. The new default head makes it a new attempt key.
6. If the task is `Blocked` with `ReviewCheckoutNotReady`/`ReviewMergeFailed`, reopen the review
   through the normal review surface after the repair.
7. If the loop is `Stopped` with `NoProgress`, fix the named cause and Start the loop.
