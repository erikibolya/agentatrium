# Autonomy

Autonomy sessions are durable occurrences of an autonomy schedule. A session owns one proposal,
the tasks it creates and the reports written about it. This document is the contract for the
`autonomy-report/v1` schema; the implementation lives in
`src/AgentAtrium.Core/Autonomy/AutonomyReportModels.cs`,
`src/AgentAtrium.Infrastructure/Autonomy/AutonomyReportService.cs` and the report endpoints.

## Report lifecycle

A report is generated from persisted session, task, run, reviewer and evidence rows only.

- **End of window.** When a session reaches the end of its window, generation is idempotent: a
  repeated generation with the same inputs returns the existing version and hash.
- **Automatic sweep.** `AutonomyReportWindowService` runs at startup and then every 30 seconds,
  finds sessions whose `EndedAt` has passed and that have no `window_end` version yet, and calls
  `GenerateAtWindowEndAsync`. An earlier on-demand version does not suppress the window-end
  report: a `window_end` version is appended even when the content is unchanged, so the report
  records that the window closed and captures any state change since the on-demand snapshot. Once
  a `window_end` version exists the sweep leaves the session alone; changes after that are only
  captured by an explicit regeneration. The future autonomy runner must call the same method as
  soon as it ends a session; the sweep is the safety net so a session nobody reads is still
  reported.
- **On demand.** `POST /api/autonomy/sessions/{id}/report/regenerate` creates a report before the
  window ends. An explicit regeneration always appends a new version; unchanged inputs keep the
  same content hash.
- The generated time is stored in the payload but excluded from the content hash. The hash covers
  everything else in the payload, so the same inputs always produce the same hash.
- One `AutonomyReports` row is written per version. `(SessionId, Version)` is unique, so a racing
  writer can never overwrite an existing version. The service retries with the next version and
  reports a conflict only after repeated races.
- A stored row is returned only when its payload is a valid `autonomy-report/v1` payload for that
  row's session. A legacy row carrying the migration's `{}` default is rejected with
  `report_invalid` instead of being shown as an empty report; regenerate it to write a valid
  version.

The window is `StartedAt ?? ScheduledFor` to `EndedAt`. If the session has not ended and it belongs
to a recurring schedule, the end is the next resolved occurrence; a bounded schedule falls back to
its `EndAt`. A session with no resolvable end is not ready at window end and can still be reported
on demand.

## Schema: `autonomy-report/v1`

`GET /api/autonomy/sessions/{id}/report` returns the persisted row metadata and the payload:

```json
{
  "id": "9f0c…",
  "sessionId": "8b2e…",
  "version": 1,
  "contentHash": "sha256 lowercase hex",
  "trigger": "window_end",
  "report": {
    "schema": "autonomy-report/v1",
    "sessionId": "8b2e…",
    "window": {
      "start": "2026-12-05T11:00:00.0000000+00:00",
      "end": "2026-12-06T12:00:00.0000000+00:00"
    },
    "schedule": {
      "scheduleId": "aa31…",
      "name": "nightly",
      "recurrence": "daily",
      "cadence": "daily",
      "timeZone": "Europe/Prague",
      "startAt": "2026-12-05T11:00:00.0000000+00:00",
      "endAt": "missing",
      "occurrenceKey": "autonomy:aa31…:6390…",
      "scheduledFor": "2026-12-05T11:00:00.0000000+00:00"
    },
    "proposalCount": 1,
    "completedTasks": [
      {
        "taskId": "…",
        "runId": "…",
        "title": "Add the invoice parser",
        "status": "done",
        "branch": "atrium/completed",
        "commit": "0123456…",
        "verifyCommand": "dotnet test AgentAtrium.slnx",
        "verifyExitCode": "0",
        "verifyDurationMs": "1500",
        "stopReason": "missing",
        "stopDetail": "missing",
        "review": {
          "verdict": "approve",
          "summary": "The parser matches the ledger.",
          "findings": [
            {
              "taskId": "…",
              "runId": "…",
              "file": "src/Invoice.cs",
              "line": "42",
              "severity": "nit",
              "message": "Use the shared money formatter."
            }
          ]
        }
      }
    ],
    "blockedTasks": [],
    "review": {
      "verdict": "approve",
      "summary": "The parser matches the ledger.",
      "findings": [
        {
          "taskId": "…",
          "runId": "…",
          "file": "src/Invoice.cs",
          "line": "42",
          "severity": "nit",
          "message": "Use the shared money formatter."
        }
      ]
    },
    "evidence": {
      "status": "present",
      "manifest": [
        {
          "taskId": "…",
          "runId": "…",
          "file": "01-invoice-parser.png",
          "title": "Invoice parser",
          "caption": "Parsed totals are shown after confirmation.",
          "path": "/evidence/…/01-invoice-parser.png"
        }
      ],
      "screenshotPaths": ["/evidence/…/01-invoice-parser.png"]
    },
    "tests": [
      {
        "taskId": "…",
        "runId": "…",
        "command": "dotnet test AgentAtrium.slnx",
        "exitCode": "0",
        "durationMs": "1500",
        "status": "passed"
      }
    ],
    "risk": "low",
    "recommendedDecision": "approve",
    "generatedAt": "2026-12-06T12:00:00.0000000+00:00"
  }
}
```

