# Mission reviews

Link Discord and Steam to the same GC account. You can review each mission once on its [catalog page](https://new.globalconflicts.net/missions), in the GC Lobby debrief, or through a Discord after-action post or `/review`. There is no attendance, playtime or role requirement. Reviews are separate from the next-mission ballot.

## Privacy and editing

Votes appear only in the totals. A public comment can be up to 300 characters. Select **Post anonymously** in the game or on the website to show **Anonymous** instead of your GC name, including for admins. Avoid identifying details in the text. Discord's comment form is named. Its confirmation is private.

Use **Edit review** on the website or in the debrief to change the thumb, comment or attribution. Publishing a formerly anonymous comment under your name requires confirmation. Switching a named comment to anonymous cannot undo earlier views. **Delete review** permanently removes the vote and comment. On the website, open **Edit review** to find **Delete review**. After deleting your own review, you can submit a new one. Moderator removals remain blocked.

The database retains the account and Steam link to enforce ownership and one review per mission across clients, reimports and replays. The dedicated server supplies the connected player's Steam ID and the current scenario. The website and game server process this information privately. The owner editor requires both original identities. Hidden or restricted accounts cannot publish comments.

## Moderation

Website admins can remove other people's reviews from the comments list. In-game **Moderate reviews** requires a current game admin login and a linked website administrator account. The game moderation feed shows only the comment text. Neither surface allows moderators to rewrite reviews. Activity logs identify the moderator and mission, and omit anonymous author identities and comment text.

## API

* `GET /api/catalog/{id}/reviews` returns totals and private owner state. Responses are uncached. A current owner receives a revision, anonymity setting and any saved comment.
* `POST /api/catalog/{id}/reviews` requires a signed-in account and CSRF token. Use `up` or `down` with an optional `comment` and `anonymous`. Use `edit-up` or `edit-down` with the latest `revision`, explicit `anonymous` and replacement text. Empty text withdraws the comment. Use `delete` with just the revision. Conflicting submissions return 409. The legacy `comment` action can attach a first comment.
* `GET /api/catalog/{id}/reviews/comments?offset=0` lists up to 20 comments. Anonymous entries expose only a day and a separate opaque comment ID. `DELETE /api/catalog/{id}/reviews/moderation/{comment}` removes another person's review as an administrator. The older `DELETE /api/catalog/{id}/reviews/comments/{comment}` withdraws only the comment. Both require CSRF validation.
* `POST /api/v1/catalog/reviews` uses the server's bearer credential, 16-digit hexadecimal scenario GUID, Steam ID and vote action. Use `status` to read, the same owner actions to write, or `moderate` and `remove` with an offset and the selected target for moderation. Inspect the returned state and conflict flag, since Reforger reads response bodies only on success.

Apply migrations through 093 and the runtime grants before updating game clients. Existing named reviews stay named. The runtime role can update vote, attribution, revision, text and removal fields. It cannot change the review owner, linked Steam ID or creation time.
