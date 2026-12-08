# Verification: EN/CS language switching, Czech UI and Czech agent output

Independent browser and suite verification of the localization slice on `dev`, revised after three
review rounds. The first pass proved the switch, the Czech pages and the prompt directive but left
English copy in three places: the settings lifecycle load failure, the run detail's review evidence
notice and the reviewer error fallbacks. This pass fixes those, audits the remaining service-origin
strings one by one, and adds a rendering test for each fixed surface.

A second review approved the product behaviour and found two evidence-reporting defects, fixed in
the last commit: the identifiers section listed `project-switcher` among the board's captured hooks
even though the evidence database has one active project (the hook is conditional and absent from
the capture), and `html/board-cs-headers.txt` committed a live `.AspNetCore.Antiforgery.*` cookie
value. The claim is corrected below and the captures now store `CfDJ8REDACTED`; a suite test fails
if a future capture is committed unredacted.

A third review approved the product behaviour and the captures and found three verification defects,
fixed in this revision: the settings role-library card heading still rendered the persisted English
identifier (`role.View.Name`), the committed captures kept most of the protected `descriptor` payload
after the `CfDJ8REDACTED` prefix, and this report's `docs/TESTING.md` row claimed an `App.razor`
render test that only asserted the helper. The role-library cards and both agent role selects now
use `UiText.Roles.Display`, every protected value is stored as the bare `CfDJ8REDACTED`, and the
document-language claim is backed by a source assertion plus the prerendered captures.

The app was served against an isolated PostgreSQL database in the local `agentatrium-db` container,
driven through the real Chrome automation relay, and the rendered pages, cookies and prompts were
captured as evidence. This revision re-checked the live instance over HTTP: `/?lang=cs` answered
`302` with `atrium-lang=cs`, the CS board rendered `<html lang="cs">` with the Czech navigation and
no `project-switcher` hook (one active project), `/office`, `/runs` and `/settings` rendered
`<html lang="cs">`, `/api/loop/{id}` still returned the English `projectId`/`reviewMode`/`status`
contract with `Designer`/`Orchestrator`/`Programmer`/`QA`/`Reviewer` role identifiers, and the
seeded English titles (`Plan the supervisor loop`, `Design the office view`, …) were unchanged.

## Environment and starting point

- Worktree: `D:\dev\AgentAtrium\.atrium\worktrees\a354fc2aeca54d11b53a45b18319509e`
- Branch: `atrium/a354fc2aeca54d11b53a45b18319509e`, six commits on top of `origin/dev`
  (`e279560` localization, `d2ff5d8` switch + service copy, `494b622` first verification pass,
  `0d744d0` remaining Czech settings and review warnings, `7de0d12` evidence hygiene, and the
  third-review fix commit that localizes the settings role library and fully redacts the captures).
- Runtime: .NET SDK 10.0.403, PostgreSQL 17 in `agentatrium-db` on port 5433. The verification used
  a fresh database so the demo seed and the captured runs are reproducible:

  ```
  $ docker exec agentatrium-db psql -U agentatrium -d postgres \
      -c "create database atrium_localization_verify2"
  CREATE DATABASE
  ```

- The web host applied every migration and seeded the starter team:

  ```
  $ ASPNETCORE_ENVIRONMENT=Development \
    ConnectionStrings__Atrium='Host=localhost;Port=5433;Database=atrium_localization_verify2;Username=agentatrium;Password=agentatrium;Timeout=3' \
    dotnet run --project src/AgentAtrium.Web --no-build --no-launch-profile \
    --urls http://127.0.0.1:5051
  AgentAtrium database is ready.
  $ curl -fsS http://127.0.0.1:5051/api/health
  {"status":"ok","service":"agentatrium"}
  ```

- OpenCode answered `401` on this machine (`OpenCode create session failed with HTTP 401`), so no
  model output could be generated. The prompt and plan path was still exercised live: the
  orchestrator and builder prompts were persisted in `Runs.PromptText` by the real executor, and
  the reviewer prompt was printed by its real renderer (see "Czech New request and the prompts").

## What this pass changed

