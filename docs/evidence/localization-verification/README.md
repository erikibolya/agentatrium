# Verification: EN/CS language switching, Czech UI and Czech agent output

Independent browser and suite verification of the localization slice on `dev` after it was
integrated into this worktree. The app was served against a fresh, isolated PostgreSQL database,
driven through the real Chrome automation relay, and the rendered pages, cookies and prompts were
captured as evidence. Bugs found in the manual pass were fixed and covered by tests; the remaining
English strings are listed below with their file and text and are diagnostic data, not UI catalog
copy.

## Environment and starting point

- Worktree: `D:\dev\AgentAtrium\.atrium\worktrees\a354fc2aeca54d11b53a45b18319509e`
- The localization slice was `atrium/f013f6fdfb89424684896314bdc424a3`, two commits on top of the
  same base as this worktree. It was integrated first so the verification runs against the real
  localized tree:

  ```
  $ git merge --ff-only atrium/f013f6fdfb89424684896314bdc424a3
  Updating 01f41a0..d2ff5d8
  Fast-forward
  ...
  $ git log --oneline -2
  d2ff5d8 fix: make the language switch load end to end and localize service copy
  e279560 feat: localize the atrium in English and Czech
  ```

- Runtime: `.NET SDK 10.0.403`, `postgres:17` in the existing `agentatrium-db` container on port
  5433. The shared `agentatrium` database has a pre-existing migration-history defect
  (`ArchivedAt` already exists), so this run used a fresh database in the same container:

  ```
  $ docker exec agentatrium-db psql -U agentatrium -d postgres \
      -c "drop database if exists atrium_localization_verify" \
      -c "create database atrium_localization_verify"
  DROP DATABASE
  CREATE DATABASE
  ```

- The web host applied all 18 migrations and seeded the starter team:

  ```
  $ ASPNETCORE_ENVIRONMENT=Development \
    ConnectionStrings__Atrium='Host=localhost;Port=5433;Database=atrium_localization_verify;Username=agentatrium;Password=agentatrium;Timeout=3' \
    dotnet run --project src/AgentAtrium.Web --no-build --no-launch-profile \
    --urls http://127.0.0.1:5051
  ...
  Applying migration '20261207213911_AddLanguageSetting'.
  AgentAtrium database is ready.
  $ curl -fsS http://127.0.0.1:5051/api/health
  {"status":"ok","service":"agentatrium"}
  ```

- OpenCode was intentionally offline. Its 401/HTML response is shown honestly in the health
  panel; no transcript or plan output was fabricated. The prompt path was still exercised: a real
  builder run was persisted with `PromptText`, and the orchestrator prompt was rendered and
  asserted by the suite (see "Prompt directive evidence").

## Language switch: EN → CS → EN with a full reload

The shared header was driven through the real `data-testid="language-en"` and
`data-testid="language-cs"` anchors in Chrome at a 1440 × 900 viewport. Each click forces a full
page load through `UseAtriumLanguageSelection`, so the request middleware runs.

| Step | `document.documentElement.lang` | `atrium-lang` cookie | Header/nav |
|---|---|---|---|
| Start on `/` (persisted CS) | `cs` | `cs` | `Nástěnka`, `Kancelář`, `Běhy`, `Workeři` |
| Click **EN** | `en` | `en` | `Board`, `Office`, `Runs`, `Workers` |
| Reload `/` | `en` | `en` | `Board`, `Office` (choice survived) |
| Click **CS** | `cs` | `cs` | `Nástěnka`, `Kancelář`, `Běhy`, `Workeři` |
| Reload `/` | `cs` | `cs` | `Nástěnka`, `Kancelář` (choice survived) |

The browser observations were:

```json
{"lang":"en","cookie":"oc_locale=cs; atrium-lang=en",
 "nav":["Board","Office","Runs","Workers"],
 "active":[{"id":"language-en","current":"true"},{"id":"language-cs","current":null}]}

{"lang":"cs","cookie":"oc_locale=cs; atrium-lang=cs",
 "nav":["Nástěnka","Kancelář","Běhy","Workeři"],
 "active":[{"id":"language-en","current":null},{"id":"language-cs","current":"true"}]}
```

