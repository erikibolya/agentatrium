# Worker, Supervisor and API Handoff Audit

Date: 2026-12-09. Scope: local `dev` at `6646788`, live `origin/dev` at `8c111408`,
and the pool-refill branch `fix/supervisor-pool-refill` at `8bf7cff`. Four independent
read-only audits covered the worker command handoff, the supervisor loop/queue, the
run/review/merge handoff, and the HTTP/auth/state boundary. Findings were verified by
reading the code, existing tests, and a live sample of `WorkerCommands` failures.

Severity is impact if the path is exercised, not current frequency. Status is
`confirmed` (code path or existing test), `inspection` (clear from the code, no failing
test yet), or `suspicion` (timing/crash/multi-instance dependent).

## 1. Executive summary

Fix these first. They can lose data, merge unrecorded work, corrupt a checkout on
deploy, or leave the platform unable to recover.

| Rank | Finding | Why first |
|---|---|---|
| 1 | **R1/A? Concurrent reject after approve merge** | `dev` can contain a merge that no decision row records; the task goes Ready/Blocked with a Reject. |
| 2 | **A1 Stranded drain** | `wait:false` or a cancelled waiter leaves `Draining` forever; every claim stays blocked and no one writes `Ready`/`TimedOut`. |
| 3 | **A2/R2 Drain misses in-flight merge and worker commands** | A deploy restart can kill a git merge/prune or an orphaned worker command and leave the checkout dirty. |
| 4 | **W1 Orphaned Running commands renewed by any heartbeat** | A restarted worker renews a command it never executes; the caller waits forever and the old executor can overlap. |
| 5 | **W2 Pending commands have no deadline or owner** | A server restart/crash can leave a command that executes later without a supervisor. |
| 6 | **W3 Result posting is fire-once** | A transient network error loses a successful commit/merge/PR result and invites a duplicate retry. |
| 7 | **W4 Server and worker deadlines are misaligned** | The server gives up before the worker, which then mutates the checkout after the run already failed. |
| 8 | **W5 Session ownership is process-local** | After an app restart, chat/review sessions are routed to the local OpenCode instead of the worker. |
| 9 | **S1 Task budget stops the whole project loop** | One task hitting its own USD cap blocks every other task in the project. |
| 10 | **S2 Long pool pass blocks recovery, watchdog and control signals** | A long run prevents lease recovery exactly when another worker's orphaned lease matters. |
| 11 | **G2/G3 Gate starves deploys and the image tag is unpinned** | A busy app never deploys; any `docker compose up -d` can silently revert to the old `:dev` image. |
| 12 | **S3 Pool refill fix is partial** | Work that appears after the probe burst is still invisible until the long run ends. |

## 2. Master findings

### Worker handoff

