# Operations metrics and hiring projections

`/metrics` is the operations dashboard. It reads persisted `TaskItems`, `Runs`, `RunEvents`,
`Approvals`, `Agents` and `Roles` rows for one project and never uses synthetic data. The only
write on this surface is the explicit metrics-threshold save on `/settings`.

## Periods and timezone

The page sends the browser's IANA timezone (or `?tz=`) to `MetricsService`. `MetricsPeriodResolver`
resolves every boundary in that zone:

| Preset | Start | End (exclusive) |
|---|---|---|
| Today | local 00:00 today | local 00:00 tomorrow |
| This week | local 00:00 Monday | local 00:00 next Monday |
| This month | local 00:00 on the 1st | local 00:00 on the 1st of the next month |
| Custom | local 00:00 of the first selected day | local 00:00 of the day after the last selected day |

The end is exclusive, so an event exactly at local midnight belongs to one period. DST is handled by
`TimeZoneInfo`: a 23-hour or 25-hour day remains one local day. An unknown timezone falls back to UTC
and the page shows the zone it actually used. `RangeLabel` displays the exact resolved range.

## Counts

- **Created**: `TaskItems.CreatedAt` inside the range.
- **Completed**: `TaskItems.CompletedAt` inside the range (a Done task).
- **Failed / blocked and cancelled**: distinct `task.transitioned` events whose `to` is `Blocked` or
  `Cancelled` inside the range. A blocked row whose latest run ended in the range and has no event is
  included by an explicit fallback; a cancelled row without an event is not counted. Both counts
  are scoped to the selected project **and role**: transition events are read through the task's
  role and intersected with the role-filtered task set, so a role selection never shows another
  role's failures.
- **Reviewer approved**: `Approvals.Kind = "review"` inside the range whose parsed verdict is
  `approve`.
- **Review rejection**: `(reject + error verdicts) ÷ all review verdicts` in the range.
- **Retry rate**: runs started in the range with `Run.Attempt > 1` ÷ all runs started in the range.
  This counts actual re-runs, so it is shown separately from the review rejection rate rather than
  being conflated into one “rejection / retry” label.
- **Completion rate**: `completed ÷ created` (null when nothing was created).
- **Finished success rate**: `completed ÷ (completed + blocked + cancelled)`.

## Durations: work vs queue

- **Total task duration**: `CompletedAt − CreatedAt` for tasks completed in the range. A task that
  waited in Backlog is measured from creation, not from the moment it became Ready.
- **Agent work duration**: sum of `Run.EndedAt − Run.StartedAt` for every run of a task completed in
  the range, then averaged/medianed over those tasks.
- **Average run duration**: runs whose `StartedAt` is inside the range and whose `EndedAt` exists.
- **Queue wait** for a run: `Run.StartedAt` minus the later of
  1. `TaskItems.CreatedAt`,
  2. the previous run's end for the same task, and
  3. the last persisted `task.transitioned` event whose `to` is `Ready` at or before the run start.
  Negative values are clamped to zero. This total wait includes retry backoff.
- **Capacity wait**: the part of that wait interval in which the role already had `agentCount`
  runs active. It is computed by a start/end sweep over the role's runs (an open run is active
  only to "now") and intersecting the saturated intervals with each wait. Retry backoff, and a
  wait while an agent was free, are **not** capacity wait. Only capacity wait feeds the hiring
  trigger.
- **At-capacity waits**: the number of distinct tasks that had a non-zero capacity wait in the
  range.

## Utilization and queue depth

- **Busy time** for a role: run intervals clipped to the **elapsed** part of the range
  (`StartUtc → min(EndUtc, now)`), summed. An open run ends at `now`; a Today/This week/This month
  preset must never count the rest of the future period as busy.
- **Capacity**: `agentCount × elapsed range length`.
- **Utilization**: `busy ÷ capacity × 100`, null when the role has no agents or no time has
  elapsed. Idle is `capacity − busy`, never negative.
- **Current queue depth**: `Ready` tasks with `AgentAttempts < MaxAttempts` for the role.
- **Queue-depth trend**: for each bucket end, replay persisted `task.transitioned` events for each
  task and count rows whose status was `Ready`. Buckets that have not started yet are omitted and
  the current bucket is measured to `now`, so today's queue is not repeated into the future. Rows
  without transition evidence use their current queued state, which is documented on the page.
  This is a reconstruction, not a second source of truth.
- **Queue-wait trend**: the average total queue wait of runs that started in each bucket. A bucket
  with no run start has no defined average, so it is rendered as a **gap** (the line breaks) and
  the accessible table says `No runs started`; it is never plotted as zero. A completed count of
  zero, by contrast, is a real zero and stays on the baseline.

