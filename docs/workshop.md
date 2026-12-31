# GC Workshop releases

Open [Administration → Workshop releases](https://new.globalconflicts.net/admin/workshop) with website developer access. **Prepare draft** works while the publisher is disconnected. It requests a fresh GitHub fetch on the server worker. A first fetch can take several minutes. Only the five registered repositories and their dev branches are eligible. Compare the linked commit with the intended release before approving, especially for Lobby where development can be ahead on main.

## Check all five mods from the website

Select **Test full workflow** to check Steam, compare the five GitHub sources and validate and pack every mod. No upload is possible during this test. The website starts one publisher in the signed-in Windows session using the GC Website Workshop task installed during deployment. It exits when the request finishes. You can leave the page and return to see the result. If a Steam update requires an account name, use the optional field on the page. Passwords and Steam Guard codes stay out of the website. An expired login may require reauthentication in SteamCMD.

Select **Prepare drafts** to check the public Steam builds and local manifests. The publisher installs missing or outdated apps, game first, and fetches the five dev branches. A Steam failure stops the run before publication. The dedicated server installation is left alone.

On the first scan, verify any estimated draft against the live version. Use **Mark commit as already live** only when that exact commit matches the current Workshop item. Otherwise test and publish the correct individual draft. This also applies after an update made outside the publisher.

GC Missions groups scenario changes under Added, Updated and Removed with counts. Missions with only a runtime addon list change share one line under Updated. Long lists show how many names were omitted in each section. For other releases and changes to shared mission content, the draft includes up to three highlights. Follow the GitHub comparison link for the full diff. Review shared changes and estimated comparisons before publishing.

**Check & publish changed mods** performs a fresh scan and uses generated notes. It skips unknown baselines and unchanged release files. A Core update alone cannot trigger a Units release. The order is Core, Lobby, Units, Missions, Workshop. Any upload that cannot be verified stops subsequent uploads. Batch runs replace prior batch drafts. Use individual publish for edited notes. Finish or discard pending individual drafts before a batch.

## Timing and progress

Each card shows the publication date reported by Workshop at the latest successful comparison or verification. The estimate averages that mod's measured, verified publishes from the start of the build through upload and confirmation. Waiting for approval, Steam updates, test builds, failed attempts and later manual verifications do not count. The last test build is shown separately. Existing releases without measured durations do not contribute to the average.

During a run, the page refreshes every six seconds. The remaining time subtracts elapsed build time from the average. Batch estimates include confirmed changed mods and show when only some have timing data. Recent activity retains the latest 40 status changes for the run and each job. Recognized SteamCMD update percentages refer to the current Steam step. Raw authentication output stays off the site.

## Optional manual publisher and initial host setup

Use the website host's normal Windows operator account. Keep SteamCMD in `C:\steamCMD` or set GC_STEAMCMD_ROOT to its directory. The default SteamCMD library places the game and Tools alongside each other in `steamapps\common`. For initial setup or a manual update from Command Prompt replace YOUR_STEAM_USERNAME with the account name.

```cmd
C:\steamCMD\steamcmd.exe +login YOUR_STEAM_USERNAME +app_update 1874880 +app_update 1874910 +quit
```

Use the same SteamCMD installation and Windows profile on each run. Enter passwords and Steam Guard approvals directly in SteamCMD. Keep Steam Guard on. The launcher remembers only the username in `%LOCALAPPDATA%\GC Workshop\steam-user.txt`. Set GC_STEAM_USER to change it. SteamCMD and Workbench manage their own sign-ins. Protect the Windows profile and SteamCMD folder. Expired sessions can require interactive authentication.


If the server reports **Couldn't find any compatible adapter**, run **Start-Workbench.cmd** to open Workbench with DirectX WARP available. It looks in the SteamCMD library first, then the default Steam desktop library. The publisher also passes [Bohemia's -enableWARP option](https://community.bistudio.com/wiki/Arma_Reforger%3AStartup_Parameters#enableWARP) during validation, packing and upload. It permits CPU rendering when no supported graphics adapter is available. Close the manual editor before starting the publisher. The game client can stay closed.

1. On the managed IIS host, use the interactive Windows account that set up the website. Install stable Arma Reforger and Arma Reforger Tools as above. Steam desktop installations without SteamCMD support individual jobs only. Keep the GC collection and dependencies current in the game. For a custom cache set GC_WORKSHOP_ADDONS to the addons directory containing the Workshop folders.
2. Sign into Steam. In stable Workbench use **Workbench → Link** and sign in to Bohemia. The owner of each listing adds this Bohemia email under Contributors. Accept invitations through **Workbench → Check Pending Invitation**. Check access to the existing listings, then close Workbench. Keep Steam running.
3. Run **Start-Workshop.cmd** from the website checkout. Press Enter for TEST. Leave this console open and use **Test package** on a draft. Look for a successful package in the draft and check the console if Workbench needs attention.
4. Disconnect with Ctrl+C while idle. Start again and type **PUBLISH** to accept new approvals. The site cannot turn this mode on. Review the notes, then select **Publish update** and confirm. The worker stages the pinned commit again, validates scripts, packs and checks the archive, and checks for players before calling Workbench. Publish dependencies first, then dependents, and the collection last when its manifest changed.
5. Wait for **published** and the new Workshop version. Do not requeue an uncertain upload. Use **Recheck Workshop** to match the release reference in the public changelog. Only confirm failure after independently checking the listing and Workbench logs. A new session recovers interrupted builds and flags interrupted uploads for verification.

The desktop agent processes one job at a time. Keep the session logged in. Restart it after website upgrades to load the new worker. The website never receives Steam or Bohemia credentials. The launcher reads the existing local worker connection using the enrolled Windows identity. Scheduled worker and IIS never run Workbench. No initial mod creation, automatic publishing on push or game server restarts are performed.

## Release records

Each verified release records the commit, Workshop version, UTC timestamps, requester, approver and notes. The next comparison starts there. A first release or a manual Workshop update has no known Git commit. The draft estimates a baseline from the Workshop version creation time and first-parent Git history. Confirm it before publishing. A branch older than the Workshop version may roll back content.

Mission comparisons use header resource IDs, names, authors, player counts and changed world layers or matching mission scripts. Shared changes can affect more scenarios than these paths identify. Other mods use non-merge commit subjects. Edit or shorten the draft as necessary. The uploader appends a commit and unique release reference, and relies on Workbench's automatic version increment.

Local logs, staged sources and packages live under %LOCALAPPDATA%\GC Workshop in a per-build folder. Archive or remove completed build folders when no job is active. Leave the bare Git caches in place. If the Workshop page format changes, comparisons or verification will stop until its reader is updated.

[Bohemia account and contributor setup](https://community.bistudio.com/wiki/Arma_Reforger%3APublishing_Process) · [Workbench startup parameters](https://community.bistudio.com/wiki/Arma_Reforger%3AStartup_Parameters)

## Manual PC fallback

Workshop remains the normal release and join path. In Administration → Workshop releases, select the projects that should come from GitHub and choose **Build private ZIP**. This uses SteamCMD, the installed dependency collection and the registered dev branches. It bypasses Workshop comparison, upload and confirmation, preserves existing drafts and never changes the production game host. With an incompatible Lobby branch, leave Lobby unchecked to use the installed version on each machine. Verify those versions match before testing.

1. Review the listed commits and SHA-256. Download the private ZIP and PowerShell updater. Use the command shown on the build from Downloads on the test host and client. Select the real game addons folder. The updater validates the ZIP and resolves dependencies recursively from the GC Workshop collection and selected projects.
2. Choose J for junctions or C to copy dependencies. Linked folders share subsequent Workshop changes. Copies need additional disk space. Each setup creates a separate directory in the current account’s LocalAppData under GlobalConflicts\Manual. Save the generated launch-options.txt. Keep the dedicated server’s normal profile and config unchanged.
3. Test on an isolated host. Append the generated options and -server "worlds/MP/MPTest.ent" to ArmaReforgerServer.exe. Never combine -config with -addons. The local mode ignores the production settings, including access controls. Restrict access to test peers at the network boundary before launch. The 1.9.0.42 test listened on all interfaces on UDP 2001 even with -port 27863. Verify the listening address and port in console.log. Use the client’s own generated options, direct-connect, check the mounted projects and play a representative mission. The separate profile may need its own Lobby configuration. A successful ZIP build alone does not demonstrate multiplayer compatibility.
4. After the test passes, choose **Enable manual downloads**. The public Server mods page and the latest Windows updater offer that exact build. The browser installer and ordinary Workshop update still use the regular catalog. Players should first sync normal dependencies, then rerun the updater and select M. The manual ZIP includes only the selected GC projects. It contains no Workshop publishing manifest. The Windows updater checks SHA-256, identities and the active build before installation.
5. To roll back, select another retained build and repeat setup on both sides, or choose **Return to Workshop**, remove the manual launch options and resume normal hosting. The switch stops new public downloads. It does not delete player files or stop existing sessions. The three latest packages and any older active package are kept in PostgreSQL. Account for this storage in backups.

For a repeatable offline check run the WorkshopTests project with --manual against a disposable publisher_test database with the Workshop and manual package migrations. Run scripts/tests/Test-ManualMods.ps1 on Windows for both dependency modes.
