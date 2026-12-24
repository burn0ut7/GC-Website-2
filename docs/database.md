# Website storage and recovery

## Where player data lives

PostgreSQL stores player accounts, linked identities, mission history and statistics. The website's `ConnectionStrings:Gc` setting selects the database. Its physical files live on the PostgreSQL host. Copying a website release to IIS transfers application files only.

The website release includes the PostgreSQL migrations in `GC.Web.dll`, runtime grants, and PowerShell backup and restore tools. In production, PostgreSQL can run on a separate host or as a hosted service with its own startup, failover, and backup policies. The website and capture worker use separate runtime logins to the same database. The database, archive, uploaded maps, and authentication keys live in persistent storage outside the release.

With `Launch.cmd`, player records live in **`GC-Website-2\data\postgres-data`**. The same `data` folder holds maps, capture archives, authentication keys and backups. For IIS, use the same layout under a stable installation parent, for example `C:\GC\Web2\data\postgres-data` beside `C:\GC\Web2\web` and `C:\GC\Web2\worker`. Choose that database directory when provisioning the PostgreSQL service. IIS release switches then reuse the same storage.

For an existing installation, connect to the website's configured database as a PostgreSQL administrator and run:

```sql
SELECT current_database(), current_setting('data_directory');
```

Changing the connection string selects a database. Moving existing player records to a new server requires a database backup and restore as described below.

## First launch on Windows

1. On 64-bit Windows, double-click `Launch.cmd`. It reuses installed .NET 10 and PostgreSQL tools or downloads verified Windows binaries into `data\tools`. First-time downloads require internet access. A missing Microsoft Visual C++ runtime can prompt for administrator approval. To select an existing PostgreSQL installation, set `GC_POSTGRES_BIN` to its bin folder.
2. On a fresh checkout the launcher creates gc_website2, sets up separate website and worker logins, applies schema migrations and grants, then starts both applications. Future launches reuse the database and apply pending migrations. Allow the first build to finish.
3. Open the printed website address. Visit /api/ready to check schema readiness. Discord, Patreon, Steam and game capture each require their own configuration. See docs/windows-production.md for connections and the game profile handoff.

The default storage root is the checkout's `data` folder. Git and publish exclude runtime data. The tracked seed catalog under `data\mission-catalog` ships with the application. To choose a private folder outside the checkout, set `GC_WEBSITE_DATA` before first launch and use the same setting for backups. `GC_WEBSITE_PORT` sets the initial PostgreSQL port (otherwise the first available port starting at 55432). Later launches reuse the saved port. A previous managed installation under `%LOCALAPPDATA%\GCWebsite\Website2` is detected before creating a new one. To relocate it, stop its cluster and copy its complete storage with the encrypted setup file under the same Windows account. For an external database, use a logical backup and restore. Set `Storage:Managed` to true for a migrated managed installation that also keeps explicit private web and worker connections.

| Contents | Default managed location |
| --- | --- |
| Database files (accounts, missions, session data and scheduler) | postgres-data under the storage root |
| Database dumps | backups under the storage root |
| Private capture payloads | archive under the storage root |
| Uploaded map packages | maps under the storage root |
| Authentication key ring when enabled | keys under the storage root |
| Launcher login settings | setup.xml under the storage root, encrypted for the launching Windows user |
| Private integration settings if configured | appsettings.json and appsettings.Worker.Local.json or the host's secret store |

In Administration → Storage and backups, Developer-role users can see the configured database host, name and available storage paths. A remote PostgreSQL data directory is on the database server. Managed providers may expose its location only through their console. Capture workers can also have private settings on a separate host. Back up the worker's actual archive and unacknowledged game profile outboxes.

## Existing database or IIS installation

Launch.cmd respects an existing website connection. The managed launcher creates its own database only when no database connection or legacy cluster root is configured. dotnet run starts the web process alone. For a custom PostgreSQL host, use the Windows production guide to create the deployer and runtime logins. Supply ConnectionStrings__Gc with the dedicated database name and owner credential in the deployment shell. The owner needs access to the postgres maintenance database and CREATEDB for initial creation, or have the provider pre-create the database.

    dotnet .\artifacts\web\GC.Web.dll --setup-database
    psql -X -h HOST -U gc_owner -d gc_website2 -v ON_ERROR_STOP=1 -f scripts\Grant-Runtime-Access.sql