| Gap found in the previous review | Fix |
|---|---|
| `ProjectSettings.razor:628` assigned the hardcoded English sentence to `_error`, rendered under `data-testid="settings-error"` on the Czech page | `_error = UiText.Settings.LifecycleCouldNotReadDb` (`AtriumText.cs:921`, `CzechText.cs:882`) |
| `ReviewPanel.razor` rendered the persisted evidence notice verbatim, so `ReviewEvidenceStore` warnings (`The run's visual evidence could not be read`, `The worker could not provide visual evidence`, `Only the first {n} …`) were English on the Czech run detail | The visible line is the new `UiText.Review.EvidenceNotice`; the service text stays on `data-evidence-notice` |
| The review panel rendered the service fallback `Summary = "The reviewer could not produce a verdict."` and `Error = "The reviewer failed without a message."` verbatim | Visible lines are `UiText.Review.ReviewerCouldNotVerdict` and `UiText.Review.ErrorDetailRecorded`; the service text stays on `data-review-summary` and `data-review-error` |
| `RunDetailPage.razor:223` had a hardcoded English budget-stop paragraph | `UiText.Runs.BudgetStopBody` (`AtriumText.cs`, `CzechText.cs`) |
| `ProjectLifecycleDialog.razor:859` hardcoded `(archived — will be restored)` in the replacement picker | `UiText.Lifecycle.ReplacementArchivedSuffix` |
| `ProjectSettings.razor` hardcoded `· online` / `· offline` | `UiText.Settings.Online` / `OfflineSuffix` in the default-worker picker and in both add/edit agent forms |
| Third review: `ProjectSettings.razor:310` rendered `@role.View.Name`, so the Czech role library showed `Designer`, `Programmer`, `Reviewer` and `Orchestrator` | The card heading and both agent role selects use `UiText.Roles.Display`; the Czech settings test seeds the seeded role names and asserts `Designér`/`Programátor`/`Recenzent`/`Orchestrátor` and no raw identifier |
| Third review: `html/*.html` kept the protected `descriptor` payload after the five-character prefix (`CfDJ8REDACTED\u002B…`, 400–650 characters) | Every `descriptor` value, the `Blazor-Server-Component-State` trailer and the antiforgery cookie value are the bare `CfDJ8REDACTED`; the fence matches the whole payload and two probe theories prove an exact token passes while a truncated one fails |
| Third review: the `docs/TESTING.md` document-language row cited a test that only asserted the helper | The row now names `LocalizationEvidenceTests.AppRazor_BindsTheHtmlLanguageToTheCulture` (the `App.razor` binding) and `CapturedDocuments_DeclareTheChosenDocumentLanguage` (the rendered captures) |
| `TaskIntakeService.cs:164` appended the English heading `Attachments (relative to the repository):` to a Czech goal description | `UiText.Messages.IntakeAttachmentHeading` (`Přílohy (vzhledem k repozitáři):`) |
| Second review: `html/board-cs-headers.txt` committed a live `.AspNetCore.Antiforgery.*` cookie value | The cookie value and the Blazor component-state tokens are `CfDJ8REDACTED` in every capture; `LocalizationEvidenceTests.CommittedCaptures_CarryNoAntiforgeryTokenOrCookieValue` fails otherwise |
| Second review: the identifiers section listed `project-switcher` among the captured board hooks, but the evidence database has one active project | The section now documents `project-switcher` as conditional (absent from the capture, asserted by `ProjectSwitcherTests`) and points `settings-error` at its rendering test; `LocalizationEvidenceTests.CapturedDocuments_MatchTheirTestIdLists` pins each `*-testids.txt` to its captured document |

The catalog-audit sweep (`scan_english.py`, below) now reports no hardcoded English sentence left in
a Razor page or in a Web service result message that the UI renders.

## Language switch: EN → CS → EN with a full reload

The header was driven through the real `data-testid="language-en"` and `data-testid="language-cs"`
anchors in Chrome at a 1440 × 900 viewport. Each click forces a full page load through
`UseAtriumLanguageSelection`, so the request middleware runs.

| Step | `document.documentElement.lang` | `atrium-lang` cookie | Header/nav |
|---|---|---|---|
| Start on `/` (persisted CS) | `cs` | `cs` | `Nástěnka`, `Kancelář`, `Běhy`, `Projekty`, `Nastavení`, `Workeři` |
| Click **EN** | `en` | `en` | `Board`, `Office`, `Runs`, `Projects`, `Settings`, `Workers` |
| Reload `/` | `en` | `en` | `Board`, `Office` (choice survived; `aria-current="true"` on `language-en`) |
| Click **CS** | `cs` | `cs` | `Nástěnka`, `Kancelář`, `Běhy`, `Projekty`, `Nastavení`, `Workeři` |
| Reload `/` | `cs` | `cs` | `Aktivní 7`, `Hotové 3` (choice survived) |

The full observation is saved as `html/language-state.json`. The same round trip was captured over
HTTP with a cookie jar; the server answers the explicit choice with a 302, sets the cookie, drops
the query and persists the singleton row:

```
$ curl -s -D lang-cs-switch-headers.txt -c jar -o /dev/null 'http://127.0.0.1:5051/?lang=cs'
HTTP/1.1 302 Found
Location: /
Set-Cookie: atrium-lang=cs; max-age=31536000; path=/; samesite=lax

$ curl -s -b jar http://127.0.0.1:5051/ | grep -o '<html lang="[a-z]*"'
<html lang="cs"

$ curl -s -D lang-en-switch-headers.txt -c jar -o /dev/null 'http://127.0.0.1:5051/?lang=en'
Set-Cookie: atrium-lang=en; max-age=31536000; path=/; samesite=lax
```