The full observation, including the project switcher and the blocked-row copy, is saved as
`html/language-state.json` and `html/blocked-detail.json`. In Czech the project switcher is a
labelled group (`aria-label="Projekt"`, visible `PROJEKT`) with `data-testid="project-switcher"`;
in English the same control reads `Project`. The blocked board row rendered the visible Czech
sentence `Úkol je blokován z uloženého důvodu.` while the persisted supervisor diagnostic stayed
on `data-stop-detail`; in English the visible sentence became `This task is blocked for the
persisted reason.`

The same round trip was captured over HTTP with a cookie jar. The server answers the explicit
choice with a 302, sets the cookie, removes the query key and persists the singleton row:

```
$ curl -s -D headers -c jar -o /dev/null 'http://127.0.0.1:5051/?lang=en'
HTTP/1.1 302 Found
Location: /
Set-Cookie: atrium-lang=en; max-age=31536000; path=/; samesite=lax

$ curl -s -D headers -c jar -o /dev/null 'http://127.0.0.1:5051/?lang=cs'
HTTP/1.1 302 Found
Location: /
Set-Cookie: atrium-lang=cs; max-age=31536000; path=/; samesite=lax

$ curl -s -b jar http://127.0.0.1:5051/ | grep -o '<html lang="[a-z]*"'
<html lang="cs"
```

Captured headers are in `html/lang-en-switch-headers.txt` and `html/lang-cs-switch-headers.txt`;
the rendered documents are `html/board-cs.html`, `html/office-cs.html`, `html/runs-cs.html`,
`html/settings-cs.html`, `html/projects-cs.html`, `html/workers-cs.html`,
`html/not-found-cs.html` and `html/run-detail-cs.html`.

## Pages checked in the browser

| View | Evidence | Result |
|---|---|---|
| Board `/` (CS) | `board-cs-1440.png`, `html/board-cs.html` | Czech tabs (`Aktivní`, `Hotové`), search, intake, project panel, loop panel and agent/role labels; persisted English task titles remain English data |
| Board `/` (EN) | `board-en-1440.png` | English chrome after the switch and after reload; no Czech chrome left |
| Office `/office` | `office-cs-1440.png`, `html/office-cs.html` | Czech room names, floor label, states, roles, hire/fit/zoom and live badge; accessible idle activities are Czech sentences; the meeting legend reads `SCHŮZKA — místnost: …` |
| Runs `/runs` | `runs-cs-1440.png`, `html/runs-cs.html` | Czech heading, read-only chip, table columns, status labels and cost/duration; failure codes stay English identifiers (`OpenCodeFailed`) |
| Run detail `/runs/{id}` | `run-detail-cs-1440.png`, `html/run-detail-cs.html` | Czech headings, task evidence, timeline and review copy; the persisted prompt is shown unchanged with the Czech output-language directive |
| Project settings `/settings` | `settings-cs-1440.png`, `html/settings-cs.html` | Czech project form, review mode, role picker, danger zone and lifecycle copy; role names remain English identifiers by contract |
| Projects `/projects` | `projects-cs-1440.png`, `html/projects-cs.html` | Czech workspace, status, counts and actions; branch/model/path data unchanged |
| Workers `/workers` | `workers-cs-1440.png`, `html/workers-cs.html` | Czech cluster copy and empty state |
| New request dialog | `intake-cs-1440.png` | Czech title, description, placeholder, attach/paste hints, budget hint, cancel and send |
| Not found | `not-found-cs-1440.png`, `html/not-found-cs.html` | `Nenalezeno` / `Omlouváme se, hledaný obsah neexistuje.` |
| Error `/Error` | `error-cs-1440.png`, `html/error-cs.html` | Czech generic error page and development hint |

The office accessible roster was checked in the rendered HTML after the fix:

```
$ grep -o 'data-desk-idle>[^<]*' html/office-cs.html
data-desk-idle>Stoln&#xED; tenis, Noviny v odpo&#x10D;&#xED;v&#xE1;rn&#x11B;, ...
data-testid="office-meeting-decoration" ...>SCH&#x16E;ZKA &#x2014; m&#xED;stnost: Dekorace. ...
```

