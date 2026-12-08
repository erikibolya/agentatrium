# Verification: office layout, approval desk, status rings and click targets

Read-only verification of the delivered office against
[docs/OFFICE_LAYOUT.md](../../OFFICE_LAYOUT.md) at `dev` commit `80749be`. The delivered approval
desk, per-state rings and layered hit targets were already in `dev`; this task adds independent
regression tests and this report, and changes no production code.

The task worktree started at `03d045f` (before the approval desk landed). It was fast-forwarded to
`dev` (`80749be`) so the verification ran against the delivered office. No merge commit, push,
rebase, tag or shared-branch change was made.

## Verdict

The delivered office satisfies the layout contract in the areas verified here:

- six seeded agent desks at the documented origins, plus the meeting room and the approval desk;
- 0/1/6/7/8/12 agents render exactly one desk per agent and no empty seat;
- the approval desk counts only persisted `Review` tasks (0 and 3), stays at its documented slot,
  and a paused snapshot keeps the last-good count without claiming live;
- every `AgentState` has a documented ring/label/glyph and a persisted label/pose in the DOM, with
  the seven rows hard-coded from `OFFICE_LAYOUT.md` 4.2 rather than read back from a helper;
- desk, plaque, bubble and approval hits resolve to the documented id, same-layer targets do not
  overlap, the meeting room has no target, and a selection bubble that would cover the approval
  desk is suppressed;
- the meeting room's documented `(1040, 128, 400, 292)` field is asserted directly, together with
  the hard-coded furniture and label the canvas renderer actually draws;
- no meeting state, meeting count, attendee list or approve/reject decision is invented.

One minor copy drift is recorded under “Findings and limits” below.

## Environment

- `.NET SDK 10.0.403`, `net10.0`
- Node `v20.11.1`, npm `10.2.4`
- Docker `29.9.2` (the full database suite was green)
- Worktree `D:\dev\AgentAtrium\.atrium\worktrees\3c9592fe38784ac6963433914a7d9b24`
- Delivered `HEAD`: `80749be` (`chore: merge reviewed run atrium/01a24abde78e7d5f9e83a6b73527a5`)
- Pre-change fence: `03d045f`

## 1. Build and full test suite

```
$ dotnet build AgentAtrium.slnx
...
    16 upozornění
    Počet chyb: 0

Uplynulý čas 00:00:05.00
```

Exit code `0`. The warnings are the existing `NU1900` private-feed warning and the existing
`EF1002` test SQL warnings; there are no compile errors.

```
$ dotnet test AgentAtrium.slnx --no-build --nologo
...
Úspěšné!    - Neúspěšné:     0, Úspěšné:  1350, Přeskočeno:     0, Celkem:  1350, Doba trvání: 4 m 50 s - AgentAtrium.Tests.dll (net10.0)
```

Exit code `0`.

```
$ dotnet test tests/AgentAtrium.Tests/AgentAtrium.Tests.csproj --no-build --nologo \
    --filter "FullyQualifiedName~OfficeLayoutContractTests|FullyQualifiedName~ApprovalDeskRegressionTests"
...
Úspěšné!    - Neúspěšné:     0, Úspěšné:    20, Přeskočeno:     0, Celkem:    20, Doba trvání: 186 ms - AgentAtrium.Tests.dll (net10.0)
```

The 20 cases are the new tests in `OfficeLayoutContractTests` and `ApprovalDeskRegressionTests`.

## 2. Web build and browser geometry tests

```
$ npm run build --prefix web
> agentatrium-web@0.1.0 build
> npm run build:css && npm run build:js
...
  ..\src\AgentAtrium.Web\wwwroot\js\office-pixel.js  626.3kb
Done in 155ms
```

Exit code `0`. The local Tailwind version regenerated `src/AgentAtrium.Web/wwwroot/app.css`; the
committed generated CSS was restored afterwards so the verification leaves no production diff.

```
$ npm test --prefix web
...
1..25
# tests 25
# suites 0
# pass 25
# fail 0
# cancelled 0
# skipped 0
# todo 0
```

Exit code `0`. The 25 cases include eight new `independent verification: …` geometry tests that
state the documented absolute rectangles, same-layer non-overlap, layered hit resolution, the
hard-coded seven-state ring table, the drawn meeting-room furniture, the non-clickable meeting room
and the no-invented-state rule.

## 3. What the tests assert

### .NET rendered DOM and canvas payload

