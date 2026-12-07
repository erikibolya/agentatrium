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
  included by an explicit fallback; a cancelled row without an event is not counted.
- **Reviewer approved**: `Approvals.Kind = "review"` inside the range whose parsed verdict is
  `approve`.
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
  Negative values are clamped to zero. Retry backoff is included; it is **not** separated from a
  wait caused by role capacity. The limitation is shown on the page.
- **At-capacity waits**: a run whose queue wait is at least the configured wait threshold and whose
  role already had `agentCount` other runs active at the run start.

## Utilization and queue depth

- **Busy time** for a role: run intervals clipped to the selected range, summed.
- **Capacity**: `agentCount × range length`.
- **Utilization**: `busy ÷ capacity × 100`, null when the role has no agents.
- **Current queue depth**: `Ready` tasks with `Attempts < MaxAttempts` for the role.
- **Queue-depth trend**: for each bucket end, replay persisted `task.transitioned` events for each
  task and count rows whose status was `Ready`. Rows without transition evidence use their current
  queued state, which is documented on the page. This is a reconstruction, not a second source of
  truth.

## Cost

- **Cost in period**: sum of `Run.CostUsd` for runs whose `StartedAt` is inside the range.
- **Cost per completed task**: period cost ÷ completed tasks in the same range.
- **Role cost per completed task**: the role's period cost ÷ the role's completed tasks.
- The hiring lookback uses the same rule over the lookback window.

## Hiring recommendation — never a default prompt

`MetricsSettings` (one global row, defaults shown) controls the evidence:

| Setting | Default | Meaning |
|---|---|---|
| `MinCompletedTasks` | 8 | Minimum completed sample in the lookback |
| `LookbackDays` | 28 | Window for demand, utilization and cost |
| `SustainedWindowDays` | 7 | Overloaded days required inside the lookback |
| `UtilizationThresholdPercent` | 85 | Busy ÷ capacity that counts as overloaded |
| `QueueWaitThresholdMinutes` | 20 | Average queue wait that counts as overloaded |
| `ExtraAgents` | 1 | Agents proposed by a justified hire |

The pure `HiringRecommendationCalculator` decides in this order:

1. **No work** (0 completed, 0 runs, 0 current backlog) → `No hire needed`.
2. **Sample below `MinCompletedTasks`** → `Not enough data`.
3. **No sustained overload** (fewer overloaded days than `SustainedWindowDays`, or neither the
   utilization nor the wait threshold is exceeded over the lookback) → `No hire needed`.
4. **Role has work but no agent at all** → `Hire` (unambiguous capacity evidence).
5. **Projected benefit is zero** (the role has agents, but observed demand is already satisfied
   and the current backlog is zero, so the capped projection cannot gain throughput) →
   `No hire needed`. A busy role with no queue is not by itself a reason to hire.
6. Otherwise → `Hire`, with projection, assumptions, confidence and cost.

A day is overloaded when at least one run started that day and either its utilization is at or above
the utilization threshold or its average queue wait is at or above the wait threshold. An overloaded
day with no runs is not counted. Overload alone is not enough: if the capped projection yields no
extra throughput (no backlog and demand already satisfied), the card returns `No hire needed` with
the zero benefit stated, rather than prompting a hire.

Projection formulas:

```
currentThroughput        = completedLookback × periodDays ÷ lookbackDays
demandThroughput         = (completedLookback + currentBacklog) × periodDays ÷ lookbackDays
capacityScaled           = currentThroughput × (agents + extraAgents) ÷ agents
projectedThroughput      = max(currentThroughput, min(demandThroughput, capacityScaled))
throughputGainPercent    = (projectedThroughput − currentThroughput) ÷ currentThroughput × 100
currentDrainDays         = currentBacklog ÷ (currentThroughput ÷ periodDays)
projectedDrainDays       = currentBacklog ÷ (projectedThroughput ÷ periodDays)
extraCostPerPeriod       = (projectedThroughput − currentThroughput) × observedCostPerCompletedTask
projectedPeriodCost      = currentPeriodCost + extraCostPerPeriod
breakEvenExtraTasks      = ceil(projectedThroughput − currentThroughput)
```

Assumptions, shown in every card:

- linear capacity scaling at the same task mix, capped by observed demand;
- cost is the observed average per completed task from persisted `Run.CostUsd`; no fixed
  subscription or per-agent overhead is modelled, so added spend is variable and break-even is a
  task count;
- utilization is run time ÷ agent capacity; queue wait is Ready/previous-run-end → run start, with
  retry backoff included;
- the project budget check compares project spend to date + projected period cost with
  `Project.BudgetUsd`.

Confidence: High when the sample is at least twice the minimum, overloaded days exceed the sustained
window by two and utilization is at least the threshold + 10 points; Medium when the sample and
sustained window pass; otherwise the card is not a hire.

A justified card links to `/settings/{projectId}?hireRole={roleId}`; the settings page preselects
that role on the add-agent form. `No hire needed` and `Not enough data` cards carry no hire link.

## Indexes

Migration `AddMetricsDashboard` adds `ix_tasks_project_created`,
`ix_tasks_project_completed` (partial), `ix_runs_started_ended` and `ix_approvals_kind_created`, plus
the `MetricsSettings` table. The service still projects one project's rows once and aggregates in
memory, which is appropriate for the single-team scale; the indexes keep the range filters cheap.

## Tests

- `tests/AgentAtrium.Tests/Metrics/MetricsPeriodTests.cs` — today/week/month/custom boundaries,
  DST, Windows and IANA zone ids, inversion, weekly buckets.
- `tests/AgentAtrium.Tests/Metrics/MetricsStatisticsTests.cs` — average, median, utilization,
  overlap, formatting.
- `tests/AgentAtrium.Tests/Metrics/HiringRecommendationTests.cs` — no-work, low-sample,
  sufficient-capacity, non-sustained, sustained hire, zero-benefit no-hire, demand cap, no-agent
  role, budget overrun.
- `tests/AgentAtrium.Tests/Database/MetricsServiceTests.cs` — real PostgreSQL counts, period math,
  range-scoped blocked/cancelled counts, total vs agent work vs queue wait, per-role utilization,
  hire/no-hire/low-sample, empty project, settings defaults/validation.
- `tests/AgentAtrium.Tests/Web/MetricsPageRenderingTests.cs` — page, navigation, filters, cards,
  role table, accessible charts, hire/no-hire text and the Hire link.
- `tests/AgentAtrium.Tests/Web/ProjectSettingsServiceTests.cs` — threshold save through the real
  form and the `hireRole` preselection.
