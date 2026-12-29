# Global Conflicts website

On 64-bit Windows, double-click **Launch.cmd**. It checks for .NET 10 and PostgreSQL, downloads missing tools on first use, creates or starts the database, applies migrations and starts the website and worker. Player records live in **`data\postgres-data`**, uploaded maps in **`data\maps`**, and capture files in **`data\archive`** inside this folder. Run **Backup-Database.cmd** to create a dump in **`data\backups`**. See [storage locations, setup and restore](docs/database.md).

On each launch from a Git checkout of `main`, the launcher checks the commit on `origin/main`. It budgets 1.8 seconds for the network probe. Matching versions continue directly into normal startup. A newer commit fast-forwards a clean checkout before building. Offline launches, other branches and local changes use the installed source. On the IIS server, run Launch.cmd as administrator under the Windows account that initialized the database. When the HTTPS site for new.globalconflicts.net points at this checkout or its artifacts\web folder, the launcher installs or repairs Microsoft IIS hosting support as needed and deploys the website inside the checkout. That first successful launch also registers a background task. Push tested web changes to main from your development machine and wait for GitHub to publish the package. An operator can then open Diagnostics and select **Refresh from GitHub** to install it. See [checkout deployment](docs/windows-production.md#checkout-deployment-with-launchcmd).

The website serves public assets from `dist`. Its server code and routed HTML pages live in `src/GC.Web`. Edit only the private `appsettings.json` in the installation root for website settings. Defaults ship in the website binary. Configuration examples are in [docs/examples](docs/examples).

- [IIS deployment and updates](docs/windows-production.md)
- [Database, maps and backups](docs/database.md)
- [Website development and page width standard](docs/website.md)
- [Discord media, creator channels and moderation](docs/media.md)
- [Offline map import](docs/map-import.md) and [Workbench map export](docs/manual-map-import.md)
