# Global Conflicts website

On 64-bit Windows, double-click **Launch.cmd**. It checks for .NET 10 and PostgreSQL, downloads missing tools on first use, creates or starts the database, applies migrations and starts the website and worker. Player records live in **`data\postgres-data`**, uploaded maps in **`data\maps`**, and capture files in **`data\archive`** inside this folder. Run **Backup-Database.cmd** to create a dump in **`data\backups`**. See [storage locations, setup and restore](docs/database.md).

On each launch from a Git checkout of `main`, the launcher checks the commit on `origin/main`. It budgets 1.8 seconds for the network probe. Matching versions continue directly into normal startup. A newer commit fast-forwards a clean checkout before building. Offline launches, other branches and local changes use the installed source. IIS uses the [background startup updater](docs/windows-production.md#automatic-website-updates).

The website serves public assets from `dist`. Its server code and routed HTML pages live in `src/GC.Web`. Keep private configuration in the installation root. Configuration examples are in [docs/examples](docs/examples).

- [IIS deployment and updates](docs/windows-production.md)
- [Database, maps and backups](docs/database.md)
- [Website development and page width standard](docs/website.md)
- [Offline map import](docs/map-import.md) and [Workbench map export](docs/manual-map-import.md)