`html/board-cs.html` and `html/board-en.html` were fetched with that jar and carry
`<html lang="cs"` and `<html lang="en"` respectively.

## Pages checked in the browser

| View | Evidence | Result |
|---|---|---|
| Board `/` (CS) | `board-cs-1440.png`, `html/board-cs.html`, `html/board-cs-testids.txt` | Czech tabs (`Aktivní`, `Hotové`), search, intake, project panel, loop panel, agent and role labels; blocked rows show `Úkol je blokován z uloženého důvodu.` |
| Board `/` (EN) | `board-en-1440.png`, `html/board-en.html` | English chrome after the switch and after reload; `This task is blocked for the persisted reason.` |
| Office `/office` | `office-cs-1440.png`, `html/office-cs.html` | Czech room names (`KNIHOVNA`, `KUCHYŇKA`, `TERASA`, `ZASEDACÍ MÍSTNOST`), states, roles, idle sentences; the only English is the seeded task title in the tooltip, which is data |
| Runs `/runs` | `runs-cs-1440.png`, `html/runs-cs.html`, `html/runs-cs-testids.txt` | Czech heading, chip, columns and status labels; failure codes stay `OpenCodeFailed` |
| Run detail `/runs/{id}` | `run-detail-cs-1440.png`, `run-budget-stop-cs.png`, `run-review-panel-cs.png`, `html/run-detail-cs.html` | Czech headings, timeline, prompt block, budget-stop body and review panel; identifiers stay English |
| Project settings `/settings` | `settings-cs-1440.png`, `settings-role-library-cs.png`, `html/settings-cs.html`, `html/settings-cs-testids.txt` | Czech form, review mode, role picker (`Recenzent`), worker picker (`Místní OpenCode (server)`), danger zone and the role library cards (`Designér`, `Orchestrátor`, `Programátor`, `QA`, `Recenzent`; the OpenCode agent name on each card is data) |
| Delete dialog (last active project) | `delete-dialog-cs-1440.png`, `html/delete-dialog-state.json` | `Trvale smazat "AgentAtrium"?`, replacement `Alpha archiv (archivováno — bude obnoveno)`, `Zrušit` / `Trvale smazat projekt` |
| Projects `/projects` | `projects-cs-1440.png`, `html/projects-cs.html` | Czech workspace, status, counts and actions |
| Workers `/workers` | `workers-cs-1440.png`, `html/workers-cs.html` | Czech cluster copy and empty state |
| New request dialog | `intake-cs-1440.png`, `html/intake-state.json` | `Nový požadavek`, `Napište Arii`, Czech placeholder and hints, `Zrušit` / `Poslat Arii` |
| Not found | `not-found-cs-1440.png`, `html/not-found-cs.html` | `Nenalezeno` / `Omlouváme se, hledaný obsah neexistuje.` |
| Error `/Error` | `error-cs-1440.png`, `html/error-cs.html` | Czech generic error page and development hint |

The office accessible roster and the meeting legend are unchanged from the previous pass and stay
covered by `PixelOfficeViewRenderingTests.RosterAndMeetingLegend_FollowTheUiCulture`.

## Czech New request and the prompts

The original complaint was reproduced through the real UI: the **Nový požadavek** dialog was opened
and a Czech request was submitted while the persisted language row was `cs`:

```
Ověř české plánování: přidej test pro filtr podle priority.
```

The board acknowledged it in Czech (`Odesláno Arii · orchestrátor plánuje úkoly.`, saved in
`html/intake-state.json`) and persisted the goal with its title unchanged and Czech generated
acceptance criteria:

```
$ docker exec agentatrium-db psql -U agentatrium -d atrium_localization_verify2 -Atc \
    "select \"Title\" || E'\n' || \"AcceptanceCriteria\" from \"TaskItems\" where \"Title\" like 'Ověř české%'"
Ověř české plánování: přidej test pro filtr podle priority.
Plán orchestrátora pokrývá požadavek a vytváří jeden nebo více proveditelných úkolů.
```

The real supervisor then claimed the goal, rendered the orchestrator prompt and persisted it before
the OpenCode call failed. `orchestrator-prompt-live.txt` is that `Runs.PromptText`:

```
# Goal: Ověř české plánování: přidej test pro filtr podle priority.
...
## Output language

- Write every task title, description, acceptance criteria, review summary, findings and run summary in Czech (čeština). Write code, identifiers, log lines, commands and file paths unchanged.

## Output contract

Return exactly one fenced json block and nothing after it:

{"disposition":"work","summary":"One short sentence about the split.","evidence":"","tasks":[{"role":"Programmer","title":"Actionable title","description":"What to do and which files or areas matter.","acceptanceCriteria":"How the reviewer proves it is done.","priority":2,"maxAttempts":3}]}
```

