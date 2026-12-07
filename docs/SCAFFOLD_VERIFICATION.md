# Scaffold verification (duplicate check)

**Date:** 2026-12-07
**Worktree:** `.atrium/worktrees/01a24abdd82f72caa155d3e5403e8ff5`
**Branch point:** `7790f1a` (`atrium/01a24abdd82f72caa155d3e5403e8ff5`), 85 commits behind `origin/dev` (`93f92c5`)
**Verdict:** the scaffold described by the task already exists on `dev` and passes every check.
Nothing was re-scaffolded and no source changed; the task is a duplicate.

## Scope

The task asked to prove that the solution layout, the Blazor Web project, the Tailwind/esbuild
pipeline and CI are in place, instead of building them again. This document records the commands
that were run from this worktree and what they printed.

## Environment

| Tool | Version |
| --- | --- |
| .NET SDK | 10.0.403 (`global.json` pins 10.0.403 with `rollForward: latestFeature`) |
| Node | v20.11.1 |
| npm | 10.2.4 |
| Postgres (local dev) | `agentatrium-db`, postgres:17, `localhost:5433` |

The .NET CLI on this machine is localized (cs-CZ), so its summary lines are Czech. They are quoted
verbatim below and translated where useful.

## 1. Build — `dotnet build AgentAtrium.slnx`

```
AgentAtrium.Core -> src\AgentAtrium.Core\bin\Debug\net10.0\AgentAtrium.Core.dll
AgentAtrium.Infrastructure -> src\AgentAtrium.Infrastructure\bin\Debug\net10.0\AgentAtrium.Infrastructure.dll
AgentAtrium.Worker.Core -> src\AgentAtrium.Worker.Core\bin\Debug\net10.0\AgentAtrium.Worker.Core.dll
AgentAtrium.Supervisor -> src\AgentAtrium.Supervisor\bin\Debug\net10.0\AgentAtrium.Supervisor.dll
AgentAtrium.Worker -> src\AgentAtrium.Worker\bin\Debug\net10.0-windows\AgentAtrium.Worker.dll
AgentAtrium.Web -> src\AgentAtrium.Web\bin\Debug\net10.0\AgentAtrium.Web.dll
AgentAtrium.Tests -> tests\AgentAtrium.Tests\bin\Debug\net10.0\AgentAtrium.Tests.dll

Vytváření sestavení bylo úspěšně dokončeno.
    4 upozornění
    Počet chyb: 0
```

**Exit status: 0** — all six projects from `AgentAtrium.slnx` (Core, Infrastructure,
Worker.Core, Supervisor, Worker, Web) plus the test project build with 0 errors. The 4 warnings
are the pre-existing `EF1002` diagnostics in `tests/AgentAtrium.Tests/Database/ProjectLifecycleTests.cs`
(`ExecuteSqlRawAsync` with interpolated SQL); they also appear in the CI build log and are not
introduced by this task. A no-op incremental build reports 0 warnings.

## 2. Tests — `dotnet test AgentAtrium.slnx`

```
Testovací běh pro tests\AgentAtrium.Tests\bin\Debug\net10.0\AgentAtrium.Tests.dll (.NETCoreApp,Version=v10.0)
Celkový počet testovacích souborů, které odpovídají zadanému vzoru: 1

Úspěšné! - Neúspěšné: 0, Úspěšné: 987, Přeskočeno: 0, Celkem: 987, Doba trvání: 5 m
```

**Exit status: 0** — 987 passed, 0 failed, 0 skipped in 5 minutes. The suite is not a stub: it
starts `postgres:17` through Testcontainers and covers the supervisor, queue and web paths.

## 3. Web assets — `npm ci --prefix web && npm run build --prefix web`

```
npm ci --prefix web
added 66 packages, and audited 67 packages in 9s
found 0 vulnerabilities

npm run build --prefix web
> npm run build:css && npm run build:js
> npx @tailwindcss/cli -i ./src/app.css -o ../src/AgentAtrium.Web/wwwroot/app.css --minify
≈ tailwindcss v4.3.5
Done in 122ms
> esbuild src/office-pixel.ts --bundle --format=esm --outfile=../src/AgentAtrium.Web/wwwroot/js/office-pixel.js --minify
  ..\src\AgentAtrium.Web\wwwroot\js\office-pixel.js  617.4kb
Done in 238ms
```