Check each exit code before starting the services. This command creates a missing database and applies pending migrations. Use --migrate alone for a pre-created database on a restricted provider. Remove the owner credential from the deployment shell. Configure the web and worker connections independently using gc_web and gc_worker. Give the capture worker and website access to the same private archive. Set Storage__BackupDirectory if you want Administration to display your chosen backup destination. Keep that setting in sync with your backup job.

## Move production to a separate PostgreSQL service

Use the tools in the published website package from a Windows administration machine that can reach the source and destination. Take a fresh logical backup if the source is healthy. If using an earlier backup, record its cutoff and reconcile delivery receipts and archived payloads before resuming ingestion.

1. Rehearse from a backup. Set `PGHOST`, `PGPORT`, and `PGUSER` for the destination and use `PGSSLMODE=verify-full` and the provider CA for a remote service. Set `PGPASSFILE` or use the password prompt. Use a database owner with permission to create a database from `template0`.
2. From the extracted website package run `.\scripts\Restore-Database.ps1 -Backup D:\GCBackups\website-TIMESTAMP.dump -TargetDatabase gc_website2_restore`. The script creates a fresh database and loads the backup in a single transaction. It stops if the database name already exists. For providers that require a pre-created database, follow the isolated restore procedure below.
3. Run `dotnet .\GC.Web.dll --migrate` with the destination owner's private `ConnectionStrings__Gc`. Provision the two runtime logins and run `scripts\Grant-Runtime-Access.sql` against the destination as owner. Verify the restored account and recording history and both runtime logins before cutover.
4. Pause website and worker writes for the final backup and restore. Keep the game capture spool and persistent storage paths. Update both runtime connections, clear the launcher's local database selection, and enroll the IIS updater without a managed database task. Disable the old local watchdog after the switch succeeds. Verify `/api/ready`, the worker heartbeat and backlog, and a known signed-in playback. Preserve the source database and archives until delivery receipts and history are reconciled.

## Managed database backup

Run Backup-Database.cmd while PostgreSQL is running. The command prints the full path to the timestamped custom-format dump after checking its archive index. Include the corresponding capture files when copying it offsite. To choose another folder, run scripts\Backup-Database.ps1 -Destination D:\GCBackups. For a legacy LocalPostgresRoot installation, the same shortcut reads the configured host, port and database, uses that installation's PostgreSQL tools, and writes under LocalPostgresRoot\backups. Supply the postgres administrator password at the prompt, or set PGUSER to your backup role and use its password file. An enrolled managed IIS checkout schedules the capture backup at 03:00 host time and runs it once on enrollment. Other installations can run the command on their own schedule.

The capture snapshot consists of the dated dump, its adjacent `.dump.manifest`, and the `backups/archive` files named in that manifest. The script reads the receipt table from the dump itself and verifies each immutable batch with SHA-256. Daily snapshots reuse verified backup copies. Keep the whole backups directory together for occasional encrypted offsite copies. A dump without its completed manifest does not qualify for profile cleanup. Monitor free space for accumulated dumps and new batches.

After a successful scheduled snapshot, the worker reconciles the four configured capture folders against projected receipts in both the dump and the current database. It checks the game filename, game bytes, live archive and backup bytes. Only matching acknowledged payloads are removed. Ready files, unmatched historical data, server identity, and failed or unprocessed batches stay in the profile. Website Diagnostics reports backup completion or failure. A busy capture folder is retried on the next backup.

To recover into a new database and a new archive directory, pass `-CaptureDestination D:\GCRecovery\archive` to Restore-Database.ps1 with the matching dump. It compares the reconstructed manifest with the saved one, restores the matching payloads, and checks their hashes. Apply migrations and grants, then check a known mission and replay. Maps, keys, credentials and pending game files require the separate site backup described below.

## Configured database backup

On a host with matching PostgreSQL tools, use the backup role with read access to every website schema and table. Use a protected password file or the interactive password prompt. Set the actual server, database and port first.

    $env:PGHOST='127.0.0.1'
    $env:PGPORT='5432'
    $env:PGDATABASE='gc_website2'
    $env:PGUSER='gc_owner'
    .\scripts\Backup-Database.ps1 -External -Destination D:\GCBackups

