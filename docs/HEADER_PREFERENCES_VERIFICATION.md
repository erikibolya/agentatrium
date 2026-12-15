# Simplified header, account Preferences, Supervisor/OpenCode modal and narrow layout — browser verification

Verified independently in a real headless Chrome (159.0.8154.59) against the running ASP.NET Core app
(`ASPNETCORE_ENVIRONMENT=Development`, `http://127.0.0.1:5080`) backed by PostgreSQL 17 with the seeded
AgentAtrium project and live `ProjectLoops` row (`Running`, 6 agents: 3 / 6 active, OpenCode offline on
`127.0.0.1:4096`; 1 Ready task before the audit launch, 2 Ready after the launched audit added its task).
The browser was driven through Chrome DevTools Protocol with real mouse/keyboard events. Screenshots are
saved under `.agentatrium/evidence/` with `manifest.json`.

## Delivered behavior changed and verified

- Primary navigation is exactly **Board, Office, Designs, Audits, Metrics** (`nav-board`, `nav-office`,
  `nav-designs`, `nav-audits`, `nav-metrics`). Czech labels are `Nástěnka`, `Kancelář`, `Designy`,
  `Audity`, `Metriky`.
- **Runs** and **Knowledge** are reachable from the top-right account menu and preserve the selected
  project (`/runs?project=…`, `/knowledge?project=…`). Both destinations rendered their real pages from
  the browser.
- **Language** and **theme** live under `/account` → **Preferences** (`Předvolby` in Czech). Changing
  language through the real link forced a full load and persisted across a fresh navigation/reload
  (`cs` → `en` → `cs`, document `lang` and copy `Předvolby`/`Preferences` updated). Changing theme
  persisted through `localStorage['atrium-theme']` and survived reload (`light` → `dark`), with the
  matching `aria-pressed` state after reload. Profile (name, email, role, password form, sessions,
  sign-out) remained rendered and usable.
- No `theme-toggle` or `language-switcher` exists in `app-header`. The header also has no
  `app-github`, `boost-button-header`, `run-audit-button`, `autonomy-open`, or `app-header-actions`.
- **Audits** still launch from `/audits`: the `run-audit-button` in the page opened the modal
  `run-audit-dialog`, and submitting started an audit and opened `/audits/<id>` (report page rendered).
- The left project panel keeps **Temporary boost** (`boost-button-sidebar`) and opens the boost dialog;
  **Autonomous development** (`autonomy-open`) is the adjacent trigger in
  `project-panel-actions` and opens `autonomy-dialog` on both Board and Office. The panel contains no
  `project-panel-supervisor`, `project-panel-opencode`, or `opencode-card`.
- **Supervisor / OpenCode** (`supervisor-modal-trigger`) is a fixed bottom-left trigger on Board and
  Office (`position: fixed`, left 16 px, bottom 16 px). It opens `supervisor-modal` with
  `role="dialog"` and `aria-modal="true"`, rendering the live Supervisor loop (`Běží`/`RUNNING`,
  `3 / 6 aktivní`, worker/status/roster fields and `2 připravených`/Ready after the audit launch from
  the persisted loop) and the live OpenCode card (offline
  state and message from the snapshot). Escape, the close button and the backdrop close it and return
  focus to the trigger (`document.activeElement` was `supervisor-modal-trigger` / closed state had
  `aria-expanded="false"`, and initial focus was `supervisor-modal-close`).
- Narrow layouts at **390×844** and **360×640** had no horizontal page overflow
  (`document.documentElement.scrollWidth === clientWidth` on Board, Office, Designs, Audits, Metrics,
  Runs, Knowledge, and Account). The fixed Project trigger (`project-panel-toggle`) and fixed
  Supervisor trigger (`supervisor-modal-trigger`) stay within the viewport and do not overlap at 360 px.
  The Project panel open drawer is fixed, 320 px wide, inside the 390 px viewport, and its boost/autonomy
  triggers and close control are visible. The Supervisor/OpenCode modal fits within the 390×844
  viewport, scrolls internally, and renders both sections and live values. The account popover and
  Preferences controls fit within 390 px.

## Browser scenario results (observed)

