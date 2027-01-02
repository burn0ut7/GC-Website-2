# Website project boundaries

Use only `main` for this website repository. Make, test, commit and push all website changes directly on `main`. Do not create or use side branches.

This repository owns the website and its offline map extractor. Website source, builds, packages, installation, configuration, and runtime dependencies are independent from Lobby2 and Reforger MCP.

Do not link source files from sibling projects or bundle MCP into the website. Optional developer tools may be used through an explicitly defined API; they are not application dependencies. Existing API data contracts are allowed.

# Page navigation

Do not add Back buttons, return arrows, parent-page links styled as back navigation, or calls to `history.back()` on any website page. Use the web browser's built-in Back button. Preserve normal browser history for drill-downs and keep filters in the URL where practical. Previous and next controls for pagination, media, and timeline playback still belong to their respective views.

# Website launch on the game host

The operator reported that Arma Reforger was already running when the website launch stalled during managed PostgreSQL setup. The operator resolved the issue, and the cause remains unconfirmed. If this recurs, check whether the game server is running and review `data/postgres.log` and `data/postgres-diagnostic.log` before retrying. Keep the game server running unless the operator has authorized an interruption.

# Website release verification

The production website at https://new.globalconflicts.net is the acceptance environment for website changes. Test the affected behavior locally, then commit and push the verified changes to GitHub. Confirm GitHub published the package. Deploy each published website update to production and verify it without asking the operator to choose the timing. Check that production serves the intended Git SHA at /api/health, reports database readiness at /api/ready, and that the affected feature works on the live site.

For signed-in features, use an authorized production session or ask the user to confirm the result in theirs. Report exactly what was verified and keep the feature check open until it passes.

Use `main` for GC Lobby (burn0ut7/gc-lobby). Use the `dev` branch for the other Global Conflicts mod repositories, including mission headers, companion catalogs, addon metadata and launch inputs. Use `main` when GitHub confirms that `dev` is absent. The standalone GC training repository may use `master` if both branches are absent.
