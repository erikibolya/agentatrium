# Four-tab board verification — evidence manifest

Date: 2026-12-15
Browser: Google Chrome 159.0.8154.59 on Windows 11 x64, launched as the real installed Chrome
(`channel="chrome"`) through Playwright, headless, device pixel ratio 1. The `browse` relay returned
401 (missing/invalid relay token) in this session, so Playwright drove the installed Chrome directly.

Viewports: 1440 x 900 and 375 x 667. The narrow screenshots scroll the tab strip into view
vertically before capture; horizontal scroll stays at 0.

Verified tree: worktree HEAD `0c85c822d3427a2c9a58a5849cf9badeab19b109` (`dev`). The four-tab
implementation is not present in this tree; the evidence records the observed three-tab board
and the failing four-tab checks. Raw measurements: `browser-results.json`, `empty-results.json`.

| File | Title | Caption |
| --- | --- | --- |
| `1440-cs-done.png` | Czech Done at 1440 px | Czech Done hint and tab labels; no Failed tab exists in Czech either. |
| `1440-cs-progress.png` | Czech In progress at 1440 px | Czech In progress hint and tab labels; no Failed tab exists in Czech either. |
| `1440-cs-queued.png` | Czech Queued at 1440 px | Czech labels/hint via the real Preferences language switcher: Ve fronte, V prubehu, Hotove and the Czech Queued hint. |
| `1440-cs-search-dialog.png` | Czech search dialog at 1440 px | Czech search copy, placeholder, aria-label, suggestions label and matched Blocked result. |
| `1440-default-queued.png` | Queued at 1440 px | Default board after login: only three tabs are rendered (Queued 5, In progress 5, Done 4); the expected Failed tab is absent. Queued contains Backlog/Ready rows only. |
| `1440-done.png` | Done at 1440 px | Done contains the Cancelled fixture row and three Done rows in newest-first order. |
| `1440-empty-cs-queued.png` | Czech empty project at 1440 px | Empty verification project in Czech: Zatim nic neceka ve fronte. with zero counts. |
| `1440-empty-en-queued.png` | English empty project at 1440 px | Empty verification project: Queued shows Nothing queued yet. with zero counts; the three existing tabs remain. |
| `1440-final-queued.png` | Queued at 1440 px after language round trip | Final English board at 1440 px after switching EN -> CS -> EN through the Preferences language switcher. |
| `1440-goal-expanded-selected.png` | Expanded goal and selected step at 1440 px | The verification goal with two child steps is expanded; the Running child step is selected with run evidence bb000001-0002. |
| `1440-office-approval-selected.png` | Office approval desk selected at 1440 px | The approval desk selection strip is visible with the Open board review action. |
| `1440-office-approval.png` | Office approval desk at 1440 px | Office route rendered against the same seeded project before opening the board review. |
| `1440-office-review-landed.png` | Open board review landed at 1440 px | Open board review returns to the board on In progress with no row selected. |
| `1440-progress-selected.png` | Review selected at 1440 px | Review the database schema is selected; the sidebar shows the persisted run evidence and the Review row keeps aria-pressed=true. |
| `1440-progress.png` | In progress at 1440 px | In progress shows two Blocked rows with the persisted Blocked pill, Review, and two Running rows instead of a separate Failed tab. |
| `1440-roundtrip-queued.png` | Queued after three-way round trip | After Queued -> In progress -> Done -> Queued the expanded goal with its two steps is still expanded. |
| `1440-search-dialog.png` | Search dialog at 1440 px | Typing OCR worker finds the Blocked task with its selector and failure evidence; the dialog copy uses queued/in-progress wording. |
| `1440-search-landed.png` | Blocked search result landed at 1440 px | Selecting the Blocked OCR task opens In progress (not Failed) and selects the row with its #1 Failed exit 1 evidence. |
| `375-cs-done.png` | Czech Done at 375 px | Czech Done label and hint at 375 px. |
| `375-cs-progress.png` | Czech In progress at 375 px | Czech In progress label and hint at 375 px. |
| `375-cs-queued.png` | Czech Queued at 375 px | Czech Queued label and hint at 375 px. |
| `375-cs-search-dialog.png` | Czech search dialog at 375 px | Czech search dialog copy at 375 px. |
| `375-default-queued.png` | Queued at 375 px | After scrolling the tab strip into view: the three existing tabs fit inside 375 px with no horizontal overflow; the Failed tab is absent. |
| `375-done.png` | Done at 375 px | Done at 375 px with the Cancelled and Done rows. |
| `375-empty-cs-queued.png` | Czech empty project at 375 px | Empty verification project in Czech at 375 px: Zatim nic neceka ve fronte. with zero counts and no horizontal overflow. |
| `375-empty-en-queued.png` | English empty project at 375 px | Empty verification project at 375 px: Nothing queued yet. with zero counts and no horizontal overflow. |
| `375-final-queued.png` | Queued at 375 px after language round trip | Final English board at 375 px after EN -> CS -> EN; three tabs fit with no horizontal overflow. |
| `375-goal-expanded-selected.png` | Expanded goal at 375 px | The goal row expands to two child steps at 375 px and the Running step is selected. |
| `375-office-approval-selected.png` | Office approval desk selected at 375 px | Approval desk selected at 375 px with the visible Open board review action. |
| `375-office-approval.png` | Office approval desk at 375 px | Office route at 375 px before opening the board review. |
| `375-office-review-landed.png` | Open board review landed at 375 px | Open board review at 375 px lands on In progress with no row selected. |
| `375-progress-selected.png` | Review selected at 375 px | Review row selected at 375 px; the sidebar is hidden below xl but the row keeps aria-pressed=true. |
| `375-progress.png` | In progress at 375 px | In progress at 375 px still contains the Blocked rows and has no separate Failed tab. |
| `375-roundtrip-queued.png` | Queued after three-way round trip at 375 px | Expanded goal survives the available three-tab round trip at 375 px. |
| `375-search-dialog.png` | Search dialog at 375 px | Search dialog at 375 px finds the Blocked OCR task. |
| `375-search-landed.png` | Blocked search result landed at 375 px | Selecting the Blocked search result at 375 px opens In progress and selects the row. |