| Scenario | Viewport | Observed result |
|---|---|---|
| Sign in with bootstrap admin through `/login` | 1440×900 | Landed on `/`, application header and board rendered. |
| Board header/nav inventory | 1440×900 | `["nav-board","nav-office","nav-designs","nav-audits","nav-metrics"]`; Czech labels `Nástěnka, Kancelář, Designy, Audity, Metriky`; removed-header probe returned `[]`; `boost-button-sidebar` and `autonomy-open` present in `project-panel`. |
| Account menu destinations | 1440×900 | Open popover had `account-menu-runs` → `/runs?project=a776efb8-…`, `account-menu-knowledge` → `/knowledge?project=a776efb8-…`, `account-menu-profile` → `/account`, `account-menu-admin` → `/admin/settings`. Clicking Runs rendered `/runs` (`Historie běhů`); clicking Knowledge rendered `/knowledge` (`Znalosti` / `Směrnice znalostí`). |
| Account Preferences language persistence | 1440×900 | `/account` showed `Předvolby` (`cs`); clicking `preferences-language-en` reloaded to `Preferences` (`lang=en`); navigating `/account` again stayed English; switching back to `cs` and reloading showed `Předvolby`, `Tmavý`, `Světlý`. |
| Account Preferences theme persistence | 1440×900 | `preferences-theme-light` set `html.light`, `localStorage['atrium-theme']="light"`, `aria-pressed="true"`; reload kept light/pressed. Dark returned class absent, stored `dark`, pressed dark; reload kept dark. |
| Account profile usable | 1440×900 / 390×844 | Profile heading `Admin`, email `admin@example.local`, role `Administrator`, password form, sessions and sign-out controls all rendered; Preferences block and profile fit without overflow. |
| Boost and Autonomy panel triggers | 1440×900 | `boost-button-sidebar` opened `temporary-boost-dialog` (`Temporary boost`); `autonomy-open` opened `autonomy-dialog` (`Autonomní vývoj`); both triggers remained in `project-panel`. |
| Supervisor/OpenCode modal on Board | 1440×900 | Opened from fixed bottom-left `supervisor-modal-trigger`; dialog rendered `supervisor-modal-supervisor` with `loop-panel`, `loop-worker-status` (`Stav workera: waiting`), `loop-concurrency` (`3 / 6 aktivní`), live loop status `Běží` and `2 připravených` (after the audit task was created); `supervisor-modal-opencode` with `opencode-card`, `data-connected="false"`, offline message and `0 aktivních relací`. Initial focus `supervisor-modal-close`. Escape closed (`aria-expanded="false"`, focus returned to `supervisor-modal-trigger`); close button closed with same result; backdrop closed and returned focus to trigger. |
| Supervisor/OpenCode modal on Office | 1440×900 / 390×844 | `/office` rendered the Office canvas, shared left panel, fixed trigger at left 16 px/bottom 16 px; modal rendered both sections and the same live values; Escape closed it. |
| Audits launch | 1440×900 / 390×844 | `/audits?project=…` had no run-audit control in the header and did have `run-audit-button` in the page. Clicking opened the modal (`audit-scope`, `audit-mode`, `audit-submit`); submitting navigated to `/audits/01a277fa-…` (`Report auditu`). No overflow at 390 px. |
| Narrow Board / Office | 390×844, 360×640 | `overflow:false`; header switcher/account controls inside viewport; fixed Supervisor trigger and Project toggle both visible and non-overlapping at 360 px; Project drawer opened (`data-narrow-open="true"`, `project-panel-drawer-open`, backdrop), boost/autonomy/close visible inside viewport; supervisor modal opened within viewport and closed by backdrop/Escape. |
| Narrow other routes | 390×844 | `/designs`, `/audits`, `/metrics`, `/runs`, `/knowledge` all reported `overflow:false` (`scrollWidth === clientWidth`) and kept the shared header. |

## Automated regression coverage added/adjusted

- `tests/AgentAtrium.Tests/Web/SimplifiedUiRegressionTests.cs` — new browser/rendering regression fence for
  the five-destination header inventory and removed header controls, `/account` Preferences language
  forced load and theme JS/localStorage persistence, and Supervisor/OpenCode modal trigger, live values,
  Escape/close/backdrop behavior.
- `tests/AgentAtrium.Tests/Web/AccountMenuTests.cs` — Runs/Knowledge destinations with selected project.
- `tests/AgentAtrium.Tests/Web/LocalizationRenderingTests.cs` — Preferences language switching, forced
  full load, persistence and Czech/English copy; header has no language/theme switch.
- Updated stale assertions in `ShellLayoutRenderingTests`, `RunPageRenderingTests`, `HomeLiveRenderingTests`,
  `ResponsiveLoopSurfaceRenderingTests`, `OfficeRingLegendDialogTests`, `ProjectPanelOpenCodeRenderingTests`,
  `TemporaryBoostFlowTests`, `KnowledgePageRenderingTests`, `ProjectSwitcherTests`, `TwoRoleExperienceTests`,
  and `UiPolishContractTests` to the new information architecture.

## Exact build and test command and result

Run from the task worktree:

```
set "PATH=C:\Windows\System32;C:\Windows;C:\Windows\System32\Wbem;C:\Windows\System32\WindowsPowerShell\v1.0;C:\Program Files\dotnet;D:\Program Files\Git\cmd;D:\Program Files\Git\bin;D:\Program Files\Git\mingw64\bin;C:\Program Files\Git\cmd;C:\Program Files\Git\bin;D:\Program Files\nodejs;C:\Program Files\nodejs;C:\Program Files\Docker\Docker\resources\bin;C:\Program Files\GitHub CLI" && dotnet build AgentAtrium.slnx && dotnet test AgentAtrium.slnx --no-build
```

Observed result:

```
Build succeeded. 0 failures (Počet chyb: 0), 16 warnings (existing NuGet advisory and compiler
warnings).
Test run for tests\AgentAtrium.Tests\bin\Debug\net10.0\AgentAtrium.Tests.dll (.NETCoreApp,Version=v10.0)
Passed! - Failed: 0, Passed: 3156, Skipped: 0, Total: 3156, Duration: 16 m 53 s
```

The process exit code was `0`.

## docs/TESTING.md

`docs/TESTING.md` was updated to match the verified behavior: the header/navigation inventory, account
menu Runs/Knowledge destinations, Preferences language/theme persistence, Supervisor/OpenCode modal,
panel boost/autonomy triggers, narrow project panel drawer/supervisor modal rows and the browser
verification reference now describe this implementation. No stale rows claiming Runs/Knowledge are in
the primary navigation or that the header owns theme/language/action triggers remain.

## Files and evidence

Repository changes: `AppHeader.razor`, `AppNavigation.razor`, `AccountMenu.razor`,
`AccountPreferences.razor` (new), `AccountPage.razor`, `ProjectPanel.razor`, `OpenCodePanel.razor`
(new), `SupervisorModal.razor` (new), `Home.razor`, `OfficePreview.razor`, localization catalogs,
`wwwroot/js/theme.js`, `web/src/app.css` + `wwwroot/app.css`, affected tests and `docs/TESTING.md`.

Evidence images and captions: `.agentatrium/evidence/manifest.json`.
