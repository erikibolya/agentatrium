# Database backup and restore

The production AgentAtrium database is the PostgreSQL 17 container
`agentatrium-preview-postgres-1` (database `agentatrium`, role `atrium`). It is backed up as a
custom-format logical dump; there is no WAL/PITR. A dump protects against volume loss, an accidental
`DROP` and a failed migration, but it cannot restore to an arbitrary second within the day.

## Nightly backup

Holly root cron runs `backup-db.sh` at 00:45 UTC:

```cron
45 0 * * * /mnt/user/appdata/agentatrium/backup-db.sh >> /mnt/user/appdata/agentatrium/backup-db.log 2>&1
```

The script writes to the Kopia-backed directory
`/mnt/user/ProgramDataHDD/Kopia/lukas/db_backups/agentatrium/`:

- `agentatrium-YYYYMMDDTHHMMSSZ.dump` — `pg_dump --format=custom`;
- the same name with `.sha256`;
- dumps older than 14 days are deleted.

Kopia keeps 14 daily and 8 weekly snapshots for `/app/db_backups/agentatrium` and uploads them to
the configured rclone repository. The first snapshot was created on 2026-12-10 and a full restore
into a throwaway database was verified (167 tasks, 592 runs, 46 migrations, knowledge tables).

## Manual dump

```bash
TS=$(date -u +%Y%m%dT%H%M%SZ)
OUT=/mnt/user/ProgramDataHDD/Kopia/lukas/db_backups/agentatrium/agentatrium-$TS.dump
docker exec -i agentatrium-preview-postgres-1 \
  pg_dump -U atrium -d agentatrium --format=custom --no-owner --no-privileges > "$OUT"
sha256sum "$OUT" > "$OUT.sha256"
docker exec -i agentatrium-preview-postgres-1 pg_restore --list < "$OUT" | head
```

Take a manual dump before a migration that changes or removes data, and before a manual database
repair. The deploy gate does not take a pre-migration dump yet; the nightly dump is the current
restore point.

## Restore drill

Restore into a **new** database; never restore over `agentatrium` while the app is running.

```bash
OUT=/mnt/user/ProgramDataHDD/Kopia/lukas/db_backups/agentatrium/agentatrium-YYYY....dump
TEMP=agentatrium_restore_verify_$(date -u +%Y%m%d%H%M%S)

docker exec agentatrium-preview-postgres-1 createdb -U atrium "$TEMP"
docker exec -i agentatrium-preview-postgres-1 \
  pg_restore -U atrium -d "$TEMP" --no-owner --no-privileges --exit-on-error < "$OUT"

docker exec agentatrium-preview-postgres-1 psql -U atrium -d "$TEMP" -tAc \
  'select (select count(*) from "TaskItems"), (select count(*) from "Runs"),
          (select count(*) from "__EFMigrationsHistory")'

docker exec agentatrium-preview-postgres-1 dropdb -U atrium "$TEMP"
```

A successful `pg_restore` plus plausible counts is the drill. Do not point the app at the restored
database; it is a verification copy only.

## Restore after a real loss

1. Stop the app (or leave it draining/failed; it must not write during the restore).
2. Recreate the database (or use the existing empty one) and restore the chosen dump with
   `pg_restore --exit-on-error`.
3. Start the app; startup applies any migrations newer than the dump.
4. Verify `/api/health/ready` reports `status=ok`, then check the board counts and the newest tasks.
5. Record the incident and take a fresh dump immediately after the restore.

The app startup now fails loudly when a migration cannot be applied; a deploy that leaves the app
unreachable is a failed deploy, not a healthy old schema.