For a recoverable site snapshot, pause website and worker writes, dump the database, and snapshot the corresponding archive, maps, authentication keys, private configuration and pending game files. Resume services after the snapshot. Keep encrypted off-host copies, including your production role provisioning and credentials. PostgreSQL dumps omit cluster-wide roles. Preserve the Windows service identity or its key recovery material for DPAPI-protected application keys.

## Windows process protection

The enrolled checkout updater checks for a PostgreSQL access violation in the last 24 hours. On the affected managed installation it can enable Windows Arbitrary Code Guard for the full path of the bundled PostgreSQL 17.12 executable. It verifies the package fingerprint and running cluster first and leaves existing application policies alone. IIS has no permission to change this setting. The setting persists across restarts and affects newly created processes. Existing processes keep their previous settings until they exit. Recheck compatibility before changing distributions or enabling JIT compilation.

The first attempt records a snapshot in `postgres-protection.json` under the managed data root. The authenticated `check-postgres` operation returns it under `protection`. Compare its UTC time with fresh Application errors. The separate `probe` entry is the earlier baseline. A failed trace leaves the policy in place. If every version probe fails or the listener rejects every check, the installer turns off only the setting it just enabled. Review the snapshot and Windows Exploit Protection settings before retrying. A successful probe does not establish host integrity. Investigate any evidence of process tampering independently.

After protection is applied, the updater checks a disposable cluster once on a random loopback port with a separate password. It confirms the policy on the test supervisor, then opens 64 sequential connections to run a fixed query. It never loads a backup. The `workload` snapshot in `check-postgres` reports the last test stage, completed queries, server log fault count and shutdown confirmation. It also counts website PostgreSQL processes at sampling time by whether they predate the change or have the policy confirmed. Check the snapshot date before interpreting these counts. Failed clusters are retained under `postgres-check-*` for local investigation.

On subsequent deployments the `serving` sample checks the supervisor identified by the current cluster PID file and its running children. It verifies the executable, data directory, port and start time. `guarded` counts processes with dynamic code blocking enabled. `unconfirmed` counts those for which the check could not confirm enforcement. `older` indicates processes predating installation of the policy. Historical `verification` and `activation` snapshots counted processes by executable path and can include unrelated instances. No restart is scheduled by these checks.