| Test | Assertion |
|---|---|
| `OfficeLayoutContractTests.SixSeededDesks_MatchTheDocumentedSlotRectangles` | Reads the documented geometry constants from `web/src/office-geometry.ts`, recomputes the six origins (`52.5/397.5/742.5/1087.5` at `430`, `52.5/397.5` at `540`, cell `300 x 108`, gap `45`, row step `110`, four columns), and asserts the rendered roster's `data-seat`, `data-row` and `data-column` for all six desks. Also asserts the approval row and no `OPEN DESK`. |
| `AdditionalAgents_FillOnlyTheNextGeneratedSlot` | 6/7/8/12 agents produce exactly that many seats; the last generated seat is 5/6/7/11 in row 1/1/1/2; the approval row exists once; no empty desk is drawn. |
| `ZeroAndOneAgent_RenderOnlyThatManyDesksNextToTheMeetingRoomAndApprovalDesk` | 0 and 1 agents render exactly 0/1 desks, one seat at `(0, 0)` for the single agent, the meeting payload stays decoration-only, the approval row exists once and no empty desk is drawn. |
| `ApprovalDesk_IsNotAnAgentDeskAndDoesNotChangeTheDeskInvariant` | `OfficeFloor.BuildDesks` equals the roster at 6 and 12 agents; the approval row is `data-kind="approval"` and has no agent id, desk index, state, pose or `office-desk` id. |
| `ApprovalDesk_CountsOnlyPersistedReviewTasks_AtZeroAndThree` | With six agents all in `WaitingForApproval`, 0 review tasks render `No tasks in review.` and 3 render `3 in review`; the count equals exactly `Tasks.Count(Status == Review)` and the payload count/copy match the DOM. |
| `ApprovalDesk_PausedSnapshot_KeepsTheLastGoodCountWithoutALiveClaim` | A live snapshot with 3 review tasks, then a paused update, keeps `3`, sets `data-paused="true"` and the paused copy with the last-good time, and never renders `data-live="live"`. |
| `EveryAgentState_RendersItsDocumentedLabelPoseAndRing` | The seven rows of `OFFICE_LAYOUT.md` 4.2 are hard-coded in the test (colour, shape/width/alpha fragments, chip label, glyph, pose). Seven agents, one per state, render the persisted state, the documented pose, the documented chip label and a ring legend row whose `data-ring-glyph`, `border-color`, uppercase label and shape/motion text match the hard-coded row; labels and glyphs are distinct, so state is never colour-only. |
| `MeetingRoom_IsDecorationWithTheExactCopyAndNoMeetingOrApprovalState` | `OfficeFloor.MeetingRoom` is decoration-only, the exact accessible sentence and room legend are rendered, the payload has no meeting count/attendees/active state, no desk is the meeting room, and no state is `Meeting`. |
| `MeetingRoom_FieldAndDrawnFurniture_MatchTheDocumentedCoordinates` | The `MEETING_ROOM` source literal is exactly `(1040, 128, 400, 292)`, and the renderer source draws the whiteboard, meeting table and both plants at the documented literals, all inside the room field, plus the `MEETING · DECORATION` label at `(1262, 140)`; the desk field starts below the room. |

### Approval-desk regression fence

`ApprovalDeskRegressionTests` uses only the component/snapshot APIs that existed before the
approval desk, so it compiles on the pre-change code and fails on the missing rendered row/count:

- `RenderedOffice_ShowsTheApprovalDeskWithOnlyThePersistedReviewCount` (0 and 3);
- `PausedRefresh_KeepsTheLastGoodReviewCountAndNeverClaimsLive`;
- `SixSeededDesks_RenderInTheDocumentedSeatOrderWithTheMeetingRoomAndApprovalDesk`;
- `ApprovalDesk_DoesNotInventMeetingOrApprovalStateOrDecisions`.

### Browser geometry

The new `web/test/office-geometry.test.mjs` cases pin:

- exact desk/plaque/chip/character/bubble/approval rectangles for the six documented desks;
- the approval desk at `(1080, 680, 300, 108)` with hit `(1072, 672, 316, 124)` for 0/1/6 agents,
  moving to `y = 790` only when a third desk row grows the field;
- same-layer desk/plaque/chip/character targets disjoint for 0/1/6/12 agents, and every non-approval
  target disjoint from the approval hit;
- `(200, 512) -> aria`, `(200, 485) -> sol`, `(320, 520) -> aria`, the selected bubble and the
  approval centre resolving to their ids;
- the hard-coded meeting field `(1040, 128, 400, 292)`, the four hard-coded furniture sprites
  (`whiteboard` 1140,150; `meeting-table` 1160,290; `plant` 1080,290; `plant` 1370,240) and the
  `MEETING · DECORATION` label at `(1262, 140)`, read from the renderer source because the canvas
  draws from those literals rather than the `MEETING_ROOM` constant;