## Cost

- **Cost in period**: sum of `Run.CostUsd` for runs whose `StartedAt` is inside the range.
- **Cost per completed task**: period cost ÷ completed tasks in the same range. It is `—` when
  nothing completed; dividing by runs instead would put a per-run figure under a per-completion
  label.
- **Role cost per completed task**: the role's period cost ÷ the role's completed tasks, with the
  same `—` rule.
- The hiring lookback uses the same rule over the lookback window, so a role with runs but no
  completed task shows `—` for `Cost / completed`.

## Hiring recommendation — never a default prompt

`MetricsSettings` (one global row, defaults shown) controls the evidence:

| Setting | Default | Meaning |
|---|---|---|
| `MinCompletedTasks` | 8 | Minimum completed sample in the lookback |
| `LookbackDays` | 28 | Window for demand, utilization and cost |
| `SustainedWindowDays` | 7 | Overloaded days required inside the lookback |
| `UtilizationThresholdPercent` | 85 | Busy ÷ capacity that counts as overloaded |
| `QueueWaitThresholdMinutes` | 20 | Average **capacity** wait that counts as overloaded |
| `ExtraAgents` | 1 | Agents proposed by a justified hire |
| `AgentCostPerPeriodUsd` | 0 | Fixed cost of one extra agent per period for break-even; 0 means no fixed spend to recover |
| `ValuePerCompletedTaskUsd` | 0 | Assumed value of one completed task; without it break-even says “not modelled” |

The pure `HiringRecommendationCalculator` decides in this order:

1. **No work** (0 completed, 0 runs, 0 current backlog) → `No hire needed`.
2. **Sample below `MinCompletedTasks`** → `Not enough data`.
3. **No sustained overload** (fewer overloaded days than `SustainedWindowDays`, or neither the
   utilization nor the **capacity-wait** threshold is exceeded over the lookback) → `No hire
   needed`. A high average total wait caused only by retry backoff or a free-agent gap never
   recommends a hire.
4. **Role has queued work but no agent at all** → `Hire` (there is nothing that can run the
   queue, so this is unambiguous capacity evidence and does not need the utilization series).
5. **Projected benefit is zero** (observed demand is already satisfied and the current backlog is
   zero, so the capped projection cannot gain throughput) → `No hire needed`. This also covers an
   agentless role with an empty queue: agents that were removed after finishing the lookback work
   left only past completions, not unsatisfied demand, so hiring would add cost for 0 % gain. A
   busy role with no queue is not by itself a reason to hire.
6. Otherwise → `Hire`, with projection, assumptions, confidence and cost.

A day is overloaded when at least one run started that day and either its utilization is at or above
the utilization threshold or its average **capacity wait** is at or above the wait threshold. The
current day's utilization is divided by the elapsed part of the day, not a full 24 hours. An
overloaded day with no runs is not counted. Overload alone is not enough: if the capped projection
yields no extra throughput (no backlog and demand already satisfied), the card returns `No hire
needed` with the zero benefit stated, rather than prompting a hire.

Projection formulas:

```
currentThroughput        = completedLookback × periodDays ÷ lookbackDays
demandThroughput         = (completedLookback + currentBacklog) × periodDays ÷ lookbackDays
capacityScaled           = currentThroughput × (agents + extraAgents) ÷ agents   (agents > 0)
capacityScaled           = demandThroughput                                       (agents = 0)
projectedThroughput      = max(currentThroughput, min(demandThroughput, capacityScaled))
throughputGainPercent    = (projectedThroughput − currentThroughput) ÷ currentThroughput × 100
currentDrainDays         = currentBacklog ÷ (currentThroughput ÷ periodDays)
projectedDrainDays       = currentBacklog ÷ (projectedThroughput ÷ periodDays)
extraVariableCost        = (projectedThroughput − currentThroughput) × observedCostPerCompletedTask
extraFixedCost           = extraAgents × AgentCostPerPeriodUsd
extraCostPerPeriod       = extraVariableCost + extraFixedCost
projectedPeriodCost      = currentPeriodCost + extraCostPerPeriod
netValuePerExtraTask     = ValuePerCompletedTaskUsd − observedCostPerCompletedTask
breakEvenExtraTasks      = extraFixedCost ÷ netValuePerExtraTask      (only when both are > 0)
breakEvenPaybackPeriods  = breakEvenExtraTasks ÷ (projectedThroughput − currentThroughput)
breakEvenReached         = (projectedThroughput − currentThroughput) ≥ breakEvenExtraTasks
```