| ID | Sev | Status | Finding | Evidence |
|---|---|---|---|---|
| W1 | High | confirmed | Any heartbeat renews every `Running` command for the worker; a lost/stopped command stays `Running` forever and the old executor can overlap a retry. | `WorkerRuntime.cs:354-360`, `395-427`, `441-518`; `WorkerCommandService.cs:324-339`; `WorkerApi.cs:50-65` |
| W2 | High | confirmed | `Pending` commands have no persisted deadline/owner; a server restart or failed cleanup can leave a command that a worker executes later. | `WorkerCommandService.cs:96-105`, `169-188`, `371-399`, `215-224` |
| W3 | High | confirmed | Result posting is one attempt; a transient HTTP failure/timeout loses a completed commit/merge/PR result. A 404 after a lost response is indistinguishable from rejection. | `WorkerRuntime.cs:550-619`; `WorkerApiClient.cs:54`, `90-107`; `WorkerApi.cs:96-111` |
| W4 | High | confirmed | Server deadline starts at enqueue, worker deadline at execution; the server times out first for git/forge/evidence, and `opencode.prompt` has a 5-minute worker floor above a shorter server timeout. | `WorkerCommandTimeouts.cs:12-13`, `40-47`, `90-92`; `WorkerCommandService.cs:108`; `WorkerRuntime.cs:447-455`; `WorkerOpenCodeRouter.cs:41-44`, `104-113` |
| W5 | High | confirmed | Chat/review session ownership is in-memory; after an app restart a worker-backed chat is routed to local OpenCode and the review/chat lane marker is lost. A no-run chat on a worker project starts locally. | `WorkerOpenCodeRouter.cs:28-30`, `84-85`, `241-261`, `372-395`, `397-409`; `RemediationChatService.cs:329`, `347-374` |
| W6 | High | confirmed | The remediation-chat read-only guard builds a `WorktreeHandle` without `WorkerId`, so worker-local paths are checked against the app container and two nulls mean "no violation". | `RemediationChatAgent.cs:85-97`; `WorkerGitWorktreeService.cs:77-87`; `RemediationChatService.cs:336-338`, `377-380` |
| W7 | High | confirmed | Project deletion validates every `WorktreePath` against the server worktree root with `Path.GetFullPath`; worker-local Windows paths fail as `InvalidWorktreePath`. | `ProjectLifecycleService.cs:1333-1354`, `568`, `797`; `RunExecutor.cs:1580-1616` |
| W8 | High | confirmed | The settings form allows a heartbeat up to 3600 s, but the online window is fixed at 180 s; a healthy slow worker is treated as offline, its commands fail, and the UI shows offline. | `SettingsForm.cs:47-51`; `WorkerProtocol.cs:184`; `WorkerHealth.cs:22`; `WorkerCommandService.cs:81-86`, `213-224` |
| W9 | Medium | confirmed | Stale-command recovery is not authoritative: live rolls back the sweep when no `Pending` command is claimed; dev load-then-save can overwrite a concurrently completed result. | live `WorkerCommandService.cs:161-194`; dev `:215-288`, `301-321`, `371-393`; `AtriumDbContext.cs:370-385` |
| W10 | Medium | confirmed | One bounded lane queue blocks the single claim loop; a full OpenCode lane starves Git/verify/live commands and callers time out before execution starts. | `WorkerRuntime.cs:354-360`, `842-851`; `WorkerCommandRuntimeOptions.cs:76-77`; `WorkerCommandService.cs:169-179` |
| W11 | Medium | suspicion | Intake attachments are written to the project default worker, not necessarily the orchestrator's worker; a separate orchestrator checkout references missing files. | `TaskIntakeService.cs:118-145`, `169-172`; `RunExecutor.cs:1211`, `1244` |
| W12 | Medium | confirmed | Revocation only sets `RevokedAt`; a command can still be claimed in the auth-to-claim window, and in-flight work continues. | `WorkerApi.cs:86-92`; `WorkerCommandService.cs:169-188`; `WorkerRegistryService.cs:167-186`; `WorkerCommandService.cs:301-321` |
| W13 | Low-Med | fixed | A 25 MB evidence result becomes ~33 MB JSON, above Kestrel's 30 MB default, so a maximum capture could fail with 413; terminal non-live `WorkerCommands` (including full base64 evidence results) are retained forever and project deletion expires only Pending commands. | `ReviewEvidence.cs:47-50`; `WorkerApi.cs:96-112`; `WorkerApiClient.cs:54`; `WorkerCommandService.cs:341-369`; `ProjectLifecycleService.cs:960-999` |
| W14 | Low | confirmed | Path mapping loses the local root on an exact prefix and is case/separator-sensitive; `Z:\` can become drive-relative `Z:`. | `WorkerPathMapper.cs:43-63`; `Worker.Core/WorkerRuntime` mapper `33-57` |
| W15 | Low | confirmed | The router returns the requested server directory instead of the worker's actual session directory, so the directory guard compares a path with itself. | `WorkerOpenCodeRouter.cs:87-89`; `RunExecutor.cs:1828-1835`; `ReviewGate.cs:242-255` |
| W16 | Low-Med | suspicion | The repeated-merge guard needs `TryReadDefaultBranchHeadAsync` through the project repo path; worker projects fall back to the server-local runner or null, disabling the cap. | `ReviewDecisionCoordinator.cs:476-479`, `1224-1254`; `WorkerCommandRunner.cs:25-42` |
| W17 | Low | suspicion | A heartbeat that recomputes a changed hardware recommendation can overwrite a just-lowered effective cap; lowering capacity never shrinks the lane. | `WorkerRegistryService.cs:274-282`, `137-162`; `WorkerRuntime.cs:928-935` |

### Supervisor loop and queue

| ID | Sev | Status | Finding | Evidence |
|---|---|---|---|---|
| S1 | High | confirmed | A task-scoped budget block also stops the whole project loop; the claim-time path correctly leaves it Running. | `SupervisorLoop.cs:692-703`; `RunLifecycle.cs:1186-1203`; `RunExecutor.cs:2055-2110`; tests `SupervisorLoopTests.cs:736-898` |
| S2 | High | confirmed | A single sequential worker loop awaits the whole pool pass; recovery, attempt watchdog, keep-alive and control signals do not run during a long run. | `SupervisorWorker.cs:139-171`, `346-359`, `478-513`; `DependencyInjection.cs:117` |
| S3 | High | confirmed | The pool-refill fix is bounded by `wakeBudget=32`; work arriving after the probe burst is invisible until the long run completes. A long review pipeline is not treated as a builder for the refill decision. | `SupervisorWorker.cs:272`, `285`, `372-384`; new test `SupervisorPoolTests.cs:316-361` |
| S4 | High | confirmed | Keep-alive and platform maintenance restart loops on any Ready/Review row without dependencies, scope, staffing, capacity or archived filter; this churns and resets deadline/no-progress. | `SupervisorKeepAlive.cs:25-34`; `PlatformMaintenanceCoordinator.cs:219-229`; `ProjectLoopStore.cs:203-224` |
| S5 | Med-High | confirmed | `LeaseExpired` is excluded from infrastructure classification in the failure streak; three lease expiries stop the loop with `RepeatedFailure`. | `SupervisorLoop.cs:531-535`; `DapperTaskQueue.cs:988-1019`; `RunFailureReason.cs:44-53`; `LoopMaintenancePolicy.cs:83-91` |
| S6 | Medium | confirmed | `NoProgress` counts every Ready row, including unstaffed, worker-capacity, dependency/scope and backoff waits; a legitimate wait stops the loop after 240 min. | `SupervisorLoop.cs:843-868`, `802-807`, `263-321` |
| S7 | Medium | confirmed | An inline review runs inside the builder pipeline and holds a builder slot for the whole review, reducing builder concurrency. | `SupervisorLoop.cs:689-753`, `768-773`; `SupervisorWorker.cs:287-310`; `SupervisorRunCoordinator.cs:52-84` |
| S8 | Medium | confirmed | Agent fallback can select a non-idle agent and does not re-check the fallback worker's capacity; two active runs on one agent are possible. | `RunExecutor.cs:1162-1200`, `1281-1313`; `DapperTaskQueue.cs:119-131`, `190-202` |
| S9 | Medium | confirmed | Reviewer spend is written only into the approval payload and is invisible to project/task/daily budget sums; review can start after the builder exhausted the budget. | `ReviewGate.cs:429-481`; `SupervisorLoop.cs:468-483`, `604-610`, `709-753`; `RunExecutor.cs:2073-2110` |
| S10 | Medium | confirmed | Reviewer session is created/prompted before the approval row; a crash can duplicate the reviewer session. No durable attempt/session row. | `ReviewGate.cs:206-214`, `257-289`, `465-481`; `RunExecutor.cs:1806-1815` |
| S11 | Med-Low | inspection | Coordinator active set is keyed by task id; a double claim/lease race can make `Complete` remove the newer pipeline and undercount in-flight work. | `SupervisorRunCoordinator.cs:32`, `135-154`; `SupervisorLoop.cs:246-251`, `768-773` |
| S12 | Medium | inspection | Claim lease timestamp is computed before advisory locks/transaction; contention can produce a lease that is already expired at commit. | `DapperTaskQueue.cs:604-618`, `620-638` |
| S13 | Medium | confirmed | Capacity trim allocates slots to paused/stopped projects; a running project gets less than its roster/worker capacity. | `SupervisorCapacity.cs:107-131`, `193-246`; `SupervisorWorker.cs:827-874` |
| S14 | Low-Med | confirmed | `ActiveRunExists` goes through normal requeue and spends the agent attempt, despite being an infrastructure/no-fault condition. | `DapperTaskQueue.cs:215-217`, `249-261`; `RunExecutor.cs:1315-1331`; `RunLifecycle.cs:1454-1501` |
| S15 | Medium | inspection | `AutoCompleteReview` can move a newer run's Review task to Done from a stale lifecycle application; the UPDATE checks only task id and Review. | `RunLifecycle.cs:158-188`, `141-148` |
| S16 | Low-Med | inspection | The single reviewer lane is oldest-project-first; a busy project can monopolize it and review candidates have no ORDER BY. | `SupervisorWorker.cs:520-535`; `SupervisorLoop.cs:971-1021` |
| S17 | Low | confirmed | A zero-agent running project gets no pipeline, so unstaffed diagnostics never run and its deadline is never evaluated. | `SupervisorWorker.cs:250-310`; `SupervisorLoop.cs:263-277`, `445-453` |
| S18 | Low | confirmed | `WaitingForReview` is projected as "waiting for retry". | `SupervisorWorker.cs:921-930`; `LoopOutcome.cs:136-145` |
| S19 | Low | confirmed | A pipeline failure while another pipeline is in flight can leave the worker status at `running` after the pool drains. | `SupervisorWorker.cs:892-906`, `385-388` |
| S20 | Low | confirmed | Queue-empty guard uses the global active count, so another project's run delays this project's QueueEmpty stop. | `SupervisorLoop.cs:253-259` |
| S21 | Low | confirmed | Capacity counts an agent with an inactive temporary boost while the claim predicate refuses it. | `SupervisorCapacity.cs:61-63`, `137-144`; `DapperTaskQueue.cs:344-366` |
| S22 | Low-Med | confirmed | The drain counts a Review task whose loop is stopped/paused as a live reviewer session and waits until timeout. | `MaintenanceCoordinator.cs:615-659` |
| S23 | Medium | suspicion | The budget gate is not reserved against concurrent in-flight runs; N concurrent runs can each pass and overspend by N run costs. | `SupervisorLoop.cs:455-501`; `RunExecutor.cs:2073-2110` |
| S24 | Medium | suspicion | Cross-process queue-empty/review/merge coordination is process-local; two app instances can stop each other's loops or merge the same run. | `SupervisorRunCoordinator.cs`; `ProjectCheckoutMutationGate.cs:9-21`; `DapperTaskQueue.cs:10-19` |
| S25 | Low | confirmed | Reviewer configuration failures burn normal agent attempts and block as MaxAttempts instead of a typed human/config attention state. (Same as R4.) | `ReviewDecisionCoordinator.cs:241-286`, `1511-1516`; `ReviewGate.cs:579-611` |
| S26 | Medium | suspicion | Lease recovery fails the run/resets the agent but may not interrupt the orphaned worker OpenCode session; the next attempt can reuse a worktree still being edited. | `DapperTaskQueue.cs:935-1049`; `RunExecutor.cs:2435-2448` |
| S27 | Low | confirmed | Recovery of an already-Succeeded run moves to Review without the lifecycle `review.pending` marker/agent cost evidence. | `DapperTaskQueue.cs:899-932`; `RunLifecycle.cs:990-1159` |
| S28 | Med-Low | inspection | Automatic approval merges before the decision row exists; a crash or two concurrent approvals can merge twice. (Same decision race as R1.) | `ReviewDecisionCoordinator.cs:508-574`, `718-756` |

### Run, review, merge and prune

| ID | Sev | Status | Finding | Evidence |
|---|---|---|---|---|
| R1 | High | confirmed | Concurrent reject/request-changes can win the task CAS while an approve merge is in flight; `dev` gets the merge, the task gets a Reject, and no decision records the merge. | `ReviewDecisionCoordinator.cs:508-517`, `718-754`, `1544-1582`; `ProjectCheckoutMutationGate.cs:9-21` |
| R2 | High | confirmed | The deploy drain counts only runs/reviewer-before-verdict; an in-flight autonomous merge/integration/prune or a human decision is invisible and can be killed by a restart. | `MaintenanceCoordinator.cs:615-659`, `572`; `ReviewPolicyGate.cs:22-24`; `SupervisorLoop.cs:705-753` |
| R3 | Medium | confirmed | A recovered integration merge moves the run branch tip to `integrationSha`; a later approve merges `run.CommitSha` and hits `StaleCommit` before `AlreadyMerged`. | `ReviewDecisionCoordinator.cs:512`, `1086`; `GitWorktreeService.cs:827-833`, `835-851`, `2093-2146` |
| R4 | Medium | confirmed | Reviewer role/model/context configuration failures requeue the builder and spend its attempts; at the limit the task blocks with MaxAttempts, not HumanBlocked/config. | `ReviewGate.cs:579-611`, `122-134`; `ReviewDecisionCoordinator.cs:241-286`, `1544-1562`; test `ReviewGateTests.cs:1266-1272` |
| R5 | Medium | confirmed | Orchestrator success and delegation are separate transactions; a crash leaves a Succeeded run with no commit, recovery sends it to Review, and the reviewer fails with CommitMissing. | `RunExecutor.cs:907-935`; `RunLifecycle.cs:294-408`; `DapperTaskQueue.cs:899-933`; `ReviewGate.cs:591-594` |
| R6 | Med-Low | confirmed | Verify runs before `CommitAll`; verify side-effect files can be included in the reviewed commit and were never verified. | `RunExecutor.cs:434`, `459`; `GitWorktreeService.cs:555`, `581`, `663` |
| R7 | Med-Low | inspection | Reviewer approvals have no durable in-progress claim/unique `(RunId, Kind)`; a second app process can run a duplicate reviewer and write a second verdict. | `ReviewGate.cs:92-104`, `206-290`, `477-481`; `AtriumDbContext.cs:460-475`; `SupervisorRunCoordinator.cs:72-84` |
| R8 | Med-Low | confirmed | A review decision can requeue work into an autonomy session that has already stopped (RequestChanges/ReassignGoal/child creation). | `AutonomySessionRunner.cs:991-1018`; `AutonomySessionReviewService.cs:405-447`; `RunLifecycle.cs:294-408`, `829-911` |
| R9 | Low-Med | confirmed | The executor can fall back to a different agent but never updates `TaskItems.ClaimedAgentId`; capacity/board accounting sees the wrong agent. | `RunExecutor.cs:1284-1313`, `1407-1443`; `DapperTaskQueue.cs:119-131`, `190-196` |
| R10 | Low | confirmed | A graceful shutdown cancellation mid-run becomes `Unexpected`; the lifecycle may be skipped and the task is left Running for recovery, spending the wrong budget. | `SupervisorLoop.cs:689-690`; `RunExecutor.cs:1948-1953`; `DapperTaskQueue.cs:988-1018` |
| R11 | Low | confirmed | A corrupt/unreadable review payload wedges the task in Review; review candidates have no deterministic order and can starve others. | `SupervisorLoop.cs:945-950`, `977-1005`; `ReviewGate.cs:634-646`; `ReviewDecisionCoordinator.cs:254-260` |

### API, auth and state projection

| ID | Sev | Status | Finding | Evidence |
|---|---|---|---|---|
| A1 | High | confirmed | `wait:false` or a cancelled drain waiter leaves `Draining` forever; `/status` only reads and the only Ready/TimedOut transition is inside the waiting request. Claims stay blocked until abort/resume/restart. | `MaintenanceApi.cs:52-66`; `MaintenanceCoordinator.cs:83-87`, `210-266`; `drain-before-deploy.md:246-250` |
| A2 | Med-High | confirmed | The drain's live-work set excludes an in-flight human merge/prune and orphaned worker commands; a restart can kill a merge or duplicate a command. | `MaintenanceCoordinator.cs:548-661`; `ReviewDecisionCoordinator.cs:83-92`; `WorkerCommandService.cs:147-152`, `302-310`, `371-393` |
| A3 | Medium | confirmed | A retried drain joins a stranded `Draining` row and inherits its expired deadline; the deploy gets `409 TimedOut` even after work drains. | `MaintenanceCoordinator.cs:141-159`, `243-252`; `MaintenanceDrainStore.cs:69-86` |
| A4 | Med-Low | confirmed | Platform maintenance has no `MaintenanceGate`; it can restart loops to Running during a drain, and `PausedProjectIds` is never reconciled after resume/abort. | `PlatformMaintenanceCoordinator.cs:48-152`, `:24-32`; `MaintenanceDrainStore.cs:69-86`; `MaintenanceCoordinator.cs:544` |
| A5 | Med-Low | confirmed | Loop/review actions persist the constant `"human"`, not the account; multi-admin audit trails cannot say who acted. | `LoopApi.cs:53-132`; `ReviewApi.cs:186-191`; `Entities.cs:101-103`, `424-434`; `LoopPanel.razor:573,616` |
| A6 | Low-Med | confirmed | A machine principal gets `IsAdmin=true` on a project read while `IsAdminAsync` explicitly says machines are never admins. No current exploit; latent write-bypass trap. | `ProjectAccessService.cs:177-180`, `278-283`; `DashboardService.cs:438-444` |
| A7 | Low | fixed | MCP `atrium_get_loop.maxConcurrentRuns` reports the process-wide pool, not the project roster capacity; it contradicts the loop API. The read now adds `projectCapacity` from the same `ProjectRoleCapacity` read as the API, adds `poolCapacity`, and keeps `maxConcurrentRuns` as the legacy pool value. | `LoopQueryService.cs:57-58`, `82`; `LoopControlService.cs:94-104` |
| A8 | Low | suspicion | POST `/api` endpoints have no antiforgery metadata; SameSite=Lax blocks common cross-site cases but a same-site origin/XSS can still POST. | `Program.cs:56-63`, `356`; `LoopApi.cs`, `TaskApi.cs`, `ReviewApi.cs` |
| A9 | Low | confirmed | `/status` can report `Idle` while `claimsBlocked=true`. | `MaintenanceCoordinator.cs:515-523`; `MaintenanceModels.cs:78-104` |
| A10 | Low | confirmed | The review-mode toggle computes the next mode from stale local state; a concurrent admin change can write the wrong intent. | `LoopPanel.razor:567-571` |
| A11 | Low | confirmed | The boost audit actor is accepted from the request body instead of the authenticated account. | `TemporaryBoostApi.cs:130-140`; `TemporaryBoostService.cs:143`, `152-178` |

### Deployment gate and operations

| ID | Sev | Status | Finding | Evidence |
|---|---|---|---|---|
| G1 | Medium | fixed | The gate cron existed in both `/etc/cron.d/root` and the root crontab; every 5 minutes it ran twice, with duplicated logs and lock races. The `/etc/cron.d` copy also lacked the user field. Fixed 2026-12-09: moved to `/etc/cron.d/root.bak-20261209-g1g3`; only the valid crontab entry remains. | `/etc/cron.d/root.bak-20261209-g1g3`; `crontab -l`; `deploy-gate.log` |
| G2 | High | fixed | `gate-when-idle.sh` skipped before the gate could drain; a continuously busy app never deployed. The gate's own drain supports waiting. Fixed 2026-12-09: the wrapper now sources the gate env and execs the gate directly; the gate polls GHCR first and drains only for a new digest, so an idle pre-filter can no longer starve deploys. Backup kept. | `gate-when-idle.sh`; `gate-when-idle.sh.bak-20261209-g1g3`; `deploy-gate.log` |
| G3 | High | fixed | The stack `.env` had no `ATRIUM_APP_IMAGE`; a plain `docker compose up -d` or Komodo deploy could revert to a moving `:dev`. Fixed 2026-12-09: pinned the last verified digest in the stack `.env` (backup kept); the gate still exports the drained digest per deploy, so its own deploys remain exact. | `compose.yaml:25`; `.env.bak-20261209-g1g3`; `.env` |
| G4 | Medium | fixed | Gate state remained `status=failed`, `deployed_digest` old after a successful manual deploy; state was not reconciled when the running digest already equals the remote. Fixed in `holly-deploy-gate.sh`: a desired digest that is already running is recorded as deployed without a drain, with offline self-test coverage. The live copy is replaced from this revision after the PR merges. | `/mnt/user/appdata/agentatrium/deploy-gate.state`; `holly-deploy-gate.sh` |
| G5 | Medium | fixed | The deployed `atrium-maintenance.sh` was stale and did not send `X-Atrium-Maintenance-Key`; drain returned 401. The repo source was correct. It was replaced from the repo, with a backup. | `/mnt/user/appdata/agentatrium/deploy/komodo/atrium-maintenance.sh`; `deploy/komodo/atrium-maintenance.sh` |
| G6 | Medium | fixed | The app and gate maintenance keys had drifted (app env 64 chars vs gate/stack 65); status worked by accident, drain got 401. Rotated to a shared 64-char hex value in both files. A single-source check is still missing. | `/etc/agentatrium/deploy-gate.env`; stack `.env`; `MaintenanceApi.cs` |
| G7 | Low-Med | confirmed | The gate's deploy command runs `docker compose` directly, not the Komodo stack procedure; Komodo config/state can drift. | `/etc/agentatrium/deploy-gate.env`; `holly-deploy-gate.sh`; `compose.komodo.yaml` |
| G8 | Medium | confirmed | 23 `git.remove` failures in 24 h are `Permission denied` because an OpenCode session still holds the worktree; merged tasks keep worktrees and disk. | live `WorkerCommands`; `ReviewDecisionCoordinator.PruneAsync`; `docs/WORKERS.md` |

## 3. Detailed critical findings

### R1. Concurrent reject after approve merge

`ApproveCoreAsync` merges first and only then CASes `TaskItems` from `Review` and
inserts the decision. `RejectCoreAsync` CASes the same row without the merge gate.
A reject can win while the merge is in flight; the approve CAS fails and no
approval/event records the merge. `dev` contains the merge, the task is
Ready/Blocked with a Reject, and the next attempt can re-approve the same work.
The CAS also checks only `Status='Review'`, not the run id/attempt, so a task that
cycled through Review can match a newer run.

**Test:** a gated `IWorktreeService.MergeIntoDefaultBranchAsync`; start approve,
run reject, release merge. Today: `dev` has the merge, payload says `Merged=false`,
no `review.merged` event.
**Fix:** take a durable per-task decision claim before the merge (conditional
UPDATE or advisory transaction lock), include run id/attempt in the CAS, and add a
unique `(RunId)` review-decision index.

### A1. Stranded drain

`BeginDrainAsync(wait:false)` returns `Draining`; `GetStatusAsync` only reads;
`WaitForDrainAsync` owns the only `Draining -> Ready/TimedOut` transitions. A
cancelled HTTP waiter or a proxy timeout leaves the row `Draining` forever,
`claimsBlocked` true, loops `PausedForDeploy`, no deadline enforcement. The
documented polling path can never succeed.

**Test:** `wait:false`, poll `/status`; today it never becomes Ready. Cancel a
waiting CTS; assert claims stay blocked.
**Fix:** reconcile in `/status` under the mutex, or run a hosted drain reaper;
enforce the deadline without a waiter.

### A2/R2. Drain misses in-flight merge and worker commands

`LoadActiveWorkAsync` counts running runs and pre-verdict review sessions only.
A human approve runs the merge/prune with no gate; an autonomous policy merge runs
after the verdict. Orphaned `WorkerCommands` are not counted. A restart can kill a
git merge, leave `MERGE_HEAD`, or duplicate a worker mutation.

**Fix:** count `ReviewInFlight`, a durable decision-in-progress marker, and
non-terminal worker commands with a live lease; take a drain read lease around
merge/prune.

### W1. Orphan Running commands renewed by any heartbeat

`WorkerCommandService.ExtendRunning...` extends every `Running` command for the
worker on every heartbeat; there is no active-command list or worker-instance
epoch. A worker restart, a lost `NextCommand` response, or a shutdown between
claim and lane write leaves the row `Running`; the new worker renews it forever.
The server waiter waits its full timeout while the old executor may still run.

**Fix:** send worker instance id + active command ids in the heartbeat, extend
only those; fail prior-instance rows; drain/complete on graceful stop.

### W2. Pending commands have no deadline or owner

`EnqueueAndWaitAsync` inserts `Pending` with `CreatedAt` only; the deadline is an
in-memory waiter variable. `NextAsync` claims any `Pending` row. A server restart
or failed cleanup leaves a command that executes later, including non-idempotent
`git.merge`, `git.resetToCommit`, `git.remove`, `opencode.prompt`.

**Fix:** persist absolute `ExpiresAt` and owner/attempt; claim only unexpired;
maintenance fails expired rows.

### W3. Result posting is fire-once

The worker posts the result once; any HTTP error/timeout is swallowed and the
result is lost. A 404 after a lost response looks like rejection. The 25 MB
evidence result makes this likely.

**Fix:** retry 5xx/timeouts with backoff; make completion idempotent (terminal
state returns 2xx); treat 404 as query-terminal; use an outbox for large results.

### W4. Deadline misalignment

Server deadline starts at enqueue; worker deadline at execution. The worker
finishes later by the queue delay and continues after the server has failed the
run. `opencode.prompt` can also have a 5-minute worker floor above a shorter
server timeout.

**Fix:** send absolute `ExpiresAt`; worker cancels at `min(kind, expiresAt - margin)`;
remove/cap the prompt floor.

### W5. Session ownership is process-local

`WorkerOpenCodeRouter` keeps session→worker and session kind in memory; after an
app restart it falls back to DB `Runs.OpenCodeSessionId` (not chat sessions) and
then to local OpenCode. Worker-backed chats break or talk to a different checkout;
review/chat lane markers are lost.

**Fix:** persist worker id + session kind with the chat/review/run session; use
the project default worker for no-run chats.

### W6. Chat read-only guard bypass

The guard builds `WorktreeHandle(worktreePath, "", "")` without `WorkerId`, so it
checks the app container for a worker-local path. Both checks return null and the
guard treats that as no violation. Every worker-backed remediation chat silently
loses the read-only guarantee.

**Fix:** pass the run's worker id; fail closed when the same checkout cannot be
inspected.

### W7. Project deletion rejects worker worktrees

The lifecycle validates `Run.WorktreePath` with server `Path.GetFullPath` and the
server worktree root; Windows/UNC worker paths fail `InvalidWorktreePath` before
any cleanup. Deleting/cleaning a worker-backed project is blocked.

**Fix:** skip server path validation when `WorkerId != null`; let the worker's
`git.remove` validate its own path.

### W8. Heartbeat above 180 s looks offline

Settings allow up to 3600 s, but the online window is fixed at 180 s. A healthy
worker with a 300 s heartbeat is offline, new commands are rejected, running
commands are failed, and the UI shows offline.

**Fix:** cap the setting or derive the window as `max(180s, 3×heartbeat)` and use
it consistently; return the enforced max.

### S1. Task budget stops the whole project

The post-run task-budget path calls `StopAsync(Project, BudgetExhausted)`. The
claim-time path does not. One task's own cap blocks every other task; the project
stop gate only evaluates project/daily spend.

**Fix:** carry the scope; stop only for project/daily. Update the test that codifies
the current behavior.

### S2. Long pool pass blocks recovery and signals

`SupervisorWorker` is sequential: recovery, watchdog, keep-alive and control
signals run only after `RunPoolOnceAsync` returns, which waits for all pipelines.
A 30-minute run means no recovery for 30 minutes.

**Fix:** move recovery and the attempt watchdog to a hosted timer; process control
signals independently; or drive recovery/signals from the wait loop.

### S3. Pool refill fix is partial

The fix keeps a project eligible while a builder is in flight, but `wakeBudget=32`
caps probes and the wait only polls roster capacity. Work arriving after the burst
is invisible. A long review pipeline also does not count as a builder for the
refill decision.

**Fix:** during the wait, poll the queue for claimable work and return to refill;
do not key the decision only on `IsBuilder`; add a test for work after 32 probes.

### G2/G3. Gate starvation and image pin

`gate-when-idle.sh` skips before the gate's drain can run; a busy app never
deploys. The stack `.env` has no `ATRIUM_APP_IMAGE`; `:dev` is old `daf3c31`,
while the running container is new `8c111408`. A manual `up -d` or Komodo deploy
reverts. We observed both the 30-minute deferral and the revert.

**Fix:** let the gate drain (it already supports active work) or run a bounded
drain-first path; pin the digest in `.env` after deploy (or use an immutable tag
and make the gate update it); reconcile gate state.

### G8. Prune permission denied

23 `git.remove` failures in 24 h: `Permission denied`, because an OpenCode session
(or its worktree directory) still holds the tree. The task is merged but the
worktree leaks; the next review can hit a dirty/missing checkout.

**Fix:** close/interrupt the run/reviewer session before prune, retry with backoff,
or mark the worktree unsafe and recreate.

## 4. Medium and low findings

All findings in the tables above are real enough to track. The highest-value
medium items not detailed:

- **S4/S6/S5** keep-alive, NoProgress and LeaseExpired predicates: they churn
  loops, defeat deadline/no-progress, and stop the project on infrastructure
  failures. Fix the predicates together.
- **S7/S9** inline review holds a builder slot and reviewer cost is invisible to
  budgets.
- **S8/S12/S14** fallback overcommit, pre-lock claim timestamps, `ActiveRunExists`
  spending an agent attempt.
- **S13** capacity trim gives slots to paused/stopped projects.
- **R3** integration merge becomes `StaleCommit`; persist the integration tip and
  accept an ancestor tip when the reviewed commit is an ancestor.
- **R4/S25** reviewer configuration errors burn builder attempts; classify them as
  a typed configuration/human block.
- **R5** orchestrator success/delegation crash window; make it one transaction or
  requeue as infrastructure when the Succeeded run has no commit.
- **R6** verify-before-commit; commit first or fail on post-verify dirt.
- **R7/S10** duplicate reviewer; add a durable review attempt/claim and a unique
  decision index.
- **R8** autonomy session terminal-state guard.
- **R9/S8** `ClaimedAgentId` mismatch; update on fallback or derive from runs.
- **R10** graceful shutdown should be infrastructure/recovery, not `Unexpected`.
- **R11** order review candidates and block corrupt payloads.
- **A3-A11** drain deadline, platform-maintenance gate, actor attribution, machine
  admin, MCP capacity, CSRF, Idle/blocked, stale toggle, boost actor.
- **W9-W17** command recovery concurrency, lane starvation, intake worker
  mismatch, revocation, evidence size/retention, path mapping edge, session
  directory, repeated-merge guard, heartbeat/capacity race.

## 5. Already fixed or known

- **GPU capacity formula**: removed; API-model sessions are CPU/RAM bound. Live
  worker reports 12/12.
- **Supervisor pool project exclusion on NoWork**: fixed in
  `fix/supervisor-pool-refill` (`8bf7cff`); full suite 2131/2131. The audit's S3
  says the fix is partial (post-burst work), so a follow-up is needed before
  calling the long-run starvation solved.
- **Maintenance key drift** and **stale deployed `atrium-maintenance.sh`**:
  fixed on Holly; app/gate status returns 200. Add a single-source check.
- **W13 evidence transport and retention**: the completion route accepts 64 MiB so a 25 MiB
  capture (~33 MiB base64) fits, the worker client keeps a five-minute post budget, 413 maps to
  a typed `TooLarge` outcome, completed capture rows are compacted to a short summary, terminal
  non-live receipts age out after seven days, and project deletion removes terminal evidence
  receipts for the project's runs.
- **A7 MCP loop capacity**: `atrium_get_loop` now reports the rendered project's roster
  capacity as `projectCapacity`, derived from the same `ProjectRoleCapacity` read as the loop
  panel and `/api/loop`. `poolCapacity` names the process-wide supervisor pool, and the legacy
  `maxConcurrentRuns` field keeps its old pool value for existing clients.
- **Image pin/revert**: not fixed; the running app is on the new digest, but the
  stack `.env` is unpinned. This is the top operational risk.
- **Gate idle wrapper/double cron**: not fixed; reported in G1/G2.

## 6. Test gaps

The audits identified high-value regression tests that do not exist today:

- Two concurrent decisions on one run (R1).
- Drain while an autonomous/human merge is blocked (R2/A2) and a drain with a
  stopped/paused Review task (S22).
- `wait:false` + polling, cancelled waiter, retried drain after a stranded row
  (A1/A3).
- Worker restart with `Running` commands; pending command expiry; completion
  retry; deadline alignment; revocation; full lane queue (W1-W4, W10, W12).
- Worker session ownership across app restart; chat guard worker path; project
  deletion with a worker worktree (W5-W7).
- Heartbeat >180 s (W8).
- Task-budget block leaves the loop Running (S1).
- Recovery runs during a gated long pool pass (S2); work after the probe burst
  (S3); dependency/scope keep-alive churn and archived projects (S4); LeaseExpired
  repeated failure (S5); NoProgress with unstaffed/worker/dependency work (S6).
- Long review does not hold a builder slot (S7); reviewer cost in budgets (S9);
  duplicate reviewer (S10/R7); fallback overcommit (S8); claim lease under lock
  contention (S12); capacity trim with paused projects (S13); ActiveRunExists
  attempt accounting (S14).
- Integration retry after an integration commit (R3); reviewer config errors
  (R4); orchestrator crash window (R5); verify side effects (R6); autonomy
  terminal session (R8); ClaimedAgentId after fallback (R9); shutdown cancel
  (R10); corrupt review payload/order (R11).
- Machine read decision (A6); CSRF metadata (A8); Idle while
  blocked (A9); stale review toggle (A10); boost actor (A11).

## 7. Recommended fix order

1. **Decision integrity:** R1/S28 durable decision claim before merge; run
   id/attempt CAS; unique decision index. Add the concurrency test.
2. **Deploy safety:** A1 drain reaper/reconcile; A2/R2 count in-flight merge,
   decision and worker commands; A3 renew a joined drain deadline. Then the gate
   G2/G3: drain-first or bounded busy policy, pin the digest, fix the duplicate
   cron and state reconciliation.
3. **Worker command lifecycle:** W1 active command IDs/instance epoch; W2 persisted
   `ExpiresAt`/owner; W3 completion retry/idempotency; W4 absolute deadlines;
   W12 revocation; W10 lane backpressure. These are the most likely causes of
   silent stalls and duplicate work.
4. **Supervisor throughput/recovery:** S1 task-budget scope; S2 separate recovery
   and watchdog timers; S3 queue polling during the wait; S4/S6 keep-alive and
   NoProgress predicates; S5 LeaseExpired infrastructure.
5. **Review/merge correctness:** R3 integration tip; R4/S25 config failures; R5
   orchestrator transaction; R6 verify-before-commit; R7/S10 reviewer claim/cost.
6. **Worker paths/sessions:** W5-W8, project deletion, heartbeat window.
7. **Low/API:** A5-A11, W13-W17, S11-S24.

Do not widen auto-retry or capacity limits before the decision/drain/worker
lifecycle fences are in place; otherwise the audit's crash windows become easier
to hit.

## 8. Live evidence sample (2026-12-09)

- `WorkerCommands`: 11,659 Completed, 804 Failed, 1 Pending, 4 Running.
- Failed in 24 h: 23× `git.remove` `Permission denied`; 21× `opencode.stats`
  worker unavailable; 14× `opencode.stats` timeout; 11× `opencode.wait` server
  stopped waiting; 10× `opencode.live` 8 s timeout; several `git.commitAll`
  `NothingToCommit` (expected for empty tasks).
- App image: running `8c111408` digest `ed88…`; local `:dev` tag still
  `daf3c31` (G3).
- Gate log: duplicate lines every 5 min (G1), idle skips for 30+ min (G2),
  `status=failed` after the manual deploy (G4).