- the seven documented ring rows hard-coded as a literal table (colour, shape, width/alpha, pulse,
  chip label and glyph) and compared with `STATE_RINGS`;
- all four meeting-room corners and the unused seats returning `null`, no `meeting` hit target, and
  the selected column-3 bubble suppressed instead of covering the grown approval desk;
- no `Meeting` or `Approval` value in `STATE_RINGS`, no `meeting` hit id/kind, and exactly one
  `approval` target.

## 4. Pre-change failure evidence

A read-only copy of `03d045f` was exported inside the ignored `.agentatrium` folder, the new
`OfficeVerificationHost` and `ApprovalDeskRegressionTests` files were copied in, and the filtered
test was run there:

```
$ dotnet test tests/AgentAtrium.Tests/AgentAtrium.Tests.csproj --nologo \
    --filter "FullyQualifiedName~ApprovalDeskRegressionTests"
...
[xUnit.net 00:00:00.45]     ...PausedRefresh_KeepsTheLastGoodReviewCountAndNeverClaimsLive [FAIL]
[xUnit.net 00:00:00.46]     ...RenderedOffice_ShowsTheApprovalDeskWithOnlyThePersistedReviewCount(reviewCount: 3, ...) [FAIL]
[xUnit.net 00:00:00.46]     ...RenderedOffice_ShowsTheApprovalDeskWithOnlyThePersistedReviewCount(reviewCount: 0, ...) [FAIL]
[xUnit.net 00:00:00.46]     ...SixSeededDesks_RenderInTheDocumentedSeatOrderWithTheMeetingRoomAndApprovalDesk [FAIL]
[xUnit.net 00:00:00.46]     ...ApprovalDesk_DoesNotInventMeetingOrApprovalStateOrDecisions [FAIL]
...
Neúspěšné!  - Neúspěšné:     5, Úspěšné:     0, Přeskočeno:     0, Celkem:     5, Doba trvání: 130 ms - AgentAtrium.Tests.dll (net10.0)
```

The primary failure is the missing approval row: “The rendered office must contain one approval
desk row.” The paused test fails on the missing `approval` payload property. The six-desk test also
fails on the pre-change desk tag. The same four test methods pass on the delivered code (20 cases
including theories).

## 5. Findings and limits

- **No production diff.** Only tests, this report and the test inventory changed. The generated
  `wwwroot/app.css` was restored after the web build, so the verification leaves no production file
  modified.
- **Independent ring table.** The seven state rows are transcribed from `OFFICE_LAYOUT.md` 4.2 into
  hard-coded literals in both the .NET and the Node tests. The .NET test reads the rendered DOM; the
  Node test reads the `STATE_RINGS` data. Neither derives its expected colour, shape, label or glyph
  from the helper it is checking, so a regression in a documented row fails.
- **Meeting room is pinned where it is drawn.** The `MEETING_ROOM` constant is not used by the
  canvas renderer, so both the .NET test and the Node test assert the hard-coded
  `(1040, 128, 400, 292)` field and also read `web/src/office-pixel.ts` to pin the four meeting-room
  furniture literals and the `MEETING · DECORATION` label at `(1262, 140)` the renderer actually
  draws. Each prop and the label are asserted to sit inside the documented field, and the desk field
  is asserted to start below it.
- **The independence was mutation-checked, not assumed.** Temporarily changing
  `OfficeDisplay.StateRingColor(AgentState.Offline)` to `#000000` made
  `EveryAgentState_RendersItsDocumentedLabelPoseAndRing` fail with
  `Not found: "border-color:#64748b"`; temporarily moving the whiteboard literal to
  `x: 1141` made the Node `drawn meeting room and furniture` case fail. Both mutations were reverted
  and the source rebuilt before the green run above, which shows the tests fail on a wrong delivered
  colour or position rather than comparing a helper to itself.
- **Minor copy drift (not changed).** `OfficeFloor.MeetingRoom.Note` is
  `Decoration. Meeting room — decoration only. AgentAtrium does not schedule or record meetings.`
  and the rendered paragraph prefixes `MEETING room: `. It contains the exact documented sentence
  but is not identical to it. The test asserts the exact sentence is present; a later copy-only
  change can make the paragraph exactly the documented sentence.
- **Coordinates live in the canvas module.** The .NET contract test pins the rendered seat/row/
  column and the source constants; the exact pixel origins and hit rectangles are executed by
  `web/test/office-geometry.test.mjs` against `web/src/office-geometry.ts`.
- **No screenshots.** This task changes no visible production UI; the evidence is the rendered DOM,
  the canvas payload and the geometry tests.
