# New request clipboard paste — independent browser verification

Date: 2026-12-08 (run 5, attempt 15)
Verified build: `origin/dev` `d2cc27c` (merge of PR #73 `fix/circuit-receive-limit`)
Worktree: `D:\dev\agentatrium\.atrium\worktrees\70e77f7d068745e6af49f61df21059ec`

Verdict: **passed on the dev tip.** All five flows were re-run in a real Chrome session on
`origin/dev` `d2cc27c` with no local cherry-pick. A real 1920×855 screenshot pasted immediately
after opening the modal attaches without a composer click; an Explorer file pastes a FILE chip;
plain text lands at the caret with no attachment and no counter change; the five-attachment,
5 MB and 10 MB limits show their exact error text; removing a chip drops the counter; and the
listener is re-registered after closing and reopening the modal. The console and the server log
are clean. The pre-fix code path was reproduced first (see below) and fails exactly as reported.

The QA-authored delta is documentation only. The fix commits the previous attempt was missing are
merged into `dev`, so this branch carries no product code.

## What is on the verified build

```text
$ git rev-parse HEAD
d2cc27cead010ec3d2b8c671337067ef5d3535f0     # origin/dev, PR #73 merge

$ git log --oneline -1 -- src/AgentAtrium.Web/wwwroot/js/intake-paste.js
af2ce29 fix: attach clipboard files pasted anywhere in the intake modal

$ git log --oneline -1 -- src/AgentAtrium.Web/Infrastructure/BlazorCircuitTransport.cs
80a3200 fix: raise the circuit receive limit for pasted attachments

$ git merge-base --is-ancestor 80a3200 HEAD && git merge-base --is-ancestor 6b94057 HEAD
$ echo $?
0                                             # transport fix + its BlazorCircuitTransportTests
```

`80a3200` sets `HubOptions.MaximumReceiveMessageSize` to 32 MB through
`BlazorCircuitTransport.ConfigureHubOptions`; `6b94057` adds `BlazorCircuitTransportTests`; the
listener fix `af2ce29` puts the paste handler on `document` in the capture phase. Nothing was
cherry-picked, stashed or patched in this run; the only working-tree changes during the browser
check were temporary pre-fix checkouts, restored with `git checkout HEAD -- src tests`.

## Environment

| Item | Value |
|---|---|
| OS | Microsoft Windows 11 Pro 26H2, build `26300.9974` |
| Browser | Google Chrome `158.0.8127.108`, driven by the OpenCode `browse` extension `0.3.1` (CDP) |
| Viewport | 1920 × 855 CSS px, device pixel ratio 1 |
| Runtime | .NET SDK `10.0.403`, Node `v20.11.1`, PostgreSQL 17 (`agentatrium-db`, port 5433) |
| App | `http://localhost:5331`, `ASPNETCORE_ENVIRONMENT=Development`, SignalR log at `Debug` |
| Database | fresh `agentatrium_qa15` |
| Clipboard | the real Windows clipboard (PowerShell `System.Windows.Forms.Clipboard`, STA) |
| Screenshot | real 1920×855 screen capture, 211,987-byte PNG (`System.Drawing.CopyFromScreen`) |
| Paste | a real `Control+V` key event in Chrome; the app was never told about the paste another way |

## Commands

```bash
git fetch origin && git reset --hard origin/dev       # branch at d2cc27c, no cherry-pick

docker compose up -d --wait db
docker exec agentatrium-db psql -U agentatrium -d postgres \
  -c "DROP DATABASE IF EXISTS agentatrium_qa15;" -c "CREATE DATABASE agentatrium_qa15;"

dotnet build AgentAtrium.slnx                  # 0 errors, 6 warnings
dotnet run --project src/AgentAtrium.Web --no-launch-profile --no-build -- \
  --urls http://localhost:5331 \
  "--ConnectionStrings:Atrium=Host=localhost;Port=5433;Database=agentatrium_qa15;Username=agentatrium;Password=agentatrium;Timeout=3" \
  --Logging:LogLevel:Microsoft.AspNetCore.SignalR=Debug
# plus the seed overrides --AgentAtrium:Seed:IncludeDemoData=false
# --AgentAtrium:Seed:RepoPath=<this worktree> --AgentAtrium:Seed:ProjectName=AgentAtrium

# pre-fix listener (static asset only, no rebuild), restored before the fixed run
git show 4b1e3ed:src/AgentAtrium.Web/wwwroot/js/intake-paste.js \
  > src/AgentAtrium.Web/wwwroot/js/intake-paste.js
git checkout HEAD -- src/AgentAtrium.Web/wwwroot/js/intake-paste.js

# pre-fix transport (build without the hub receive limit), restored afterwards
git checkout e9a4a2e -- src/AgentAtrium.Web/Program.cs
rm src/AgentAtrium.Web/Infrastructure/BlazorCircuitTransport.cs \
   tests/AgentAtrium.Tests/Web/BlazorCircuitTransportTests.cs
git checkout HEAD -- src tests

node --test web/test/intake-paste.test.mjs
dotnet test AgentAtrium.slnx
```

Clipboard helpers (PowerShell, under `.agentatrium/qa15/`):

```powershell
# 1920x855 real screen capture, then put it on the clipboard as an image
.agentatrium/qa15/capture-shot.ps1
.agentatrium/qa15/clip-image.ps1 -Path ...\shots\shot-1920x855.png
# file copy (CF_HDROP), one file or several semicolon-separated
.agentatrium/qa15/clip-files.ps1 -Path ...\files\note-alpha.txt
.agentatrium/qa15/clip-files.ps1 -Path "...\note-beta.txt;...\note-gamma.txt;...\note-delta.txt;...\note-epsilon.txt;...\note-sixth.txt"
.agentatrium/qa15/clip-files.ps1 -Path ...\files\big-6mb.bin            # 6,291,456 bytes
.agentatrium/qa15/clip-files.ps1 -Path "...\big-a.bin;...\big-b.bin;...\big-c.bin"  # 4.5 + 4.5 + 2 MB = 11,534,336
.agentatrium/qa15/clip-text.ps1  -Text " BETA"
```

The browser steps used `browse`: `navigate` (reload with `ignoreCache`), `click`, `press
Control+V`, `type`, `eval` for `document.activeElement`, the chips, the counter, the textarea and
the error nodes, `screenshot`, and `console` for the error stream.

## Pre-fix reproduction

Both defects were reproduced on the code paths that shipped before the fix.

### A. Transport — the circuit dies before the component runs (pre-fix `e9a4a2e`)

Built with `src/AgentAtrium.Web/Program.cs` from `e9a4a2e` and no `BlazorCircuitTransport.cs`, so
the circuit keeps the SignalR default of 32 KB. The fixed listener was in place, so every paste was
sent.

| Pasted payload | Chips | Counter | Error text in the dialog | Console |
|---|---|---|---|---|
| 1920×855 screenshot (211,987-byte PNG) | none | `0/5 · max 10 MB` | `Failed to rejoin. Please retry or reload the page.` | `Error: Connection disconnected with error 'Error: Server returned an error on close: Connection closed with an error.'` |
| `big-6mb.bin` (6,291,456 bytes) | none | `0/5 · max 10 MB` | none — the circuit closed | same disconnect error |
| `big-a` + `big-b` + `big-c` (11,534,336 bytes) | none | `0/5 · max 10 MB` | none — the circuit closed | same disconnect error |

Server log (`SignalR` at `Debug`) for that run:

```text
$ grep -c "maximum message size of 32768B" .agentatrium/qa15/prefix-app.log
4
$ grep -n "The maximum message size" .agentatrium/qa15/prefix-app.log
1537: System.IO.InvalidDataException: The maximum message size of 32768B was exceeded. The message size can be configured in AddHubOptions.
1628: System.IO.InvalidDataException: The maximum message size of 32768B was exceeded. The message size can be configured in AddHubOptions.
```

(The other two are the 6 MB and 11 MB pastes; the first two are the screenshot paste and the
reconnect attempt that followed it.) So flows 1, 4b and 4c could not pass on the pre-fix transport:
no image chip, no 5 MB error, no 10 MB error — exactly the failure reported against `e9a4a2e`.
Evidence: `prefix-transport-1-screenshot-teardown.png`,
`prefix-transport-2a-6mb-teardown.png`, `prefix-transport-2b-11mb-teardown.png`.

### B. Listener — the paste is lost without a composer click (pre-fix `4b1e3ed`)

`src/AgentAtrium.Web/wwwroot/js/intake-paste.js` was restored to `4b1e3ed` (the parent of the
merged listener fix `af2ce29`) and the page was reloaded with the cache disabled; the served
module was asserted to be the pre-fix text. The pre-fix script registers `paste` on
`#intake-composer` only, so a paste that does not bubble through the composer is lost.
`note-alpha.txt` was on the clipboard.

| Step | `document.activeElement` | Chips | Counter | Textarea |
|---|---|---|---|---|
| Ctrl+V without clicking the composer | `BODY` (dialog title clicked) | 0 | `0/5 · max 10 MB` | length 0 |
| Click the composer, then Ctrl+V | `TEXTAREA` (`new-task-message`) | 1 (`FILE` `note-alpha.txt`) | `1/5 · max 10 MB` | length 0 |

This is the reported bug: the first paste does nothing until the user clicks the textarea. The
transport was already fixed in this build, so the only difference between the two rows is the
focus target. Evidence: `prefix-listener-1-nofocus-paste-lost.png`,
`prefix-listener-2-focused-paste-works.png`.

## Post-fix result, verified build `d2cc27c`

The dialog was opened with **New request**; the listener was asserted to be the fixed one
(`document.addEventListener` present, pre-fix comment absent) after a cache-busting reload.

| Flow | What was pasted | Focus / target at paste | Chips | Counter | Textarea | Error |
|---|---|---|---|---|---|---|
| 1 | 1920×855 screenshot (211,987-byte PNG) | textarea (auto-focused by the app; never clicked) | `image.png`, real 1920×855 preview | `1/5 · max 10 MB` | empty, length 0 | none |
| 2 | `note-alpha.txt` from Explorer (`CF_HDROP`) | `BODY` (dialog title clicked, outside the composer) | `FILE` `note-alpha.txt` | `2/5 · max 10 MB` | length 0 | none |
| 3 | plain text ` BETA` at caret 5 in `alpha omega` | textarea | 0 new (2 unchanged) | `2/5 · max 10 MB` (unchanged) | `alpha BETA omega`, caret 10 | none |
| 4a | five Explorer files at once | textarea | beta, gamma, delta, epsilon, sixth (5) | `5/5 · max 10 MB` | – | none |
| 4a | a sixth file on top of 5/5 | textarea | 5, unchanged | `5/5 · max 10 MB` | – | `At most 5 attachments are allowed.` |
| 4a | remove `note-beta.txt` with × | – | 4 | `4/5 · max 10 MB` | – | – |
| 5 | Close, reopen, paste `note-delta.txt` | textarea on reopen | 1 (`FILE` `note-delta.txt`) | `0/5` on reopen, `1/5 · max 10 MB` after paste | length 0 | none |
| 4b | `big-6mb.bin`, 6,291,456 bytes | textarea | 0 | `0/5 · max 10 MB` | – | `big-6mb.bin is larger than the 5 MB limit.` |
| 4c | 4.5 + 4.5 + 2 MB = 11,534,336 bytes | textarea | 2 (`big-a.bin`, `big-b.bin`) | `2/5 · max 10 MB` | – | `Attachments exceed the 10 MB total limit.` |

Removing the first two chips fell the counter `2/5 → 1/5 → 0/5`, one step per ×. The dialog closed
on **Close** (`document.querySelector('[role="dialog"]')` returned `null`) and reopened at `0/5`
with an empty textarea, so flow 5 proves the document listener was destroyed and re-registered.
On the fixed build the dialog and the circuit stayed alive through the screenshot, the 6 MB file
and the 11 MB paste; the 5 MB and 10 MB prompts reached the user instead of a disconnected page.

Evidence: `fixed-flow1-screenshot-chip.png`, `fixed-flow2-file-chip.png`,
`fixed-flow3-text-at-caret.png`, `fixed-flow4a-chips-removed.png`,
`fixed-flow4a-five-files.png`, `fixed-flow4a-sixth-error.png`,
`fixed-flow4a-remove-chip.png`, `fixed-flow4b-6mb-error.png`, `fixed-flow4c-11mb-error.png`,
`fixed-flow5-reopen-paste.png`.

## Console and server log

`browse.console` captured the tab's own console and uncaught errors for the whole fixed run, after
a cache-busting reload and `console start`.

- During the five flows the buffer stayed empty (`entries: []`, `lastSeq: 0`; every
  `errorsOnly` read returned `[]`). No application error, warning, uncaught exception or rejection
  was logged.
- Validation that the collector was live for the whole run: a deliberate
  `console.error('qa15-collector-probe')` and `console.warn('qa15-collector-probe-warn')` produced
  exactly two captured entries (types `error` and `warning`), then the buffer was cleared again.
- The same collector caught the pre-fix transport failure (`Connection disconnected with error…`),
  so it is proven to see this class of message.

The fixed-run server log on `:5331` (4,182 lines, SignalR at `Debug`) has no message-size or
disconnect line:

```text
$ grep -ci "maximum message size" .agentatrium/qa15/fixed-app.log
0
$ grep -ci "Connection disconnected\|Failed to rejoin\|Failed to resume" .agentatrium/qa15/fixed-app.log
0
```

## Automated tests

```text
$ node --test web/test/intake-paste.test.mjs
1..4
# tests 4
# pass 4
# fail 0

$ dotnet test AgentAtrium.slnx
Úspěšné!    - Neúspěšné:     0, Úspěšné:  1771, Přeskočeno:     0, Celkem:  1771, Doba trvání: 5 m 30 s
(0 failed, 1,771 passed, 0 skipped — includes the 3 BlazorCircuitTransportTests facts)

$ dotnet build AgentAtrium.slnx
    6 upozornění
    Počet chyb: 0
```

No app process was running for the build or the test run (the browser check app was stopped
first), so the `bin/Debug` assemblies were not locked.

## Files

- `docs/TESTING.md` — the automated `web/test/intake-paste.test.mjs` row now names its four cases
  and the command, and the clipboard-paste manual path no longer assumes the textarea must be
  focused first; it states the document listener, the 32 MB circuit limit
  (`BlazorCircuitTransport.MaximumReceiveMessageSize`) and every expected chip, counter and error
  text per step.
- `docs/INTAKE-PASTE-VERIFICATION.md` — this report.

`git diff origin/dev...HEAD` is documentation only; there is no product-code change in the QA
diff.
