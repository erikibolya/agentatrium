# Board tabs — evidence manifest

Browser: Google Chrome 158.0.0.0 on Windows 11 x64
(UA `Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/158.0.0.0 Safari/537.36`),
device pixel ratio 1, driven in the real Chrome instance through the `browse` relay.

Viewports: 1440 × 900 (desktop) and 390 × 844 / 375 × 667 / 360 × 640 (narrow, emulated).

Verified implementation: commit `3263c0e` (`docs: describe the in-progress rank shared by
incomplete goals`), the tip of the implementation branch, including the feature commit `a76cfd5`.
The verifier branch itself only adds the report and these images.

| File | Title | Caption |
| --- | --- | --- |
| `board-queued-1440.png` | Queued tab at 1440 px | Queued 4 lists only Ready/Backlog work: Ready P1 `Design the office view`, Ready P2 `Add the review gate`, Backlog P2 `Write supervisor integration tests`, Backlog P3 `Add budget guards` (ready before backlog, then priority). |
| `board-progress-1440.png` | In progress tab at 1440 px | In progress 5, the default tab: the goal row with `Goal 1/2` and `Working · 1 step`, then Review, Blocked and two Running rows. The strip shows Queued 4, In progress 5, Done 3. |
| `board-done-1440.png` | Done tab at 1440 px | Done 3, unchanged and newest-first: `Draft the README` above the older Postgres and Scaffold rows, each with its succeeded run. |
| `board-progress-selected-1440.png` | Selection, run evidence and expanded goal | The review task is selected; the sidebar shows `run b3380371` and `NEEDS APPROVAL`; the goal is expanded with its two steps (parse a scanned receipt Running, store the parsed line items Done). |
| `board-persistence-1440.png` | State after Queued → Done → In progress | The same selected review row (`aria-pressed="true"`), run id `b3380371` and the two expanded goal steps survive the round trip; counts stay 4 / 5 / 3. |
| `board-search-queued-1440.png` | Search modal with a queued target | `budget guards` returns one active result: `Add budget guards`, Backlog, P3, Unassigned. |
| `board-search-landed-queued-1440.png` | Search result lands on Queued | Selecting the result switches the board to Queued, selects `Add budget guards`, closes the dialog and keeps the run sidebar. |
| `board-search-progress-1440.png` | Search modal with an in-progress target | `OCR worker` returns the Blocked task `Verify blocked · OCR worker lane offline` with `LINA` and its `HUMANBLOCKED` reason. |
| `board-search-landed-progress-1440.png` | Search result lands on In progress | Selecting the result opens In progress with the Blocked task selected and its failed-run evidence (`EXIT 1`, failure `opencode`, run `bb000001-…0004`). |
| `board-search-child-landed-1440.png` | Goal-step search result | The goal was collapsed first; searching `parse a scanned receipt` expands the parent goal, selects the Running step and keeps the In progress tab. |
| `office-approval-desk-1440.png` | Office approval desk | The office canvas shows the approval desk and the review gate with `1 in review`. |
| `office-approval-selected-1440.png` | Office approval desk selected | Clicking the approval desk on the canvas selects it and opens the visible overlay with the `Open board review` action. |
| `board-office-open-review-landed-1440.png` | Office deep link landed | `Open board review` returns to `/` on the In progress tab with the Review and Blocked rows present and In progress 5 selected. |
| `board-narrow-390.png` | Narrow 390 × 844 layout | At 390 × 844 the document is 390 wide, main is 380 / 380 and all three tabs fit (Done right edge 368.3); no horizontal overflow. |
| `board-narrow-390-tabs.png` | Narrow 390 px tab strip | The three tabs with counts are fully visible inside a 390 px viewport. |
| `board-narrow-375.png` | Narrow 375 × 667 layout | At 375 × 667 the document is 375 wide and the Done tab right edge is 368.3, inside the viewport; main's content box is 365 wide, so the board column has 8 px of internal horizontal scroll but no tab is clipped by the viewport. |
| `board-narrow-375-tabs.png` | Narrow 375 px tab strip | All three tabs (Queued 4, In progress 5, Done 3) are visible at 375 px. |
| `board-narrow-360.png` | Narrow 360 × 640 layout — FAIL | At 360 × 640 main is 350 / 373 (23 px internal overflow) and the Done tab right edge is 368.3, 8.3 px past the 360 px viewport; the Done count is cut off. |
| `board-narrow-360-tabs.png` | Narrow 360 px tab strip — clipped Done | At 360 × 640 the Done tab and its count badge are clipped at the right edge; the strip is 353.3 px wide inside a column with a 350 px content box. |
| `board-narrow-360-scrolled.png` | Narrow 360 px after a 23 px sideways scroll | Scrolling the board column fully sideways (scrollLeft 23) reveals the whole Done tab; this is the workaround for the 360 px overflow. |