Decoded, the first desk reads `Stolní tenis, Noviny v odpočívárně, Návštěva lednice, Přestávka u
vody, Pohled z okna, Káva v kuchyni` and the meeting legend reads `SCHŮZKA — místnost: Dekorace. …`.
Before the fix the same roster rendered `Coffee in the kitchen, Newspaper in the lounge, …` and
`SCHŮZKA room: …`; that is the gap now covered by
`PixelOfficeViewRenderingTests.RosterAndMeetingLegend_FollowTheUiCulture`.

## Czech New request and the orchestrator prompt

The original complaint was reproduced through the real UI: the **Nový úkol** dialog was opened and
a Czech request was submitted:

```
Ověř české plánování: přidej test pro filtr podle priority.
```

The board acknowledged it in Czech (`Odesláno Arii · orchestrátor plánuje úkoly.`) and persisted
the goal with its title unchanged and Czech generated acceptance criteria:

```
$ docker exec agentatrium-db psql -U agentatrium -d atrium_localization_verify -Atc \
    "select \"Title\",\"AcceptanceCriteria\" from \"TaskItems\" where \"Title\" like 'Ověř české%'"
Ověř české plánování: přidej test pro filtr podle priority.|Plán orchestrátora pokrývá požadavek a vytváří jeden nebo více proveditelných úkolů.
```

The live OpenCode model was not available. The same rendered prompt path was therefore asserted
through the suite and captured from a real persisted run. `run-builder-prompt-cs.txt` is the
`Runs.PromptText` of a real builder run created after the language row was set to Czech:

```
## Output language

- Write every task title, description, acceptance criteria, review summary, findings and run summary in Czech (čeština). Write code, identifiers, log lines, commands and file paths unchanged.
```

The orchestrator prompt was rendered by the real `OrchestratorPromptRenderer` and printed by the
focused test (`orchestrator-prompt-cs-test-output.txt`). Its directive names task titles,
descriptions, acceptance criteria, review summaries, findings and run summaries, while the output
contract remains untouched English JSON:

```json
{"disposition":"work","summary":"One short sentence about the split.","evidence":"","tasks":[{"role":"Programmer","title":"Actionable title","description":"What to do and which files or areas matter.","acceptanceCriteria":"How the reviewer proves it is done.","priority":2,"maxAttempts":3}]}
```

`RunExecutorTests.Execute_Orchestrator_WritesThePlanProseInThePersistedLanguage` additionally runs
the executor against a fake OpenCode server with a Czech plan, persists the prompt, and accepts a
Czech child title (`Implementovat značku`) while the role identifier stays `Programmer`.

## Identifiers that were not localized

- `data-testid` names in Czech HTML stay English: `app-nav`, `nav-board`, `nav-office`, `nav-runs`,
  `language-switcher`, `language-en`, `language-cs`, `new-task-button`, `new-task-modal`,
  `task-row`, `task-stop-reason`, `task-stop-detail`, `settings-project-name`,
  `settings-save-project`, `office-live`, `office-floor-roster`, and so on.
- API and JSON field names are untouched: `/api/health` still returns `status` and `service`; the
  plan contract keeps `disposition`, `tasks`, `role`, `title`, `description`,
  `acceptanceCriteria`, `priority` and `maxAttempts`; disposition values stay
  `work`/`already_done`/`duplicate`/`blocked`.
- Role identifiers stay `Orchestrator`, `Programmer`, `Designer`, `Reviewer` and `QA` in the
  database, prompts and APIs. The UI translates only the display name.
- Persisted task titles, descriptions and acceptance criteria are displayed as stored. The seeded
  English titles (`Plan the supervisor loop`, `Design the office view`, …) were not rewritten.

Captured from the Czech HTML and API:

```
$ grep -o 'data-testid="[^"]*"' html/board-cs.html | sort -u | wc -l
67
$ grep -E 'language|nav-|new-task|task-row|project-switcher' html/board-cs-testids.txt
data-testid="language-cs"
data-testid="language-en"
data-testid="language-switcher"
data-testid="nav-board"
data-testid="nav-office"
data-testid="nav-projects"
data-testid="nav-runs"
data-testid="nav-settings"
data-testid="nav-workers"
data-testid="new-task-button"
data-testid="project-switcher"
data-testid="task-row"
data-testid="task-row-select"

$ cat html/api-health.json
{"status":"ok","service":"agentatrium"}

$ cat html/api-loop-status.json | head -c 120
{"projectId":"1ca33e3a-ac73-4f04-87e6-19c759c6a5df","projectName":"AgentAtrium","reviewMode":"Human","status":"Running",...
```

