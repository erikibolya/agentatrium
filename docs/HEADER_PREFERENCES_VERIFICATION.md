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
  Runs, Knowledge, and Account). The board main area (`data-testid="board-main"`) is shrinkable
  (`min-w-0`) and clips stray horizontal paint (`overflow-x-hidden`), and the board tablist wraps inside
  the narrow content width (`max-w-full flex-wrap`, height 84 px, buttons on two rows); the measured
  board-main `clientWidth` equals `scrollWidth` at both widths (390 px: 390 = 390; 360 px: 360 = 360),
  with no child overflowing the main rect (360 px tablist client/scroll width 318 = 318; 390 px 348 =
  348). At 360 px the old 17 px horizontal scrollbar across the bottom of `<main>` is gone. Below `md`
  the primary navigation wraps onto its own full-width second header row (`order-3 w-full`, header
  height 91 px), so all five destinations stay fully visible without clipping or horizontal scrolling
  at both widths: at 390 px the slot is 358 px client / 358 px scroll width and every link is inside the
  slot; at 360 px the slot is 328 px client / 328 px scroll width and every link is inside the slot
  (`nav-board` 29–85, `nav-office` 89–140, `nav-designs` 144–208, `nav-audits` 212–265, `nav-metrics`
  269–329). The desktop 1440 px header remains one 64 px row with the five links between the brand and
  the project/account controls. The fixed Project trigger (`project-panel-toggle`) and fixed Supervisor
  trigger (`supervisor-modal-trigger`) stay within the viewport and do not overlap at 360 px.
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
| Narrow Board / Office | 390×844, 360×640 | `overflow:false`; board main has no horizontal scrollbar (`mainScrollWidth === mainClientWidth`: 390/390 at 390 px, 360/360 at 360 px), no child extends past the main rect, and the board tabs wrap on two rows inside the content width; navigation on its own full-width second header row with all five links fully visible (`allVisible:true`, slot 358 px at 390 / 328 px at 360, `navScrollWidth === slotClientWidth`); header switcher/account controls inside viewport; fixed Supervisor trigger and Project toggle both visible and non-overlapping at 360 px; Project drawer opened (`data-narrow-open="true"`, `project-panel-drawer-open`, backdrop), boost/autonomy/close visible inside viewport; supervisor modal opened within viewport and closed by backdrop/Escape; account popover stays inside viewport (profile, Runs, Knowledge, admin and sign-out entries inside the 360 px screen). |
| Narrow other routes | 390×844, 360×640 | `/designs`, `/audits`, `/metrics`, `/runs`, `/knowledge` all reported `overflow:false` (`scrollWidth === clientWidth`), kept the shared header with all five navigation links fully visible, and `/account` kept Preferences/Profile without overflow. |

## Automated regression coverage added/adjusted

- `tests/AgentAtrium.Tests/Web/SimplifiedUiRegressionTests.cs` — browser/rendering regression fence for
  the five-destination header inventory and removed header controls, the narrow wrapped full-width
  navigation row with compact link padding and generated `.md\:flex-1` rule, the board main
  `min-w-0 overflow-x-hidden overflow-y-auto` shrink/clip contract with `max-w-full flex-wrap` board
  tabs and their compiled CSS, `/account` Preferences language forced load and theme JS/localStorage
  persistence, and Supervisor/OpenCode modal trigger, live values, Escape/close/backdrop behavior.
- `tests/AgentAtrium.Tests/Web/ShellLayoutRenderingTests.cs` — desktop 64 px `min-h-16` header row,
  wrapped narrow navigation slot classes, generated `.md\:flex-1` CSS, and the same DOM across Board,
  Office, Runs and run detail.
- `tests/AgentAtrium.Tests/Web/AccountMenuTests.cs` — Runs/Knowledge destinations with selected project.
- `tests/AgentAtrium.Tests/Web/LocalizationRenderingTests.cs` — Preferences language switching, forced
  full load, persistence and Czech/English copy; header has no language/theme switch.
- Updated stale assertions in `ShellLayoutRenderingTests`, `RunPageRenderingTests`, `HomeLiveRenderingTests`,
  `ResponsiveLoopSurfaceRenderingTests`, `OfficeRingLegendDialogTests`, `ProjectPanelOpenCodeRenderingTests`,
  `TemporaryBoostFlowTests`, `KnowledgePageRenderingTests`, `ProjectSwitcherTests`, `TwoRoleExperienceTests`,
  and `UiPolishContractTests` to the new information architecture.

## Exact build and test command and result

Run from the task worktree (the official verify command is run by the supervisor after this run):

```
set "PATH=C:\Windows\System32;C:\Windows;C:\Windows\System32\Wbem;C:\Windows\System32\WindowsPowerShell\v1.0;C:\Program Files\dotnet;D:\Program Files\Git\cmd;D:\Program Files\Git\bin;D:\Program Files\Git\mingw64\bin;C:\Program Files\Git\cmd;C:\Program Files\Git\bin;D:\Program Files\nodejs;C:\Program Files\nodejs;C:\Program Files\Docker\Docker\resources\bin;C:\Program Files\GitHub CLI" && dotnet build AgentAtrium.slnx && dotnet test AgentAtrium.slnx --no-build
```

Observed in this verification pass:

```
dotnet build AgentAtrium.slnx
Build succeeded.
    39 warnings (existing NuGet advisory and compiler warnings)
    Počet chyb: 0
Uplynulý čas 00:00:17.41

dotnet test AgentAtrium.slnx --no-build --filter "FullyQualifiedName~SimplifiedUiRegressionTests|FullyQualifiedName~ShellLayoutRenderingTests"
Úspěšné! - Neúspěšné: 0, Úspěšné: 13, Přeskočeno: 0, Celkem: 13, Doba trvání: 13 s

dotnet test AgentAtrium.slnx --no-build --filter "FullyQualifiedName~AgentAtrium.Tests.Web"
Úspěšné! - Neúspěšné: 0, Úspěšné: 1205, Přeskočeno: 0, Celkem: 1205, Doba trvání: 7 m 58 s
```

The full project verify command is owned by the supervisor and runs after this task run; the
previously recorded full-suite run on the base UI changes passed 3156 tests with 0 failures, and the
entire Web rendering/API slice including the narrow-header additions is green at 1205/1205 above.

## docs/TESTING.md

`docs/TESTING.md` was updated to match the verified behavior: the header/navigation inventory, the
below-`md` wrapped full-width navigation row and compact link padding at 390/360 px, desktop 64 px
geometry, account menu Runs/Knowledge destinations, Preferences language/theme persistence,
Supervisor/OpenCode modal, panel boost/autonomy triggers, narrow project panel drawer/supervisor modal
rows and the browser verification reference now describe this implementation. No stale rows claiming
Runs/Knowledge are in the primary navigation or that the header owns theme/language/action triggers
remain. The only header-specific test grep hits for removed controls are `Assert.DoesNotContain`
assertions; `run-audit-button` and `autonomy-open` assertions are in page/panel tests, not header tests.

## Files and evidence

Repository changes: `AppHeader.razor`, `AppNavigation.razor`, `AccountMenu.razor`,
`AccountPreferences.razor` (new), `AccountPage.razor`, `ProjectPanel.razor`, `OpenCodePanel.razor`
(new), `SupervisorModal.razor` (new), `Home.razor`, `OfficePreview.razor`, localization catalogs,
`wwwroot/js/theme.js`, `web/src/app.css` + `wwwroot/app.css`, affected tests and `docs/TESTING.md`.

Evidence images and captions: `.agentatrium/evidence/manifest.json`.