The plan JSON keys (`disposition`, `summary`, `evidence`, `tasks`, `role`, `title`, `description`,
`acceptanceCriteria`, `priority`, `maxAttempts`), the disposition values
(`work`/`already_done`/`duplicate`/`blocked`) and the role identifiers (`Designer`, `Programmer`,
`QA`, and the rule that `Orchestrator`/`Reviewer` are never task roles) stay English. The directive
names prose fields only.

The builder prompt came from a real persisted builder run (`run-builder-prompt-cs.txt`):

```
$ docker exec agentatrium-db psql -U agentatrium -d atrium_localization_verify2 -Atc \
    "select \"PromptText\" from \"Runs\" where \"Id\"='01a253ed-cf81-722e-ae18-517d69ab7826'"
# Task: Design the office view
...
## Output language

- Write every task title, description, acceptance criteria, review summary, findings and run summary in Czech (čeština). Write code, identifiers, log lines, commands and file paths unchanged.
```

The reviewer prompt was rendered by the real `ReviewPromptRenderer` and captured with the focused
test run (`prompt-tests-output.txt`): it carries the same Czech directive and keeps the `## Verdict`
contract (`verdict`, `summary`, `findings`, `file`, `line`, `severity`, `message`, `feedback`).

## Review panel and budget-stop evidence

A persisted run with `FailureReason = BudgetExhausted` and an errored `review` approval
(`verdict = error`, `errorCode = ReviewOpenCodeFailed`, plus an `evidenceNotice`) was added to the
evidence database so the two fixed surfaces could be observed in the browser. The Czech run detail
renders:

```
Zastaveno rozpočtem Tento běh narazil na limit rozpočtu úkolu, projektu nebo dne. Relace byla
jednou přerušena, vzniklá cena byla uložena a úkol je zablokován jako BudgetExhausted místo
opakování, protože další pokus by dál utrácel.

Recenzent pro tento běh nevydal verdikt. Uložené podrobnosti recenzenta jsou ponechány jako
diagnostický důkaz.
Vizuální důkazy tohoto běhu se nepodařilo obnovit. Revize pokračuje s již uloženými důkazy;
podrobnosti zachycení jsou ponechány jako diagnostický důkaz.
ReviewOpenCodeFailed
Podrobnosti chyby recenzenta jsou zaznamenány jako diagnostický důkaz.
```

The English service text is still on the element for automation and diagnosis:

```
data-review-summary="The reviewer could not produce a verdict."
data-evidence-notice="The worker could not provide visual evidence for this run: worker evidence path is unavailable."
data-review-error="The worker or OpenCode lane could not create the reviewer session: connection refused."
```

The settings load failure was not reproducible against the live database without breaking the
server, so it is covered by its rendering test
(`ProjectSettingsServiceTests.SettingsPage_CzechCulture_RendersTheLifecycleLoadFailureInCzech`),
which drives `OpenDeleteAsync` against a directory whose archived half throws and asserts the
`settings-error` banner text.

## Identifiers that were not localized

- `data-testid` names in Czech HTML stay English: 66 hooks on the board, 53 on the office, 33 on the
  settings page, 24 on the run detail and 17 on the run history (see `html/*-testids.txt`), including
  `language-switcher`, `language-en`, `language-cs`, `nav-board`, `board-tab-active`, `task-row`,
  `task-stop-reason`, `settings-project-name`, `review-evidence-notice`, `review-summary` and
  `review-error`. Two hooks are conditional and therefore absent from these captures: the header's
  `project-switcher` renders only when the directory has more than one active project (the evidence
  database has one, so `board-cs.html` and `board-cs-testids.txt` contain no such hook), and
  `settings-error` renders only after a failed lifecycle load. Both names stay English and are
  covered by `ProjectSwitcherTests.ProjectSwitcher_RendersPersistedProjectsAndNavigatesWithTheQuery`
  (and its Czech twin) and
  `ProjectSettingsServiceTests.SettingsPage_CzechCulture_RendersTheLifecycleLoadFailureInCzech`;
  the latter asserts the `settings-error` hook on the rendered Czech page.
- The capture-to-list contract is enforced: `LocalizationEvidenceTests.CapturedDocuments_MatchTheirTestIdLists`
  re-derives every `data-testid` from each captured document and requires an identical
  `*-testids.txt`, so the counts above cannot drift from the committed HTML.
