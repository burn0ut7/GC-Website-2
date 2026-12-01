# Website storage and recovery

## Where player data lives

PostgreSQL stores player accounts, linked identities, mission history and statistics. The website's `ConnectionStrings:Gc` setting selects the database. Its physical files live on the PostgreSQL host. Copying a website release to IIS transfers application files only.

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
| Private integration settings if configured | appsettings.Local.json and appsettings.Worker.Local.json or the host's secret store |

In Administration → Storage and backups, Developer-role users can see the configured database host, name and available storage paths. A remote PostgreSQL data directory is on the database server. Managed providers may expose its location only through their console. Capture workers can also have private settings on a separate host. Back up the worker's actual archive and unacknowledged game profile outboxes.

## Existing database or IIS installation

Launch.cmd respects an existing website connection. The managed launcher creates its own database only when no database connection or legacy cluster root is configured. dotnet run starts the web process alone. For a custom PostgreSQL host, use the Windows production guide to create the deployer and runtime logins. Supply ConnectionStrings__Gc with the dedicated database name and owner credential in the deployment shell. The owner needs access to the postgres maintenance database and CREATEDB for initial creation, or have the provider pre-create the database.

    dotnet .\artifacts\web\GC.Web.dll --setup-database
    psql -X -h HOST -U gc_owner -d gc_website2 -v ON_ERROR_STOP=1 -f scripts\Grant-Runtime-Access.sql

Check each exit code before starting the services. This command creates a missing database and applies pending migrations. Use --migrate alone for a pre-created database on a restricted provider. Remove the owner credential from the deployment shell. Configure the web and worker connections independently using gc_web and gc_worker. Give the capture worker and website access to the same private archive. Set Storage__BackupDirectory if you want Administration to display your chosen backup destination. Keep that setting in sync with your backup job.

## Managed database backup

Run Backup-Database.cmd while PostgreSQL is running. The command prints the full path to the timestamped custom-format dump after checking its archive index. Copy it off-host. To choose another folder, run scripts\Backup-Database.ps1 -Destination D:\GCBackups. For a legacy LocalPostgresRoot installation, the same shortcut reads the configured host, port and database, uses that installation's PostgreSQL tools, and writes under LocalPostgresRoot\backups. Supply the postgres administrator password at the prompt, or set PGUSER to your backup role and use its password file. No backup schedule is installed.

## Configured database backup

On a host with matching PostgreSQL tools, use the backup role with read access to every website schema and table. Use a protected password file or the interactive password prompt. Set the actual server, database and port first.

    $env:PGHOST='127.0.0.1'
    $env:PGPORT='5432'
    $env:PGDATABASE='gc_website2'
    $env:PGUSER='gc_owner'
    .\scripts\Backup-Database.ps1 -External -Destination D:\GCBackups

For a recoverable site snapshot, pause website and worker writes, dump the database, and snapshot the corresponding archive, maps, authentication keys, private configuration and pending game files. Resume services after the snapshot. Keep encrypted off-host copies, including your production role provisioning and credentials. PostgreSQL dumps omit cluster-wide roles. Preserve the Windows service identity or its key recovery material for DPAPI-protected application keys.

## Restore and verify

On Windows, `Launch.cmd` checks the managed PostgreSQL connection before stopping the existing website processes. A successful authenticated `SELECT 1` lets startup proceed immediately, even if the log contains earlier crashes. If the check fails and the log records a native process crash, the launcher shows the latest crash and matching Windows application event. It tests the installed database binaries with a temporary cluster on another loopback port. When that test passes and a managed backup exists, it rehearses restoring the newest backup into the temporary cluster. The test prints its result and keeps its server log in `data/postgres-isolation-test.log`. Production continues using its configured database.

On a native crash, startup also checks the managed installation's bin executables and DLLs against the pinned Windows package and runs eight standalone version probes. A version probe that crashes isolates a failure before PostgreSQL opens a cluster. If PostgreSQL produces a minidump during the temporary cluster test, startup keeps the latest one at `data/postgres-isolation-latest.dmp`. Keep dumps private because they can contain process memory.

1. Use an isolated PostgreSQL instance. Provision the website role names and choose a new empty database. For a fresh managed installation, run Launch.cmd once to create its logins, stop the web and worker, and restore into a separately named empty database on that cluster. Keep the original database available until you verify recovery.
2. With PGHOST, PGPORT and PGUSER set to the restore administrator, run the following commands. Stop if either fails.

       createdb -T template0 gc_restore_check
       pg_restore --exit-on-error --single-transaction --no-owner -d gc_restore_check D:\GCBackups\website-TIMESTAMP.dump

3. Restore the matching archive, maps and key ring to private folders. Supply the recovered integration settings and point the isolated web and worker connections at gc_restore_check. Reapply runtime grants as the restored objects' owner. Use a separate rehearsal game profile and disable external delivery, Discord and Patreon jobs during verification.
4. Check /api/ready, open a known mission and play, and verify an archived recording and an uploaded map. A readable dump index alone does not verify recovery. The managed setup.xml can be decrypted only under its original Windows identity and machine. On another host use fresh logins and the logical dump.

Reference: https://www.postgresql.org/docs/current/backup-dump.html
