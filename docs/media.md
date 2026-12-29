# Community media

[Media](https://new.globalconflicts.net/media) is public. Discord hosts the original photos and clips. The site records the creator, source IDs, media type, date, optional description, and mission. It never copies attachment bytes or persists signed CDN URLs. Opening an attachment checks that its post is still public before redirecting to a fresh [Discord attachment URL](https://docs.discord.com/developers/reference#signed-attachment-cdn-urls). A short memory cache is shared by files in one message. A previously shared signed URL can work until Discord expires it.

## Discord

Run **GC site operations → check-media** on `main` to inspect the production guild. **setup-media** creates the contributor role and two text channels under Arma Reforger, pins their Discord IDs, and registers two commands in that guild. It never grants a person access or imports older posts. It uses **Media**, **#media**, and **#media-alerts** when available. A name collision uses **GC Media**, **#gc-media**, or **#gc-media-alerts** respectively. The operation reports the names actually selected.

The existing website bot needs Server Members and Message Content intents, Manage Roles and Manage Channels for setup, and a position above the contributor role. The contributor role has no server-wide permissions. Everyone can read the two channels. The upload channel allows contributors to send attachments and use application commands. The bot needs message history, send, embed, and manage messages there and in the alert channel. Discord Administrators retain their normal override. The importer independently rechecks the contributor role. Never assign a generic staff role to creators for uploads.

1. Assign the contributor role in Discord. Post JPEG, PNG, WebP, GIF, AVIF, MP4, WebM or MOV attachments in the dedicated channel. Browser playback depends on the file codec. Spoilers, other file types, bot and webhook posts are excluded. An attachment description becomes its caption. General message text stays in Discord.
2. Use **Apps → Tag mission** on a post or type **/media**. The newest played missions come first. Today uses UTC. Search by mission or map, and use the optional post link for an older message. The default target is your latest upload. Replies are private. All files in a message share one tag.
3. On the website, open a post to see its creator, copy a link or change the tag. The mission page, account, and linked player profile show that creator's or mission's gallery. Signing in after an upload resolves credits through the verified Discord identity.

## Creator channels

In **Account → Media**, choose **Connect via Discord**. Discord must already have the channel under Connections. Only this explicit flow requests Discord's [connections scope](https://docs.discord.com/developers/resources/user#get-current-user-connections). It reuses the existing OAuth callback. Normal sign-in requests identify. The user must match the original website account, choose a verified channel, and confirm publication. Unconfirmed choices expire after five minutes. No provider user tokens are saved.

- **YouTube** uses the [public channel feed](https://developers.google.com/youtube/data/guides/push_notifications) for new uploads. Set `Media:YouTubeApiKey` with YouTube Data API v3 enabled for live status on feed entries. Scheduled entries are skipped with the API enabled. A stream absent from the feed cannot trigger a live alert.
- **Twitch** requires an application [client ID and secret](https://dev.twitch.tv/docs/authentication/getting-tokens-oauth/#client-credentials-grant-flow) for Helix. Set `Media:TwitchClientId` and `Media:TwitchClientSecret`. Without them users can choose a public link only. Enabling alerts later requires the creator's confirmation.
- Upload titles must contain **Reforger**, including **ArmaReforger**. Twitch live streams must use the **Arma Reforger** category. A currently active eligible stream can appear immediately. Older uploads are skipped. The website normally checks YouTube every five minutes and Twitch every two minutes. Provider outages delay updates. Live cards expire after ten minutes without confirmation.
- The site checks older uploads in small batches and retires unavailable videos and their announcements. With no YouTube API key, older videos use public oEmbed metadata, which cannot distinguish an unlisted video that still allows embedding. Disconnecting or removing a post takes it down from GC immediately. Metadata that cannot be refreshed for 28 days is hidden until it can be checked again.
- Add secrets to the private installation `appsettings.json` or corresponding environment variables such as `Media__TwitchClientSecret`. Restart the website after changes. See [example settings](examples/appsettings.example.json). Keep credentials out of Git, chat, and workflow inputs.

## Moderation

Admin, Developer, game staff, Staff and PR roles can manage media. Set `Discord:AdminRoleId`, `Discord:DeveloperRoleId`, `Discord:GameMasterRoleId`, `Discord:StaffRoleId`, and `Discord:PublicRelationsRoleId` to pin roles. Otherwise the site uses the existing unique-name staff lookups. Media access grants no other website privileges.

- **Manage → Remove post** hides a post immediately. For Discord uploads the operation also deletes the entire source message, including its other files and text. For YouTube and Twitch it removes the associated alert and gallery entry. A creator can also remove their own work.
- **Revoke Media role** removes only the dedicated role, stops automatic imports and closes live listings. Previous posts remain until individually removed. Reassignment requires a new opt-in for automatic imports. **Creators** also gives staff a way to revoke after a post was removed.
- **Disconnect** removes a channel's imported entries and alerts. The service records moderation actions, retries pending Discord deletions, and keeps removed source IDs from reappearing. Discord deletions and attachment edits are reconciled by the gateway and message lookups. `check-media` reports pending deletions and provider availability without publishing a message.

## Verification

The .NET suite requires a fresh, disposable loopback PostgreSQL database called `gc_media_test_` followed by a 32-character GUID. Create the empty gc_web and gc_worker login roles in the test cluster first. Run from the checkout root with the test connection string as the sole argument to `dotnet run --project scripts/tests/MediaTests --`. The suite migrates the empty database, grants runtime privileges, and exercises the real website OAuth and CSRF handlers against simulated providers and test-only HTTPS. It does not call Discord.

Run `node --test scripts/tests/media-ui.test.mjs` with jsdom 31 available on the Node module path for offline interface checks. Neither test dependency ships with the site.
