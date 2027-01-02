# GC Workshop releases

Open [Administration → Workshop releases](https://new.globalconflicts.net/admin/workshop) with website developer access. **Prepare draft** works while the publisher is disconnected. It requests a fresh GitHub fetch on the server worker. A first fetch can take several minutes. GC Lobby uses main. Core, Units, Missions and Workshop use dev. Compare the linked commit with the intended release before approving.

## Check all five mods from the website

Select **Test all without publishing** to check Steam, compare the five GitHub sources and validate and pack every mod. No upload is possible during this test. The website starts one publisher in the signed-in Windows session using the GC Website Workshop task installed during deployment. It exits when the request finishes. You can leave the page and return to see the result. If a Steam update requires an account name, use the optional field on the page. Passwords and Steam Guard codes stay out of the website. An expired login may require reauthentication in SteamCMD.

Select **Check for updates** to check the public Steam builds and local manifests. The publisher installs missing or outdated apps, game first, and fetches the five configured branches. A Steam failure stops the run before publication. The dedicated server installation is left alone.

On the first scan, verify any estimated draft against the live version. Use **Mark commit as already live** only when that exact commit matches the current Workshop item. Otherwise test and publish the correct individual draft. This also applies after an update made outside the publisher.

GC Missions groups scenario changes under Added, Updated and Removed with counts. Missions with only a runtime addon list change share one line under Updated. Long lists show how many names were omitted in each section. For other releases and changes to shared mission content, the draft includes up to three highlights. Follow the GitHub comparison link for the full diff. Review shared changes and estimated comparisons before publishing.

**Publish changed mods** fetches the current branches again and uses generated notes. It skips unchanged files, unknown baselines, individual drafts and unverified uploads. A fresh scan replaces prior batch drafts. To keep your edits, check the boxes for up to five drafts and use **Publish selected**. The box beside **Mod** selects all available drafts. Review the precise commits and confirm any estimated comparisons. An edit by another operator or a changed GitHub branch can invalidate a selection.

## Open the source used in a build

On the server, expand the mod row and copy the Workbench project path. In Workbench use **Add Existing Project** and open that build’s `addon.gproj`. The project is an export of approved build inputs. Changes in this folder will not enter the next release. Make persistent edits in a normal Git working tree and push to the configured branch. The publisher fetches that branch into a bare Git repository at `%LOCALAPPDATA%\GC Workshop\<mod>.git`. Close the server editor before publishing.

## Uploads and retries

The publisher prepares Core, Lobby, Units, Missions and Workshop in dependency order. Missions can use the new Lobby files during validation. Once ready, the packages queue for a single Workbench upload slot. A timed-out mod waits while the next one starts. The publisher checks the live version again when the mod reaches the front of the queue. An error in one mod leaves the others eligible to upload. If release files changed before packing, review the refreshed draft and approve the new revision. Changes only to excluded files, such as the README or Lobby developer tools, leave the original approved commit pinned. Rewritten history requires review. A failed Steam update stops preparation for the whole batch.

The table shows the server version, the last Workshop check and each mod’s progress. Look for **Needs review** when the last live commit is unknown. **Up to date** describes the last comparison with Workshop. The game server can still have an older version until its next normal Workshop update. The page refreshes every six seconds. Open a mod to see its notes, GitHub comparison, estimated time from past verified uploads and recent activity.

For a reviewed **Lobby-only** website upload, one 30-minute deadline covers the entire process from the Steam check through Workshop confirmation. On timeout, the publisher waits for its own Workbench process to exit. After 30 seconds a fresh session checks tools, restages the approved source, validates scripts and rebuilds. A crash or transient upload failure can restart this sooner. Before resending, it verifies the same target against two fresh public Workshop checks. Pending Workshop versions, processing deadlines, changed release files and operator stops remain protected. The row shows the deadline. The retry count has no limit.

For other uploads, a stalled transfer times out after 12 minutes. When Workbench specifically reports that files were sent and Workshop is processing them, it can wait another 22 minutes for the result. If Workshop explicitly requests another upload after a processing timeout, the publisher checks the listing and retries. A completed transfer alone cannot mark a release as published. Timeouts, connection failures and transient service errors trigger a Workshop check and an increasing delay of 1, 2, 4 and then 5 minutes. Rate limits wait 5 minutes. Retries continue while the session is active and the prior Workshop version remains confirmed. If the public Workshop check times out, the publisher keeps checking and pauses new sends until the check succeeds. Each attempt uses the same approved commit, package, version and release reference. The publisher checks the source and server player count before sending.

If Workbench crashes or exits unexpectedly during upload, the publisher checks Workshop before relaunching it. A crash during validation or packing restarts that step with a separate log folder. Compilation and dependency errors still require a source fix. If the whole website publisher process disappears, the worker checks the exclusive desktop lease and reschedules only approved unfinished releases. Relaunches wait 30 seconds, then 1, 2, 4 and at most 5 minutes. They continue until the release is confirmed, explicitly stopped, changed on GitHub or blocked by a non-retryable error. A restart retains the release reference and any processing deadline. The page shows when it will restart.

When Workshop returns HTTP 400, check the reason on that mod’s row. If the upload service reports that this exact version is still processing, the publisher checks once a minute and waits at least the reported time plus one minute. The next mod can upload during that wait. A matching release reference confirms success. An unknown deadline, another version or an unrelated 400 requires review.

**Stop retries** applies to one mod. An upload already running can still finish. When it stops with an unverified result, use **Resume retries** on the same row to explicitly re-enable that approved release. The publisher checks for late success and honors processing deadlines first. When Workshop reports a pending or successful submission, the publisher checks for confirmation every 30 seconds and slows to every two minutes after 30 minutes. A temporary GitHub failure or an unavailable player count pauses new sends for a minute. These checks do not count as upload attempts. It holds an uncertain submission for **Recheck** so it cannot be queued again by another scan. Check the listing and the attempt log before confirming failure. Contributor, authentication, package and version errors need operator attention. The website shows the reason when it can identify one. Raw Workbench output stays on the operator host.

If Workbench times out, the publisher uses the process result even when the console log is still locked. The site operations task can recover a previously approved timeout from the older publisher only when the recorded timer, approval, prior version and log evidence match. Recovery retains the release reference, commit, notes and target version. It checks Workshop twice before another send. A stop request, access denial, changed commit or unrelated verification hold prevents automatic resubmission.

## Optional manual publisher and initial host setup

A site owner can explicitly request **retry-approved-lobby** from the production operations workflow for a previously reviewed Lobby hold. It requires the original approved Git commit, target version, exact build ID and UTC stop timestamp, a matching expired Workshop hold, a first-attempt request from the repository owner and the most recent job within 24 hours. A new stop invalidates the request. It cannot create a new approval, change the notes or select a different mod. The usual website **Resume retries** control remains available to signed-in administrators.

Use the website host's normal Windows operator account. Keep SteamCMD in `C:\steamCMD` or set GC_STEAMCMD_ROOT to its directory. The default SteamCMD library places the game and Tools alongside each other in `steamapps\common`. For initial setup or a manual update from Command Prompt replace YOUR_STEAM_USERNAME with the account name.

```cmd
C:\steamCMD\steamcmd.exe +login YOUR_STEAM_USERNAME +app_update 1874880 +app_update 1874910 +quit
```

Use the same SteamCMD installation and Windows profile on each run. Enter passwords and Steam Guard approvals directly in SteamCMD. Keep Steam Guard on. The launcher remembers only the username in `%LOCALAPPDATA%\GC Workshop\steam-user.txt`. Set GC_STEAM_USER to change it. SteamCMD and Workbench manage their own sign-ins. Protect the Windows profile and SteamCMD folder. Expired sessions can require interactive authentication.


If the server reports **Couldn't find any compatible adapter**, run **Start-Workbench.cmd** to open Workbench with DirectX WARP available. It looks in the SteamCMD library first, then the default Steam desktop library. The publisher also passes [Bohemia's -enableWARP option](https://community.bistudio.com/wiki/Arma_Reforger%3AStartup_Parameters#enableWARP) during validation, packing and upload. It permits CPU rendering when no supported graphics adapter is available. Close the manual editor before starting the publisher. The game client can stay closed.

1. On the managed IIS host, use the interactive Windows account that set up the website. Install stable Arma Reforger and Arma Reforger Tools as above. Steam desktop installations without SteamCMD support individual jobs only. Keep the GC collection and dependencies current in the game. For a custom cache set GC_WORKSHOP_ADDONS to the addons directory containing the Workshop folders.
2. Sign into Steam. In stable Workbench use **Workbench → Link** and sign in to Bohemia. The owner of each listing adds this Bohemia email under Contributors. Accept invitations through **Workbench → Check Pending Invitation**. Check access to the existing listings, then close Workbench. Keep Steam running.
3. Run **Start-Workshop.cmd** from the website checkout. Press Enter for TEST. Leave this console open and use **Test package** on a draft. Look for a successful package in the draft and check the console if Workbench needs attention.
4. Disconnect with Ctrl+C while idle. Start again and type **PUBLISH** to accept new approvals. The site cannot turn this mode on. Review the notes, then select **Publish update** and confirm. The worker stages the pinned commit again, validates scripts, packs and checks the archive, and checks for players before calling Workbench. For a batch, use the table at the top of the page.
5. Wait for **published** and the new Workshop version. Do not requeue an uncertain upload. Use **Recheck Workshop** to match the release reference in the public changelog. Only confirm failure after independently checking the listing and Workbench logs. A new session recovers interrupted builds and flags interrupted uploads for verification.

One desktop session owns the batch. Keep the session logged in. Restart it after website upgrades to load the new worker. The website never receives Steam or Bohemia credentials. The launcher reads the existing local worker connection using the enrolled Windows identity. Scheduled worker and IIS never run Workbench. No initial mod creation, automatic publishing on push or game server restarts are performed.

## Release records

Each verified release records the commit, Workshop version, UTC timestamps, requester, approver and notes. The next comparison starts there. A first release or a manual Workshop update has no known Git commit. The draft estimates a baseline from the Workshop version creation time and first-parent Git history. Confirm it before publishing. A branch older than the Workshop version may roll back content.

Mission comparisons use header resource IDs, names, authors, player counts and changed world layers or matching mission scripts. Shared changes can affect more scenarios than these paths identify. Other mods use non-merge commit subjects. Edit or shorten the draft as necessary. The uploader appends a commit and unique release reference, and fixes the next patch version before the first upload.

Local logs, staged sources and packages live under %LOCALAPPDATA%\GC Workshop in a per-build folder. Each upload attempt has its own upload-N log directory. Archive or remove completed build folders when no job is active. Leave the bare Git caches in place. If the Workshop page format changes, comparisons or verification will stop until its reader is updated.

[Bohemia account and contributor setup](https://community.bistudio.com/wiki/Arma_Reforger%3APublishing_Process) · [Workbench startup parameters](https://community.bistudio.com/wiki/Arma_Reforger%3AStartup_Parameters)