- API and JSON field names are untouched: `/api/health` still returns `status` and `service`;
  `/api/loop/{projectId}` still returns `projectId`, `projectName`, `reviewMode`, `status`,
  `stopReason`, `stopDetail`, `startedAt`, `deadlineAt`, `updatedAt`, `updatedBy` with the values
  `Human` and `Stopped` (`html/api-loop-status.json`).
- Role identifiers stay `Orchestrator`, `Programmer`, `Designer`, `Reviewer` and `QA` in the
  database, prompts and APIs. The UI translates only the display name (`Programátor`,
  `Designér`, `Recenzent`, `Orchestrátor`), including the settings role library, where the refreshed
  `html/settings-cs.html` contains no `>Designer<`, `>Programmer<`, `>Reviewer<` or
  `>Orchestrator<` text.
- Persisted task titles, descriptions and acceptance criteria are displayed as stored. The seeded
  English titles (`Plan the supervisor loop`, `Design the office view`, …) and their English
  acceptance criteria are not rewritten; `run-detail-cs-1440.png` shows the English seeded
  acceptance criteria next to the Czech chrome.

## Leftover English strings and their disposition

Visible English in the captured Czech pages, found by the audit below:

| File | String | Disposition |
|---|---|---|
| `src/AgentAtrium.Supervisor/RunLifecycle.cs:1715` | `Attempt {n} of {m} ended {status} ({reason}); the task is blocked and needs a human.` | Diagnostic `StopDetail`. The board renders `Úkol je blokován z uloženého důvodu.` and keeps the raw text on `data-stop-detail`; covered by `TaskCardViewRenderingTests.BlockedTask_CzechCulture_RendersTheCatalogSummaryAndKeepsTheDiagnostic` |
| `src/AgentAtrium.Supervisor/RunExecutor.cs:1665` | `OpenCode could not create a session: {message}` | Diagnostic persisted in `StopDetail`; not rendered as UI copy |
| `src/AgentAtrium.Supervisor/ReviewDecisionCoordinator.cs:1278` | `Review did not pass at attempt …` | Review feedback diagnostic, shown only on the run evidence surface |
| `src/AgentAtrium.Supervisor/SupervisorLoop.cs:533` | `The last {n} terminal runs for the project all failed.` | Loop stop detail. The loop panel shows the Czech label next to the diagnostic; captured live in `board-cs.html` and `api-loop-status.json` |
| `src/AgentAtrium.Supervisor/ReviewGate.cs:197` | `The run's visual evidence could not be captured: {exception}` | **Fixed for the UI this pass:** the Czech panel shows `Vizuální důkazy tohoto běhu se nepodařilo obnovit. …` and keeps the text on `data-evidence-notice` (`ReviewPanelRenderingTests.CzechReview_EvidenceNotice_RendersCatalogCopyAndKeepsTheDiagnostic`) |
| `src/AgentAtrium.Supervisor/ReviewGate.cs:680` | `The reviewer failed without a message.` | **Fixed for the UI this pass:** the Czech panel shows `Podrobnosti chyby recenzenta jsou zaznamenány jako diagnostický důkaz.` and keeps the text on `data-review-error` (`ReviewPanelRenderingTests.CzechReview_ErrorVerdict_RendersCatalogCopyAndKeepsTheDiagnostic`) |
| `src/AgentAtrium.Supervisor/ReviewGate.cs:688` | `The reviewer could not produce a verdict.` | **Fixed for the UI this pass:** `Recenzent pro tento běh nevydal verdikt. …` with the text on `data-review-summary` (same test) |
| `src/AgentAtrium.Infrastructure/Evidence/ReviewEvidenceStore.cs:125,234,432` | `The run's visual evidence could not be read`, `The worker could not provide visual evidence for this run`, `Only the first {n} visual evidence files were stored.` | Persisted `EvidenceNotice` diagnostics, surfaced through the localized notice above |
| `src/AgentAtrium.Web/Services/ProjectLifecycleService.cs:969` | `The project was deleted before this command ran.` | Stored on the expired `WorkerCommands.Error`. No Web component renders worker command errors; it is returned only through the worker API, so it is machine data, not UI copy |
| `src/AgentAtrium.Web/Services/ProjectLifecycleService.cs:913` | `The project row and its dependent rows were deleted, but some workspace artifacts could not be removed: …` | Parsed by `ProjectLifecycleDialog.CleanupFailureCopy`; the rendered copy is the Czech `UiText.Lifecycle.CleanupFailed` sentence |
| `src/AgentAtrium.Web/Services/TaskIntakeService.cs:164` | `Attachments (relative to the repository):` | **Fixed this pass:** a Czech intake persists `Přílohy (vzhledem k repozitáři):` (`TaskIntakeServiceTests.CreateAsync_InCzech_WritesTheCzechAttachmentHeading`); the English string stays for an English intake |
| `src/AgentAtrium.Web/Services/WorkerCommandService.cs:73-235` | `The worker command timed out.`, `The worker command failed.`, … | Worker transport result stored on the command row and returned through the worker API; not rendered on a page |
| OpenCode client health | `'<' is an invalid start of a value. Path: $ …` | Exception text from the OpenCode HTTP client when the local server answers HTML/401. It is an honest diagnostic of a misconfigured server |
| Settings role library | The seeded role system prompt `Write and run tests. Reproduce failures before fixes. …` | Persisted agent data shown in the role editor, not UI chrome |
| `src/AgentAtrium.Web/Components/Pages/ProjectSettings.razor:310` | `Designer`, `Programmer`, `Reviewer`, `Orchestrator` in the role-library card heading | **Fixed this pass:** the heading uses `UiText.Roles.Display`, so the Czech page shows `Designér`/`Programátor`/`Recenzent`/`Orchestrátor` (`ProjectSettingsServiceTests.SettingsPage_RendersCzechChromeAndKeepsTheTestIds`) |
| `src/AgentAtrium.Web/Components/Pages/ProjectSettings.razor:188,258` | The add/edit agent role `<select>` rendered `role.Name` verbatim | **Fixed this pass:** both selects use `UiText.Roles.Display`; the same test rejects the raw option text |
| `src/AgentAtrium.Web/Components/Pages/ProjectSettings.razor:219,289` | `· online` / `· offline` hardcoded in the add/edit agent forms | **Fixed this pass:** `UiText.Settings.Online` / `OfflineSuffix`, the keys the default-worker picker already used (the Czech values stay `· online`/`· offline`, matching Czech product usage) |
| Run detail task data | `Hard-stop a run when task, project or daily budget is exhausted.`, `The supervisor records the stop reason and surfaces it in the UI.` | Seeded English task description and acceptance criteria, displayed as stored (by design) |
| Run status, failure reason and event names | `OpenCodeFailed`, `BudgetExhausted`, `Succeeded`, `Failed`, `Running`, `Review`, `run.started`, `prompt.rendered` | Status and event identifiers; the surrounding labels are Czech |
| Role identifiers | `Designer`, `Orchestrator`, `Programmer`, `QA`, `Reviewer` | Intentional identifiers; the UI shows `Designér`/`Orchestrátor`/`Programátor`/`Recenzent`/`QA` |

