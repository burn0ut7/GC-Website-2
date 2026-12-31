# GC Workshop releases

Open [Administration → Workshop releases](https://new.globalconflicts.net/admin/workshop) with website developer access. **Prepare draft** works while the publisher is disconnected. It requests a fresh GitHub fetch on the server worker. A first fetch can take several minutes. Only the five registered repositories and their dev branches are eligible. Compare the linked commit with the intended release before approving, especially for Lobby where development can be ahead on main.

## Connect the publisher

1. On the managed IIS host, use the interactive Windows account that set up the website. Install stable Arma Reforger and Arma Reforger Tools in Steam. Keep the GC collection and dependencies current in the game. For a custom cache set GC_WORKSHOP_ADDONS to the addons directory containing the Workshop folders.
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
