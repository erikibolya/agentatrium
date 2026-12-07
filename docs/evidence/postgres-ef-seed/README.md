# Verification: Postgres, EF Core, migrations and seed

Read-only verification of the M1 database foundation against `dev` at commit `7790f1a`.
No application code, migration, schema or seed data was changed; this report is the only
added file.

## Verdict

The existing implementation already satisfies the goal, and the main instance has the
equivalent (and more): the capability is a duplicate of shipped work. A fresh database
applies all 11 migrations and two consecutive seed runs leave byte-identical rows.

## Environment

- `.NET SDK 10.0.403`
- `postgres:17` (`PostgreSQL 17.11 (Debian 17.11-1.pgdg13+1)`)
- Worktree `D:\dev\agentatrium\.atrium\worktrees\01a24abddfd97bc088850d88b571e263`,
  HEAD `7790f1a`

## 1. Starting the local database

`docker-compose.yml` defines exactly the expected service: `postgres:17`, database/user/password
`agentatrium`, host port `5433`, named volume `agentatrium-pgdata`, `pg_isready` healthcheck.

```
$ docker compose up -d --wait db
 Volume 01a24abddfd97bc088850d88b571e263_agentatrium-pgdata Created
 Network 01a24abddfd97bc088850d88b571e263_default Created
 Container agentatrium-db Creating
 service:db:1 Error response from daemon: Conflict. The container name "/agentatrium-db" is
 already in use by container "dc0afec672ac1a0178bc892cea1f7a29496aea107812805039cd7a3a237dded3".
```

The main checkout's compose stack already runs the identical `db` service
(`com.docker.compose.project=agentatrium`, `config_files=D:\dev\agentatrium\docker-compose.yml`,
`Up 2 days (healthy)`, `0.0.0.0:5433->5432/tcp`). The worktree cannot start a second container
because the service pins `container_name: agentatrium-db`. Stopping the shared container was out
of scope, so the fresh-database proof used an isolated `postgres:17` server on port 5434:

```
$ docker run -d --rm --name atrium-verify-01a24abd \
    -e POSTGRES_DB=agentatrium -e POSTGRES_USER=agentatrium -e POSTGRES_PASSWORD=agentatrium \
    -p 127.0.0.1:5434:5432 postgres:17
$ docker exec atrium-verify-01a24abd psql -U agentatrium -d agentatrium -Atc \
    "select count(*) from information_schema.tables where table_schema='public'"
0
```

## 2. A fresh database applies every migration

The web host was started against the empty database. `DatabaseInitializer.StartAsync` runs
`db.Database.MigrateAsync()` and then `AtriumSeeder.SeedAsync(...)`:

```
$ ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS=http://127.0.0.1:5199 \
  ConnectionStrings__Atrium="Host=127.0.0.1;Port=5434;Database=agentatrium;Username=agentatrium;Password=agentatrium;Timeout=3" \
  dotnet run --project src/AgentAtrium.Web --no-build --no-launch-profile
```

```
      Applying migration '20261201123702_Initial'.
      Applying migration '20261201133909_M2QueueAndRuns'.
      Applying migration '20261202114527_M3ReviewAutonomy'.
      Applying migration '20261202121021_M3ProjectSettings'.
      Applying migration '20261202124402_M4WorkerRegistry'.
      Applying migration '20261202130226_M4WorkerBridge'.
      Applying migration '20261202154225_M5TaskDelegation'.
      Applying migration '20261203145324_AddTaskDependenciesAndWorkScope'.
      Applying migration '20261203165058_SupervisorConcurrencySettings'.
      Applying migration '20261204144126_InfrastructureAttemptBudget'.
      Applying migration '20261204180056_AddProjectArchivedAt'.
      AgentAtrium database is ready.
```

`__EFMigrationsHistory` then contains the same 11 ids in order, matching the 11 migration files
in `src/AgentAtrium.Infrastructure/Data/Migrations` (Designer/snapshot excluded).

## 3. Seeding twice is idempotent

`AtriumSeeder.SeedAsync` returns early when any project exists
(`if (await db.Projects.AnyAsync(cancellationToken)) return;`), so a second startup re-runs
migrations only and writes nothing.

The app was started twice against the same database. The supervisor poll/recovery intervals were
raised to 3600 s for this measurement so the deterministic seed path was measured in isolation;
the first cold start with the default 2 s poll had already demonstrated that the supervisor
`RestartAsync` path starts work, which is a separate feature, not the seed. Logs for both runs
show no `claimed task` lines.