No UI catalog copy is left in English. The audit that produced this table:

```
$ python .agentatrium/scan_english.py
src/AgentAtrium.Web/Api/AutonomyApi.cs:61: A schedule request is required.
...                                        # API error bodies: machine contract, not page copy
src/AgentAtrium.Web/Components/Office/OfficeFloor.cs:197: Coffee in the kitchen
...                                        # English fallback labels; the view passes catalog labels
src/AgentAtrium.Web/Services/LoopControlService.cs:180: Stopped by {actor} from the board.
...                                        # log/audit records, not rendered

$ python .agentatrium/scan_czech_html.py
## board-cs.html
  - The last 3 terminal runs for the project all failed.
  - '<' is an invalid start of a value. Path: $ | LineNumber: 0 | BytePositionInLine: 0.
## office-cs.html
  - The last 3 terminal runs for the project all failed.
  - '<' is an invalid start of a value. Path: $ | LineNumber: 0 | BytePositionInLine: 0.
## run-detail-cs.html
  - The supervisor records the stop reason and surfaces it in the UI.
  - ## Output language\n\n- Write every task title, description, ... in Czech (čeština).
## settings-cs.html
  - Write and run tests. Reproduce failures before fixes. Report exact commands and output.
## error-cs.html, not-found-cs.html, projects-cs.html, runs-cs.html, workers-cs.html
   no English sentence found
```

`scan_english.py` reports every English string literal with four or more words in a Razor page or a
Web service, skipping comments and log statements; `scan_czech_html.py` strips tags, scripts,
comments and attributes from the captured Czech documents and prints every visible segment with an
English function word. After the fixes above, the first scan has no hit in a Razor page or in a
rendered service result: the remaining hits are API error bodies (`src/AgentAtrium.Web/Api/*.cs`),
log/audit records (`LoopControlService`, `TaskRetryService`, `ProjectLifecycleService`) and the
English fallback labels in `OfficeFloor`. The second scan's hits are the supervisor stop detail, the
OpenCode 401 exception, the persisted orchestrator/build prompt, the seeded task acceptance
criteria and the seeded role system prompt — all captured data or listed diagnostics. The audit
scripts live under `.agentatrium/` (not committed, like the screenshots); the output is quoted
verbatim above, trimmed only where marked with `...`.

## Automated coverage added or extended