**Exit status: 0** for both commands. The generated artifacts exist and are non-empty:

```
src/AgentAtrium.Web/wwwroot/app.css              56 403 bytes
src/AgentAtrium.Web/wwwroot/js/office-pixel.js  632 240 bytes
```

The extra CI step was run too: `npm test --prefix web` → `# tests 8 / # pass 8 / # fail 0`,
**exit status 0**.

## 4. The web shell actually renders

```
ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/AgentAtrium.Web --no-build --urls http://127.0.0.1:5299
curl -s -D - http://127.0.0.1:5299/ -o home.html
```

```
HTTP/1.1 200 OK
Content-Type: text/html; charset=utf-8
Server: Kestrel
blazor-enhanced-nav: allow
X-Frame-Options: SAMEORIGIN
```

The server-rendered response is 51 761 bytes of Blazor markup (not just "the handler ran"):

```
<title>AgentAtrium — Board</title>
<h1 class="mt-2 text-[26px] font-semibold tracking-tight text-white lg:text-[32px]">AgentAtrium</h1>
href="/"  href="/projects"  href="/runs"  href="/settings"  href="/workers"
```

It contains the layout chrome (`AI operations floor`, `Active agents`, `Current task`, `Board`,
`Agents`, `Ctrl K`), the project switcher (`AgentAtrium`, `DEV`), and persisted task rows read back
from the database (`Design the office view — Blocked`, `Review the database schema — Review`,
`Wire the OpenCode event stream — Working`, …). That proves the Razor components, the `Assets[...]`
fingerprinting, the stylesheet and the data services are wired end to end.

Screenshots at 1440x900 (`board-1440.png`, `office-1440.png`) show the same pages painted. On
`/office` the canvas element reports 1080x733 with a live WebGL context and the scene paints the
office pack plus agent desks, so the Tailwind/esbuild bundles load in the running app.

## 5. CI

Latest runs for `dev` (`gh run list --branch dev`):

| Run | Head commit | Title | Status |
| --- | --- | --- | --- |
| [47796051029](https://github.com/erikibolya/agentatrium/actions/runs/47796051029) | `93f92c5` (current `dev` head) | Merge pull request #48 from erikibolya/chore/auto-sync-202612071059 | completed / success (7m4s) |
| [47790299130](https://github.com/erikibolya/agentatrium/actions/runs/47790299130) | `1981f69` | Merge pull request #47 from erikibolya/chore/worker-opencode-lanes | completed / success (4m8s) |
| [47696127529](https://github.com/erikibolya/agentatrium/actions/runs/47696127529) | `03d045f` | Merge pull request #45 from erikibolya/chore/auto-sync-202612062109 | completed / success (3m29s) |

The worktree's own HEAD commit (`7790f1a`) is green as well: `build-test` success and
`publish-image` success (2026-12-06T09:47Z / 09:48Z). Run 47790299130 shows
`build-test` → success and `publish-image` → success.

Every run on the branch is green: the run at the current `dev` head (`93f92c5`) finished with
`build-test` → success and `publish-image` → success (watched to completion, exit status 0), and
the two runs before it are green as well. CI covers the same build, test and web-asset steps that
were run locally above, plus the Komodo signing self-test and the office canvas tests.

## Gaps found

None in the repository. The solution, the Blazor shell, the Tailwind/esbuild pipeline, the office
canvas tests and the CI workflow are all present and green, which is what the task asked to prove.

One local, non-repository observation, recorded so nobody chases it as a scaffold bug: the shared
dev database on `localhost:5433` is drifted behind the code. Its `__EFMigrationsHistory` still has
`20261203172451_AddProjectArchivedAt` while the branch carries `20261204180056_AddProjectArchivedAt`
and the newer `AddAutonomyDomain` migrations, so `DatabaseInitializer` logs
`column "ArchivedAt" of relation "Projects" already exists`, rolls the migration batch back and
continues by design (`Database is unavailable; the board will report the read failure…`). The app
still starts and serves persisted board data. Recreating or re-migrating that local database is an
environment task, not part of this scaffold verification.
