# Board tabs — evidence manifest

Browser: Google Chrome 158.0.0.0 on Windows 11 x64 (UA
`Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/158.0.0.0 Safari/537.36`),
device pixel ratio 1. Viewports: 1440 × 900 and 360 × 640 (emulated).

Verified implementation: commit `a76cfd5` (`feat: split the board into queued, in-progress and done tabs`).

| File | Title | Caption |
| --- | --- | --- |
| `board-queued-1440.png` | Queued tab at 1440 px | Queued 3: only Ready/Backlog rows (`prepare the release notes` P1 Ready, `audit supplier invoices` P2 Ready, `plan the winter backlog` P3 Backlog), ready first then priority. |
| `board-progress-1440.png` | In progress tab at 1440 px | In progress 4 (default): the goal row with `Goal 1/2` and `Working · 1 step` badges, then Review, Blocked and Running rows. |
| `board-done-1440.png` | Done tab at 1440 px | Done 2, newest first: `ship the three-tab board` (run ended 5 min ago) above `harden the queue claim` (run ended 2 h ago). |
| `board-progress-selected-1440.png` | Selection, run evidence and expanded goal | The review row is selected, the sidebar shows `run d0000002` evidence and the goal is expanded with its two steps. |
| `board-persistence-after-roundtrip-1440.png` | State after Queued → Done → In progress | After switching tabs and back, the same run detail id, the two expanded goal steps and the selected row survive. |
| `board-search-queued-1440.png` | Search modal, queued result | `release notes` returns one active result with its status and priority metadata. |
| `board-search-landed-queued-1440.png` | Search landed on Queued | Enter on the result switches the board to Queued and selects the queued task. |
| `board-search-progress-1440.png` | Search modal, in-progress result | `OCR worker` matches the Blocked task. |
| `board-search-landed-progress-1440.png` | Search landed on In progress | Enter switches to In progress, selects the Blocked task and loads its failed-run evidence. |
| `board-search-child-landed-1440.png` | Search landed on a goal step | Selecting the `parse a scanned receipt` step lands on In progress, expands the parent goal and selects the step. |
| `office-approval-desk-1440.png` | Office approval desk | The office shows `APPROVAL · HUMAN REVIEW GATE · 1 in review`. |
| `office-approval-selected-1440.png` | Office approval desk selected | The visible selection panel exposes the real `Open board review` button. |
| `board-office-open-review-landed-1440.png` | Office deep link landed | `Open board review` opens the board on the In progress tab with Review and Blocked rows present. |
| `board-narrow-360-tabs-clipped.png` | Narrow 360 px — overflow failure | The Done tab is clipped by ~8 px and the board shows a horizontal scrollbar; the tab list is wider than the board column. |
| `board-narrow-360-tabs-visible.png` | Narrow 360 px after horizontal scroll | Scrolling the board sideways by 20 px reveals the clipped Done tab; the overflow is still present. |