| Area | Test |
|---|---|
| Czech settings load failure renders the catalog sentence | `ProjectSettingsServiceTests.SettingsPage_CzechCulture_RendersTheLifecycleLoadFailureInCzech` |
| Czech review evidence notice keeps the diagnostic on the element | `ReviewPanelRenderingTests.CzechReview_EvidenceNotice_RendersCatalogCopyAndKeepsTheDiagnostic` |
| Czech errored review keeps the summary and error diagnostics | `ReviewPanelRenderingTests.CzechReview_ErrorVerdict_RendersCatalogCopyAndKeepsTheDiagnostic` |
| Budget-stop body is catalog copy in Czech | `RunPageRenderingTests.RunDetail_WithABudgetExhaustedFailure_ExplainsTheStop` |
| Czech delete dialog replacement option | `ProjectLifecycleDialogTests.DeleteDialog_CzechCulture_RendersCzechCopyAndLocalizedMismatch` |
| Czech intake writes the Czech attachment heading | `TaskIntakeServiceTests.CreateAsync_InCzech_WritesTheCzechAttachmentHeading` |
| Committed captures are redacted | `LocalizationEvidenceTests.CommittedCaptures_CarryNoAntiforgeryTokenOrCookieValue` |
| Captured hook lists match the captured documents | `LocalizationEvidenceTests.CapturedDocuments_MatchTheirTestIdLists` |
| The Czech captures keep the English automation hooks | `LocalizationEvidenceTests.CapturedDocuments_KeepTheEnglishAutomationHooks` |
| Czech settings role library shows the display names | `ProjectSettingsServiceTests.SettingsPage_RendersCzechChromeAndKeepsTheTestIds` |
| `App.razor` binds `<html lang>` to the culture | `LocalizationEvidenceTests.AppRazor_BindsTheHtmlLanguageToTheCulture` |
| Committed captures declare their document language | `LocalizationEvidenceTests.CapturedDocuments_DeclareTheChosenDocumentLanguage` |
| The redaction fence rejects a truncated payload | `LocalizationEvidenceTests.RedactionFence_AcceptsTheExactToken`, `LocalizationEvidenceTests.RedactionFence_RejectsAPartiallyRedactedPayload` |
| Board, settings, runs, office, switcher, prompts, intake (previous pass) | `LocalizationRenderingTests.*`, `ProjectSettingsServiceTests.SettingsPage_RendersCzechChromeAndKeepsTheTestIds`, `PixelOfficeViewRenderingTests.RosterAndMeetingLegend_FollowTheUiCulture`, `TaskIntakeServiceTests.CreateAsync_InCzech_PersistsTheCzechGoalAcceptanceCriteria`, `OrchestratorPromptRendererTests.Render_CzechOutputLanguage_CarriesTheCzechDirective`, `TaskPromptRendererTests.Render_CzechOutputLanguage_CarriesTheCzechDirective`, `ReviewPromptRendererTests.Render_CzechOutputLanguage_CarriesTheCzechDirective`, `TaskCardViewRenderingTests.BlockedTask_CzechCulture_RendersTheCatalogSummaryAndKeepsTheDiagnostic` |

`docs/TESTING.md` has the matching rows.

## Build and test results

```
$ dotnet build AgentAtrium.slnx --no-incremental
    6 upozornění
    Počet chyb: 0
```

The warnings are pre-existing (`CS0168` unused exception variable, `CS8604` nullable test
arguments and `EF1002` `ExecuteSqlRaw` in database tests); none come from the files changed here.
The verify command `dotnet build AgentAtrium.slnx` exits 0.

```
$ dotnet test AgentAtrium.slnx --no-build --filter "FullyQualifiedName~ProjectSettingsServiceTests.SettingsPage_CzechCulture_RendersTheLifecycleLoadFailureInCzech|FullyQualifiedName~ReviewPanelRenderingTests.CzechReview|FullyQualifiedName~RunPageRenderingTests.RunDetail_WithABudgetExhaustedFailure|FullyQualifiedName~ProjectLifecycleDialogTests.DeleteDialog_CzechCulture"
Úspěšné!    - Neúspěšné:     0, Úspěšné:     5, Přeskočeno:     0, Celkem:     5
```

```
$ dotnet test AgentAtrium.slnx --no-build --filter "FullyQualifiedName~ReviewPromptRendererTests.Render_CzechOutputLanguage_CarriesTheCzechDirective|FullyQualifiedName~OrchestratorPromptRendererTests.Render_CzechOutputLanguage_CarriesTheCzechDirective|FullyQualifiedName~TaskPromptRendererTests.Render_CzechOutputLanguage_CarriesTheCzechDirective"
Testovací běh byl úspěšný. Celkový počet testů: 3, Úspěšné: 3
```

