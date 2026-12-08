# Board tabs — evidence manifest

Browser: Google Chrome 158.0.0.0 on Windows 11 x64
(UA `Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/158.0.0.0 Safari/537.36`),
device pixel ratio 1, driven in the real Chrome instance through the `browse` relay.

Viewports: 1440 × 900 (desktop) and 390 × 844 / 375 × 667 / 360 × 640 (narrow, emulated).

Verified implementation: commit `24a1b0e` (`fix: rank queued goals by status and finish the board tab docs`),
the tip of the implementation branch on top of `01f41a0`. The verifier branch itself only adds this
report and these images.

| File | Title | Caption |
| --- | --- | --- |
| `board-queued-1440.png` | Queued tab at 1440 px | Queued 4: only Ready/Backlog rows, ready before backlog (`Design the office view` P1 Ready, `Add the review gate` P2 Ready, `Write supervisor integration tests` P2 Backlog, `Add budget guards` P3 Backlog). |
| `board-progress-1440.png` | In progress tab at 1440 px | In progress 5, the default tab: the goal row with `Goal 1/2` and `Working · 1 step`, then Review, Blocked and two Running rows. |
| `board-done-1440.png` | Done tab at 1440 px | Done 3, unchanged and newest-first: `Draft the README` above the older Postgres and Scaffold rows, each with its succeeded run. |
| `board-progress-selected-1440.png` | Selection, run evidence and expanded goal | The review task is selected; the sidebar shows `run 99479432` and `NEEDS APPROVAL`; the goal is expanded with its two steps. |
| `board-persistence-1440.png` | State after Queued → Done → In progress | The same selected review row, run id `99479432` and the two expanded goal steps survive the round trip; counts stay 4 / 5 / 3. |
| `board-search-queued-1440.png` | Search modal with a queued target | `budget guards` returns one active result with status, priority and agent metadata. |
| `board-search-landed-queued-1440.png` | Search result lands on Queued | Enter switches the board to Queued and selects `Add budget guards`; the dialog closes. |
| `board-search-progress-1440.png` | Search modal with an in-progress target | `OCR worker` returns the Blocked task with its `HUMANBLOCKED` reason. |
| `board-search-landed-progress-1440.png` | Search result lands on In progress | Enter selects the Blocked task on the In progress tab and loads its failed-run evidence (`exit 1`, failure `opencode`). |
| `board-search-child-landed-1440.png` | Goal-step search result | The goal was collapsed first; searching `parse a scanned receipt` expands the parent goal, selects the step and keeps the In progress tab. |
| `office-approval-desk-1440.png` | Office approval desk | The office shows the approval desk with `1 in review`. |
| `office-approval-selected-1440.png` | Office approval desk selected | Selecting the desk opens the visible `Open board review` action. |
| `board-office-open-review-landed-1440.png` | Office deep link landed | `Open board review` returns to `/` on the In progress tab with the Review and Blocked rows present. |
| `board-narrow-390-tabs.png` | Narrow 390 px layout | At 390 × 844 all three tabs (Queued 4, In progress 5, Done 3) fit inside the board column; the panel is 390 px wide with no horizontal scroll. |
| `board-narrow-360-tabs.png` | Narrow 360 px edge | At 360 × 640 the board column is 373 px wide; the Done tab sits ~8 px past the viewport until the column is scrolled 13 px sideways. Documented limitation. |