Per-table exact row counts and full-row digests (`md5(string_agg(row::text, '|' ORDER BY row::text))`)
after run 1 and run 2:

| Table | Rows | MD5 of all rows (run 1 = run 2) |
|---|---|---|
| Agents | 6 | `740d6eacf766383ba53fdf5118be4fac` |
| Approvals | 1 | `5a76b3c44967bec7297e2856e9393046` |
| ProjectLoops | 1 | `169ab3e6a001eddfdde2449b9a20c056` |
| Projects | 1 | `e99a85e921e6e448398f8d327cfb5715` |
| Roles | 5 | `42fac3a8ca36840ace93965830a80757` |
| RunEvents | 10 | `8f4d68213daca49704ec2a493953dfa6` |
| Runs | 6 | `2f4c63bae2e07c0f4b7d0a2ee655ab15` |
| SupervisorSettings | 0 | `d41d8cd98f00b204e9800998ecf8427e` |
| TaskItems | 10 | `5ecc42e8156cd5b84393d001a633c2b5` |
| WorkerCommands | 0 | `d41d8cd98f00b204e9800998ecf8427e` |
| Workers | 0 | `d41d8cd98f00b204e9800998ecf8427e` |
| __EFMigrationsHistory | 11 | `d4c117ed282d36e559451f39d06157f8` |

```
$ diff run1-counts.txt run2-counts.txt && echo "IDENTICAL"
IDENTICAL
```

The second startup logged `0` lines of `Applying migration` and then
`AgentAtrium database is ready.` — nothing pending, nothing rewritten.

## 4. Build

```
$ dotnet build AgentAtrium.slnx
    12 upozornění
    Počet chyb: 0
Uplynulý čas 00:00:01.95
```

Exit code 0. The 12 warnings are pre-existing NU1900 (offline NuGet feed) and EF1002 texts in
tests, unrelated to this verification.

## 5. Tests

Full suite:

```
$ dotnet test AgentAtrium.slnx
Úspěšné!    - Neúspěšné:     0, Úspěšné:   987, Přeskočeno:     0, Celkem:   987,
              Doba trvání: 4 m 21 s - AgentAtrium.Tests.dll (net10.0)
```

Database namespace only (`--filter "FullyQualifiedName~AgentAtrium.Tests.Database"`):

```
Testovací běh byl úspěšný.
Celkový počet testů: 166
     Úspěšné: 166
 Celkový čas: 18,1638 Sekundy
```

Relevant passing tests include:

- `AtriumSeederTests.SeedAsync_WithoutOptions_KeepsTheDocumentedDefaults`
- `AtriumSeederTests.SeedAsync_LeavesExistingProjectsUntouchedOnARerun`
- `AtriumSeederTests.DatabaseInitializer_SeedsTheConfiguredProject`
- `QueueSchemaMigrationTests.MigrateAsync_OnAnEmptyDatabase_AppliesAllMigrationsWithoutPending`
- `QueueSchemaMigrationTests.Migration_OnTheRealDemoSeed_PreservesRowsAndCreatesOneLoopPerProject`
- `QueueSchemaMigrationTests.DownMigration_RemovesTheAddedTableColumnsAndIndexes`
- `PostgresHarnessTests.Fixture_AppliesInitialMigration` / `Fixture_RunsPostgres17`

## 6. The main instance already has the equivalent

The running compose database (`agentatrium-db`, `postgres:17`, port 5433) has the same 11-table
schema and the demo seed, plus data added by ongoing use: 4 projects, 5 roles, 6 agents,
12 tasks, 12 runs, 40 run events, 1 approval, 3 project loops.

## Observation outside this task's scope

The main-instance database applied the archive migration under its old id
`20261203172451_AddProjectArchivedAt`; commit `9900c1d` renamed the file to
`20261204180056_AddProjectArchivedAt` without changing its content. A read-only
`dotnet ef migrations list` against that database reports the current id as pending:

```
20261204180056_AddProjectArchivedAt (Pending)
```

Applying it to an installation that already has `Projects.ArchivedAt` would fail on the duplicate
column. This does not affect a fresh database (proved above) and is not repaired here because
this task forbids migration/schema changes; it should be handled separately before the next
deploy of `dev` to an existing database.