The serving report also checks the latest 512 [Windows Arbitrary Code Guard enforcement events](https://learn.microsoft.com/en-us/defender-endpoint/exploit-protection#review-exploit-protection-events-in-windows-event-viewer) since the supervisor started. The count in `codeBlocks` includes events matched by exact executable path or a current PostgreSQL process in this cluster. `servingCodeBlocks` counts just the current processes matched by PID and lifetime. Native device paths from exited processes may not match. A null count means no usable reading. A zero count means no matching events in the sample. An enforcement event shows that Windows blocked dynamic code. It cannot identify who initiated it.

## Restore and verify

After IIS enrollment, one Windows scheduled task owns database startup. Boot, periodic checks, interactive launches and package deployments all use that task. An unenrolled checkout runs the same procedure directly. A stopped cluster starts through pg_ctl with the saved data directory, port and a fresh log in data/postgres-logs. Windows pg_ctl starts the server with a restricted token. The launcher grants the installing account modify access to this log directory. For a running cluster, the task checks the PID file, executable, process start time, port and readiness before setup connects and applies migrations. Package deployments refresh the installed database task helper.

PostgreSQL replays its write-ahead log on normal startup after an interruption. A wait timeout can expire while recovery continues. The launcher checks the verified supervisor and polls its loopback listener for up to two more minutes. During crash recovery a ready PID file can coexist with a server that temporarily rejects connections. If the supervisor exits during that wait, the launcher takes the stopped-cluster startup path. Interrupted database setup steps, including transactional migrations, each receive a recovery check and a bounded retry window. If startup itself crashes and pg_ctl confirms the cluster has stopped, the same invocation checks for orphans and retries once. Configuration and port errors surface immediately. A legacy temporary-port marker is retired after successful startup on the configured port. If the old temporary-port server is still running, the launcher waits for a check to find it ready before requesting a fast shutdown and returning to the configured port. [PostgreSQL 17 server startup](https://www.postgresql.org/docs/17/server-start.html), [pg_ctl status and timeouts](https://www.postgresql.org/docs/17/app-pg-ctl.html), [Windows log handling in pg_ctl](https://github.com/postgres/postgres/blob/REL_17_STABLE/src/bin/pg_ctl/pg_ctl.c)

For a failed start, read data/postgres-recovery-error.log for the command exit code and both log paths. data/postgres-control.log contains controller errors. The per-start server log records errors once PostgreSQL can write. Status 3 from pg_ctl status means the server was stopped when checked. The controller and server messages distinguish failures such as access denied, a port conflict or a startup-process crash. An accepting listener alone cannot establish database authentication or schema readiness. [pg_isready exit statuses](https://www.postgresql.org/docs/17/app-pg-isready.html)

PostgreSQL 17 on Windows names its shared-memory block from the data directory. A different port still refers to the same block. When a stopped cluster still has this block open, Launch.cmd and the enrolled task check all PostgreSQL postmaster child roles for verified orphans. The role reported by PostgreSQL is recorded for diagnosis. Recovery eligibility uses the same ownership checks for every role. Recovery verifies the PostgreSQL executable, process start time, exited parent, cluster status, listeners, and ownership of the exact Windows memory section. A verified orphan is recorded in data/postgres-recovery.log and terminated. Once the section is released, startup continues on the configured port. A remaining or unidentified holder keeps the database start pending. An access violation in the log establishes a process crash; the Windows Application event and any crash dump provide evidence about the faulting module. [PostgreSQL 17 Windows shared-memory implementation](https://github.com/postgres/postgres/blob/REL_17_STABLE/src/backend/port/win32_shmem.c)

The website still has to pass its authenticated database and schema check to accept a release. A failed local setup collects crash evidence in `data/postgres-diagnostic.log`. For a separate diagnostic cluster and backup restore rehearsal, run `scripts/Test-ManagedPostgres.ps1 -Bin <postgres-bin> -DataRoot <storage-root> -IsolationTest`. Keep any `data/postgres-isolation-latest.dmp` private.

1. Use an isolated PostgreSQL instance. Provision the website role names and choose a new empty database. For a fresh managed installation, run Launch.cmd once to create its logins, stop the web and worker, and restore into a separately named empty database on that cluster. Keep the original database available until you verify recovery.
2. With PGHOST, PGPORT and PGUSER set to the restore administrator, run the following commands. Stop if either fails.

       createdb -T template0 gc_restore_check
       pg_restore --exit-on-error --single-transaction --no-owner -d gc_restore_check D:\GCBackups\website-TIMESTAMP.dump

3. Restore the matching archive, maps and key ring to private folders. Supply the recovered integration settings and point the isolated web and worker connections at gc_restore_check. Reapply runtime grants as the restored objects' owner. Use a separate rehearsal game profile and disable external delivery, Discord and Patreon jobs during verification.
4. Check /api/ready, open a known mission and play, and verify an archived recording and an uploaded map. A readable dump index alone does not verify recovery. The managed setup.xml can be decrypted only under its original Windows identity and machine. On another host use fresh logins and the logical dump.

Reference: https://www.postgresql.org/docs/current/backup-dump.html

## Replay retention

With telemetry processing enabled, the worker checks hourly for recordings whose latest server receipt is at least 60 days old. Only recordings with every received batch successfully projected qualify. This includes abandoned recordings without a closing batch. A fresh segment has its own recording ID.

Each run unlists up to 16 recordings and queues their files in the same transaction. An hour of grace lets an in-progress backup copy its files. Subsequent runs process up to 8,192 queued batches each. The worker verifies hashes before removing active archive files and matching delivered copies in the configured server's Lobby2Telemetry directory. Files awaiting delivery or failing validation stay queued for retry. Check the replay-retention heartbeat in capture diagnostics and worker logs for deferred counts.

Stats, session events including kills, mission history, admin logs and independent backup snapshots are outside this policy. Preserve backup objects referenced by retained manifests.