Office and settings captured 54 and 33 unique test IDs respectively (`office-cs-testids.txt`,
`settings-cs-testids.txt`). All remain the English automation contract.

## Leftover English strings and their disposition

| File | String | Disposition |
|---|---|---|
| `src/AgentAtrium.Supervisor/RunLifecycle.cs:1715` | `Attempt {n} of {m} ended {status} ({reason}); the task is blocked and needs a human.` | Diagnostic prose persisted on `StopDetail`. The board now renders the catalog sentence (`Úkol je blokován z uloženého důvodu.`) as the visible copy and keeps the raw text only in `data-stop-detail`; the run detail still shows it under feedback as diagnostic evidence. Covered by `TaskCardViewRenderingTests.BlockedTask_CzechCulture_RendersTheCatalogSummaryAndKeepsTheDiagnostic`. |
| `src/AgentAtrium.Supervisor/RunExecutor.cs:1665` | `OpenCode could not create a session: {message}` | Upstream diagnostic persisted in `StopDetail`/feedback; not UI copy. Same data-attribute/run-detail treatment as above. |
| `src/AgentAtrium.Supervisor/ReviewDecisionCoordinator.cs:1278-1279` | `Review did not pass/rejected at attempt …; the task is blocked and needs a human.` | Review feedback diagnostic; shown on the run detail only. It is structured reviewer data, not a catalog label. |
| `src/AgentAtrium.Supervisor/SupervisorLoop.cs:533` | `The last {n} terminal runs for the project all failed.` | Loop stop detail diagnostic; the loop panel already renders the Czech `Opakovaná selhání` label next to it. Listed here rather than translated because it is a supervisor status record, not UI chrome. |
| OpenCode client health | `'<' is an invalid start of a value. Path: $ …` | Exception text from the OpenCode HTTP client when the local server returns HTML. It is an honest diagnostic of an offline/misconfigured server, not a localized label. |
| `src/AgentAtrium.Web/Components/Pages/ProjectSettings.razor` role library | `Designer`, `Orchestrator`, `Programmer`, `QA`, `Reviewer` | Intentional role identifiers; the agent cards and pickers show `Designér`/`Orchestrátor`/`Programátor`/`Recenzent`/`QA` through `UiText.Roles.Display`. |
| Run history / run detail | `OpenCodeFailed`, `VerifyFailed`, `Failed`, `Running`, `run.started`, `prompt.rendered` | Status, failure-reason and event identifiers; the surrounding labels and headings are Czech. |

No UI catalog copy is left in English. The remaining English is diagnostic/identifier data and is
either rendered as a localized summary on the board or only visible on the run evidence surface.

## Automated coverage added or extended

| Area | Test |
|---|---|
| Office accessible idle activities and meeting legend, CS/EN | `PixelOfficeViewRenderingTests.RosterAndMeetingLegend_FollowTheUiCulture` |
| Czech generated goal acceptance criteria from the intake path | `TaskIntakeServiceTests.CreateAsync_InCzech_PersistsTheCzechGoalAcceptanceCriteria` |
| CS → EN round trip persists and reloads both ways | `LocalizationRenderingTests.ClickingTheLanguageLink_ForcesAFullLoad_PersistsTheChoice_AndRendersCzech` |
| Czech board keeps every English `data-testid` | `LocalizationRenderingTests.Board_RendersCzechAndEnglishChrome` |
| Czech settings page keeps its test IDs | `ProjectSettingsServiceTests.SettingsPage_RendersCzechChromeAndKeepsTheTestIds` |
| Orchestrator directive names prose fields and keeps JSON/role identifiers | `OrchestratorPromptRendererTests.Render_CzechOutputLanguage_CarriesTheCzechDirective` |
| Builder/reviewer directives keep the structured contract | `TaskPromptRendererTests.Render_CzechOutputLanguage_CarriesTheCzechDirective`, `ReviewPromptRendererTests.Render_CzechOutputLanguage_CarriesTheCzechDirective` |
| Blocked task visible copy is Czech; raw detail stays diagnostic | `TaskCardViewRenderingTests.BlockedTask_CzechCulture_RendersTheCatalogSummaryAndKeepsTheDiagnostic` |