### Field contract

| Field | Source |
|---|---|
| `window.start` / `window.end` | Session `StartedAt`/`ScheduledFor`, `EndedAt` or the next schedule occurrence |
| `schedule` | The session's schedule and occurrence. For a manual session the schedule id, name, recurrence, cadence, timezone, start and end are `missing`; `occurrenceKey` and `scheduledFor` always come from the session |
| `proposalCount` | Number of persisted proposals for the session |
| `completedTasks` | Tasks with status `Done`, ordered by creation time and id |
| `blockedTasks` | Tasks with status `Blocked`, ordered the same way |
| task `runId` | The latest run (attempt, start, id) of that task |
| task `branch` / `commit` / `verify…` | That run's persisted columns |
| task `review` | The latest `review/v1` approval of that run |
| report `review` | Worst verdict across task reviews (`error` > `reject` > `approve`) |
| `evidence` | Screenshots in the server evidence store for the completed/blocked runs |
| `tests` | One entry per completed/blocked run with a recorded verify command |
| `risk` | Derived: `high` for a blocked task or rejected/errored review, `medium` for missing branch/commit/verify/reviewer/evidence data, `low` when complete, `unknown` when there are no completed or blocked tasks |
| `recommendedDecision` | `approve` for low, `review` for medium, `reject` for high, `hold` for unknown |

### Missing data

A value that was not recorded is always the literal string `missing`. This applies to task run
fields, reviewer verdicts and summaries, schedule fields, window bounds, evidence paths and test
results. The report never fills a gap with a guessed branch, commit, exit code, reviewer verdict or
screenshot. Empty collections are explicit empty arrays, and `evidence.status` is `present` only
when at least one screenshot was read.

### HTTP surface

Both routes are on the existing local/LAN control surface; they have no authentication and must not
be published publicly before the M5 auth boundary.

| Route | Result |
|---|---|
| `GET /api/autonomy/sessions/{id}/report` | Persisted report (200), or generates idempotently when the window has ended (200) |
| `POST /api/autonomy/sessions/{id}/report/regenerate` | New on-demand version (200) |
| Unknown session | 404 `session_not_found` |
| Window not ended and no on-demand report | 409 `report_not_ready` |
| Stored row is not a valid v1 payload for its session | 409 `report_invalid` |
| Repeated version race | 409 `conflict` |

## Build and test

The report service, the end-of-window sweep and the HTTP surface are covered by
`AutonomyReportServiceTests` and `AutonomyApiTests`; the schema columns, the unique version index
and the pre-existing-row renumbering are covered by `AutonomySchemaTests`. See `docs/TESTING.md`
for the feature-to-test rows.