```
$ dotnet test AgentAtrium.slnx --no-build --blame-hang --blame-hang-timeout 8m
Úspěšné!    - Neúspěšné:     0, Úspěšné:  1556, Přeskočeno:     0, Celkem:  1556, Doba trvání: 4 m 48 s
```

The count grew from 1548 by the eight cases added to `LocalizationEvidenceTests` in this revision:
two new facts (the `App.razor` binding and the captured document language) and two theory facts with
three cases each (the exact-token and truncated-payload probes):

```
$ dotnet test AgentAtrium.slnx --no-build --filter "FullyQualifiedName~LocalizationEvidenceTests"
Úspěšné!    - Neúspěšné:     0, Úspěšné:    11, Přeskočeno:     0, Celkem:    11
```

The redaction fence is proved in the suite itself:
`RedactionFence_RejectsAPartiallyRedactedPayload` feeds
`"descriptor":"CfDJ8REDACTED\u002BLl9…"`, a truncated component-state trailer and a live cookie
value to the same scanner and requires each to be reported, while
`RedactionFence_AcceptsTheExactToken` accepts the three legitimate spellings (`Set-Cookie` header,
`descriptor` value and component-state trailer). No probe file is needed or committed.

The live re-check used the persisted evidence database on the same instance:

```
$ curl -s -D recheck-cs-headers.txt -c jar -o /dev/null 'http://127.0.0.1:5052/?lang=cs'
HTTP/1.1 302 Found
Set-Cookie: atrium-lang=cs; max-age=31536000; path=/; samesite=lax
$ curl -s -b jar http://127.0.0.1:5052/ | grep -o '<html lang="[a-z]*"'
<html lang="cs"
$ curl -s -b jar http://127.0.0.1:5052/ | grep -c 'data-testid="project-switcher"'
0
$ curl -s -b jar 'http://127.0.0.1:5052/api/loop/88d053b9-4199-4f18-a4d7-8248dc9c8b78'
{"projectId":"88d053b9-…","projectName":"AgentAtrium","reviewMode":"Human","status":"Stopped",
 "stopReason":"RepeatedFailure","stopDetail":"The last 3 terminal runs for the project all failed.", …,
 "roles":[{"role":"Designer",…},{"role":"Orchestrator",…},{"role":"Programmer",…},{"role":"QA",…},
 {"role":"Reviewer",…}]}
```

The board capture and the live instance agree on the missing hook, which is why the identifiers
section now documents `project-switcher` as conditional.

## Evidence files

| File | What it shows |
|---|---|
| `board-cs-1440.png` | Czech board with blocked rows and the Czech explanation |
| `board-en-1440.png` | English board after the EN switch and reload |
| `office-cs-1440.png` | Czech office chrome, roster and canvas labels |
| `runs-cs-1440.png` | Czech run history table |
| `run-detail-cs-1440.png` | Czech run detail |
| `run-budget-stop-cs.png` | Czech budget-stop body (the fixed paragraph) |
| `run-review-panel-cs.png` | Czech review panel with the fixed evidence notice and reviewer error |
| `settings-cs-1440.png` | Czech project settings |
| `settings-role-library-cs.png` | Czech role-library cards: `Designér`, `Orchestrátor`, `Programátor`, `QA`, `Recenzent` |
| `delete-dialog-cs-1440.png` | Czech delete dialog with the localized archived replacement label |
| `projects-cs-1440.png`, `workers-cs-1440.png` | Czech projects and workers pages |
| `intake-cs-1440.png` | Czech New request dialog |
| `not-found-cs-1440.png`, `error-cs-1440.png` | Czech not-found and error pages |
| `orchestrator-prompt-live.txt` | Live `Runs.PromptText` of the orchestrator run for the Czech goal |
| `run-builder-prompt-cs.txt` | Live `Runs.PromptText` of a builder run |
| `prompt-tests-output.txt` | Orchestrator and reviewer prompts printed by their renderers |
| `html/` | Captured documents, headers, state JSON, API JSON and test-id lists |
| `html/task-titles.txt` | Persisted task titles: the seeded English titles and the Czech intake goal are stored verbatim |

Captures are committed redacted. The live `.AspNetCore.Antiforgery.*` cookie value, every
`descriptor` value and the `Blazor-Server-Component-State` trailer are the bare `CfDJ8REDACTED` in
`html/*.html` and `html/*-headers.txt`; the only cookie value kept is the short `atrium-lang`
preference the switch proves. `LocalizationEvidenceTests.CommittedCaptures_CarryNoAntiforgeryTokenOrCookieValue`
matches the whole protected payload, so a value that only starts with the token (the previous
prefix-truncation defect) fails; `LocalizationEvidenceTests.RedactionFence_AcceptsTheExactToken` and
`RedactionFence_RejectsAPartiallyRedactedPayload` are the probe proofs. The same suite pins the
English test ids on the Czech captures and the declared document language.
