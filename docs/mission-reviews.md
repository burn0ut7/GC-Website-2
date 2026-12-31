# Mission reviews

Review a mission once from its [catalog page](https://new.globalconflicts.net/missions), a new Discord after-action post or `/review`, or GC Lobby's debrief. Confirming a thumb saves a permanent choice. Linking Discord and Steam to the same GC account is sufficient. There is no playtime, attendance or Discord role requirement. Reviews do not influence the next-mission ballot.

The public totals are anonymous. Only a signed-in owner gets their choice. The site and Discord recheck both links and account standing at submission. The dedicated game server supplies the connected player's Steam ID and the current scenario GUID. A client cannot supply either field to the other interfaces.

* `GET /api/catalog/{id}/reviews` returns counts, state and the current account's choice. Responses are private and uncached.
* `POST /api/catalog/{id}/reviews` requires a website login, CSRF token and a JSON vote of `up` or `down`. A duplicate returns 409 with current totals. There is no edit or delete operation.
* `POST /api/v1/catalog/reviews` uses the same server-held bearer credential as game control, with `scenario` (16 hex digits), `steamId` (a string) and `vote` (`status`, `up` or `down`). The server reads the returned state on success, including for duplicates.
* The bot registers the command with the GC guild on connection. A public thumb only opens an ephemeral confirmation. Only the invoking Discord user can confirm their choice. Pre-existing posts are unchanged.

The database enforces uniqueness for each catalog mission and scenario GUID, by both GC user and Steam identity. Replays, concurrent submissions and relinking cannot overwrite or repeat the original choice. Apply migration 074 and runtime grants before publishing clients. The runtime role can only read and insert reviews.