## Build and test results

```
$ dotnet build AgentAtrium.slnx
    1 upozornění
    Počet chyb: 0
```

(A clean first build in this worktree showed 10 pre-existing warnings; the final incremental build
shows the one warning emitted by the touched project. Both builds exit 0.)

```
$ dotnet test AgentAtrium.slnx --no-build --blame-hang --blame-hang-timeout 6m
Testovací běh byl úspěšný.
Celkový počet testů: 1541
     Úspěšné: 1541
 Celkový čas: 6,2430 Minuty
```

Focused localization and prompt run earlier in the pass:

```
$ dotnet test AgentAtrium.slnx --no-build --filter "FullyQualifiedName~Localization|FullyQualifiedName~PixelOfficeViewRenderingTests|FullyQualifiedName~TaskIntakeServiceTests|FullyQualifiedName~OrchestratorPromptRendererTests|FullyQualifiedName~TaskPromptRendererTests|FullyQualifiedName~ReviewPromptRendererTests|FullyQualifiedName~ProjectSettingsServiceTests"
Úspěšné!    - Neúspěšné:     0, Úspěšné:   123, Přeskočeno:     0, Celkem:   123
```

Final focused run after the last build (the same four prompt/board tests plus the office, intake,
switcher and settings coverage):

```
$ dotnet test AgentAtrium.slnx --no-build --filter "FullyQualifiedName~OrchestratorPromptRendererTests.Render_CzechOutputLanguage_CarriesTheCzechDirective|FullyQualifiedName~ReviewPromptRendererTests.Render_CzechOutputLanguage_CarriesTheCzechDirective|FullyQualifiedName~TaskCardViewRenderingTests.BlockedTask_CzechCulture|FullyQualifiedName~ProjectSwitcherTests.ProjectSwitcher_CzechCulture|FullyQualifiedName~PixelOfficeViewRenderingTests.RosterAndMeetingLegend|FullyQualifiedName~TaskIntakeServiceTests.CreateAsync_InCzech|FullyQualifiedName~LocalizationRenderingTests.ClickingTheLanguageLink|FullyQualifiedName~ProjectSettingsServiceTests.SettingsPage_RendersCzech"
Úspěšné!    - Neúspěšné:     0, Úspěšné:     8, Přeskočeno:     0, Celkem:     8
```

## Evidence files

| File | What it shows |
|---|---|
| `board-cs-1440.png` | Czech board after the CS switch |
| `board-en-1440.png` | English board after the EN switch and reload |
| `office-cs-1440.png` | Czech office chrome and roster |
| `runs-cs-1440.png` | Czech run history table |
| `settings-cs-1440.png` | Czech project settings |
| `projects-cs-1440.png` | Czech projects workspace |
| `workers-cs-1440.png` | Czech worker registry |
| `intake-cs-1440.png` | Czech New request dialog |
| `not-found-cs-1440.png` | Czech not-found page |
| `error-cs-1440.png` | Czech generic error page |
| `run-detail-cs-1440.png` | Czech run detail with the persisted prompt |
| `html/*.html` | Captured rendered HTML for every page above, including `board-en.html` |
| `html/lang-*-switch-headers.txt` | 302, redirect and `Set-Cookie` proof for the language switch |
| `html/language-state.json` | Browser-observed `html lang`, cookie, nav and project-switcher state for the EN/CS round trip |
| `html/blocked-detail.json` | Blocked-row visible Czech/English copy vs the persisted supervisor diagnostic |
| `html/*-testids.txt` | Unique `data-testid` names captured from the Czech board, office and settings HTML |
| `html/api-health.json`, `html/api-loop-status.json` | English API/JSON field names from the live app |
| `intake-cs-goal.txt` | Persisted Czech goal title and Czech acceptance criteria |
| `run-builder-prompt-cs.txt` | Real persisted builder prompt with the Czech directive |
| `orchestrator-prompt-cs-test-output.txt` | Rendered orchestrator prompt and directive from the focused test |
| `prompt-localization-test-output.txt` | Final focused run capturing the orchestrator and reviewer prompts too |