Break-even is a real cost/value calculation, not the projected gain renamed. The fixed added spend
(the configured per-agent cost) is recovered by the net value of each extra completion (configured
task value minus observed variable run cost). When `ValuePerCompletedTaskUsd` is 0 the card says
“Not modelled — set a task value and per-agent cost in settings”; when the value does not exceed
the observed variable cost it says “Not achievable”. Neither case invents a number.

Assumptions, shown in every card:

- linear capacity scaling at the same task mix, capped by observed demand;
- variable cost is the observed average per completed task from persisted `Run.CostUsd`; fixed
  agent cost and task value are explicit settings, not guesses;
- utilization is run time ÷ agent capacity over the elapsed window, so an open run stops at now;
- capacity wait is the saturated slice of Ready/previous-run-end → run start; retry backoff is
  excluded from the hire trigger;
- the project budget check compares project spend to date + projected period cost with
  `Project.BudgetUsd`.

Confidence: High when the sample is at least twice the minimum, overloaded days exceed the sustained
window by two and utilization is at least the threshold + 10 points; Medium when the sample and
sustained window pass; otherwise the card is not a hire.

A justified card links to `/settings/{projectId}?hireRole={roleId}`; the settings page opens the
add-agent form with that role preselected. `No hire needed` and `Not enough data` cards carry no
hire link.

## Indexes

Migration `AddMetricsDashboard` adds `ix_tasks_project_created`,
`ix_tasks_project_completed` (partial), `ix_runs_started_ended` and `ix_approvals_kind_created`, plus
the `MetricsSettings` table. Migration `AddMetricsHiringEconomics` adds the two decimal break-even
settings with a default of 0. The service still projects one project's rows once and aggregates in
memory, which is appropriate for the single-team scale; the indexes keep the range filters cheap.

## Tests

- `tests/AgentAtrium.Tests/Metrics/MetricsPeriodTests.cs` — today/week/month/custom boundaries,
  DST, Windows and IANA zone ids, inversion, weekly buckets.
- `tests/AgentAtrium.Tests/Metrics/MetricsStatisticsTests.cs` — average, median, utilization,
  overlap, formatting.
- `tests/AgentAtrium.Tests/Metrics/HiringRecommendationTests.cs` — no-work, low-sample,
  sufficient-capacity, non-sustained, sustained hire, zero-capacity-wait with high retry wait,
  zero-benefit no-hire, demand cap, no-agent role with a queue, an agentless role whose agents
  were removed with no backlog (regression: no false hire at 0 % gain), budget overrun,
  real break-even,
  “not modelled” without a value assumption, and no per-completion cost when nothing completed.
- `tests/AgentAtrium.Tests/Database/MetricsServiceTests.cs` — real PostgreSQL counts, period math,
  range-scoped blocked/cancelled counts, role-scoped blocked/cancelled counts across two roles,
  total vs agent work vs queue wait, retry rate, queue-wait gaps for
  buckets without runs, per-role utilization, undefined cost per completion, open run clipped to
  now, future buckets omitted, capacity-wait hire vs retry-backoff no-hire, a seven-day sustained
  default-window hire, empty project, settings defaults/validation.
- `tests/AgentAtrium.Tests/Web/MetricsPageRenderingTests.cs` — page, navigation, filters, the
  retry-rate and finished-success cards, role-filter interaction that re-reads with the role id and
  re-renders role-scoped failure counts, cards, role table including at-capacity wait, accessible
  charts and queue-wait gaps, stale-read wording, hire/no-hire text and the Hire link.
- `tests/AgentAtrium.Tests/Web/ProjectSettingsServiceTests.cs` — threshold save through the real
  form, the economics settings and the `hireRole` preselection with the add-agent form opened.

## Design Studio metrics (D5)

The Design list also shows a small design-specific strip derived from persisted rows, not from
`RunEvent` payloads:

- **Approved / studies**: `DesignStudies.Status = Approved` out of all studies in the project.
- **Average cycle**: `ApprovedAt − CreatedAt` for approved studies, in hours.
- **Average rounds**: `Round` for approved studies.
- **Design cost**: `Run.CostUsd + Run.ReviewCostUsd` for runs whose task is
  `TaskKind.DesignStudy`. The reviewer column is separate from the builder column, so the sum does
  not double count.
- **Live previews**: `DesignPreviewSessions` that are `Ready` and inside their TTL.

The design lifecycle events are `design.preview_started`, `design.preview_stopped` (with a
`reason`, for example `preview_expired`) and `design.knowledge_proposed` (with the proposed
document id and status). They use the same run event sink as `design.approved`; the session row
and the knowledge document remain the durable evidence. See
[`DESIGN_PREVIEW.md`](DESIGN_PREVIEW.md) for the full D5 contract.
