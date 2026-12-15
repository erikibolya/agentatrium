# Evidence manifest — four-tab board browser verification (2026-12-15)

Fresh screenshots captured from the live app at 1440×900 and 375×667 in headless Chromium 140.0.7339.16.
Raw DOM measurements are in `browser-results.json` and `empty-results.json`.

| File | Caption |
| --- | --- |
| `1440-default-queued.png` | **1440×900 — Default board on Queued.** Fresh load shows four tabs Queued 5 / In progress 3 / Failed 2 / Done 4; Queued lists Backlog and Ready rows only. |
| `1440-progress.png` | **1440×900 — In progress tab.** Review the database schema leads both Running rows; no Blocked row appears. |
| `1440-progress-selected.png` | **1440×900 — Selected review row on In progress.** Selected row shows persisted run evidence and the sidebar run panel keeps the same run id. |
| `1440-failed.png` | **1440×900 — Failed tab.** Failed lists only the two Blocked rows with persisted Blocked pills, stop reasons and failed-run evidence, P1 then P2. |
| `1440-done.png` | **1440×900 — Done tab.** Done lists Cancelled and Done rows newest-first by run end. |
| `1440-roundtrip-queued.png` | **1440×900 — Queued after four-way round trip.** After Queued → In progress → Failed → Done → Queued the expanded goal and selection survive. |
| `1440-goal-expanded-selected.png` | **1440×900 — Expanded goal after round trip.** The goal remains expanded with both child steps and its run evidence after tab switches. |
| `1440-search-dialog.png` | **1440×900 — Search dialog for OCR worker.** Live search finds the Blocked OCR worker task and shows Blocked status. |
| `1440-search-landed.png` | **1440×900 — Search selection landed on Failed.** Selecting the Blocked result closes search, opens Failed and selects the OCR row with failed-run evidence. |
| `1440-office-approval-selected.png` | **1440×900 — Office approval desk selected.** Approval desk selection reveals the visible Open board review action. |
| `1440-office-review-landed.png` | **1440×900 — Office Open board review landed.** Open board review returns to the board on In progress with no selected row. |
| `1440-cs-queued.png` | **1440×900 — Czech Queued tab.** Czech labels, hint and persisted counts render from the catalog. |
| `1440-cs-progress.png` | **1440×900 — Czech In progress tab.** Czech In progress label and hint render with Review before Running. |
| `1440-cs-failed.png` | **1440×900 — Czech Failed tab.** Czech Selhané label, hint, Blocked pills and failed-run evidence render. |
| `1440-cs-done.png` | **1440×900 — Czech Done tab.** Czech Hotové label and hint render with Done/Cancelled rows. |
| `1440-cs-search-dialog.png` | **1440×900 — Czech search dialog.** Czech search title, placeholder, hint and no-results/result copy render. |
| `1440-empty-en-queued.png` | **1440×900 — English empty Queued.** Empty project shows four zero counts and the English Queued empty state. |
| `1440-empty-en-failed.png` | **1440×900 — English empty Failed.** Empty project shows the English Failed empty state Nothing is stuck right now. |
| `1440-empty-cs-queued.png` | **1440×900 — Czech empty Queued.** Empty project shows Czech Queued empty state and zero counts. |
| `1440-empty-cs-failed.png` | **1440×900 — Czech empty Failed.** Empty project shows the Czech Failed empty state Nic se nezaseklo. |
| `1440-final-queued.png` | **1440×900 — Final Queued geometry.** Final queued board view used for horizontal-overflow and four-tab visibility measurements. |
| `375-default-queued.png` | **375×667 — Default board on Queued.** Fresh load shows four tabs Queued 5 / In progress 3 / Failed 2 / Done 4; Queued lists Backlog and Ready rows only. |
| `375-progress.png` | **375×667 — In progress tab.** Review the database schema leads both Running rows; no Blocked row appears. |
| `375-progress-selected.png` | **375×667 — Selected review row on In progress.** Selected row shows persisted run evidence and the sidebar run panel keeps the same run id. |
| `375-failed.png` | **375×667 — Failed tab.** Failed lists only the two Blocked rows with persisted Blocked pills, stop reasons and failed-run evidence, P1 then P2. |
| `375-done.png` | **375×667 — Done tab.** Done lists Cancelled and Done rows newest-first by run end. |
| `375-roundtrip-queued.png` | **375×667 — Queued after four-way round trip.** After Queued → In progress → Failed → Done → Queued the expanded goal and selection survive. |
| `375-goal-expanded-selected.png` | **375×667 — Expanded goal after round trip.** The goal remains expanded with both child steps and its run evidence after tab switches. |
| `375-search-dialog.png` | **375×667 — Search dialog for OCR worker.** Live search finds the Blocked OCR worker task and shows Blocked status. |
| `375-search-landed.png` | **375×667 — Search selection landed on Failed.** Selecting the Blocked result closes search, opens Failed and selects the OCR row with failed-run evidence. |
| `375-office-approval-selected.png` | **375×667 — Office approval desk selected.** Approval desk selection reveals the visible Open board review action. |
| `375-office-review-landed.png` | **375×667 — Office Open board review landed.** Open board review returns to the board on In progress with no selected row. |
| `375-cs-queued.png` | **375×667 — Czech Queued tab.** Czech labels, hint and persisted counts render from the catalog. |
| `375-cs-progress.png` | **375×667 — Czech In progress tab.** Czech In progress label and hint render with Review before Running. |
| `375-cs-failed.png` | **375×667 — Czech Failed tab.** Czech Selhané label, hint, Blocked pills and failed-run evidence render. |
| `375-cs-done.png` | **375×667 — Czech Done tab.** Czech Hotové label and hint render with Done/Cancelled rows. |
| `375-cs-search-dialog.png` | **375×667 — Czech search dialog.** Czech search title, placeholder, hint and no-results/result copy render. |
| `375-empty-en-queued.png` | **375×667 — English empty Queued.** Empty project shows four zero counts and the English Queued empty state. |
| `375-empty-en-failed.png` | **375×667 — English empty Failed.** Empty project shows the English Failed empty state Nothing is stuck right now. |
| `375-empty-cs-queued.png` | **375×667 — Czech empty Queued.** Empty project shows Czech Queued empty state and zero counts. |
| `375-empty-cs-failed.png` | **375×667 — Czech empty Failed.** Empty project shows the Czech Failed empty state Nic se nezaseklo. |
| `375-final-queued.png` | **375×667 — Final Queued geometry.** Final queued board view used for horizontal-overflow and four-tab visibility measurements. |
