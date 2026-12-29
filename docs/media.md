# Community media

[Media](https://new.globalconflicts.net/media) is public. Discord hosts the original photos and clips. The site records the creator, source IDs, media type, date, optional description, and mission. It never copies attachment bytes or persists signed CDN URLs. Opening an attachment checks that its post is still public before redirecting to a fresh [Discord attachment URL](https://docs.discord.com/developers/reference#signed-attachment-cdn-urls). A short memory cache is shared by files in one message. A previously shared signed URL can work until Discord expires it.

## Discord

Run **GC site operations → check-media** on `main` to inspect the production guild. **setup-media** uses the existing **#media** channel. It pins the **Media** role and **#media-alerts**, preserves existing #media access and topic text, adds a publication notice and registers both mission commands. Only new uploads from Media role members are eligible. No old posts are imported. The migration retires the former bot-created #gc-media only after checking its pinned ID, topic, permissions and empty message history.

The existing website bot needs Server Members and Message Content intents, Manage Roles and Manage Channels for setup, and a position above the contributor role. The Media role has no server-wide permissions. It can send attachments and use application commands in #media. Staff can manage messages in both media channels. The bot needs message history, send, embed, and manage messages there. The importer independently rechecks the contributor role, including when a Discord administrator posts.

1. In Discord, right-click the member and select **Roles → Media**. Upload a JPEG, PNG, WebP, GIF, AVIF, MP4, WebM or MOV file in **#media**. It appears on the website automatically. Browser playback depends on the file codec. Spoilers, other file types, bot and webhook posts are excluded. An attachment description becomes its caption. General message text stays in Discord.
2. Use **Apps → Tag mission** on a post or type **/media**. The newest played missions come first. Today uses UTC. Search by mission or map, or enter an exact, unique mission name. The optional post link targets an older message. The default target is your latest upload. Replies are private. All files in a message share one tag.
3. On the website, open a post to see its creator, copy a link, edit its caption or change the tag. Shared links include public preview metadata. The mission page, account, and linked player profile show that creator's or mission's gallery. Signing in after an upload resolves credits through the verified Discord identity.

## Creator channels

In **Account → Media**, choose **Connect via Discord**. Discord must already have the channel under Connections. Only this explicit flow requests Discord's [connections scope](https://docs.discord.com/developers/resources/user#get-current-user-connections). It reuses the existing OAuth callback. Normal sign-in requests identify. The user must match the original website account, choose a verified channel, and confirm publication. Unconfirmed choices expire after five minutes. No provider user tokens are saved.

- **YouTube** uses the [public channel feed](https://developers.google.com/youtube/data/guides/push_notifications) for new uploads. Set `Media:YouTubeApiKey` with YouTube Data API v3 enabled for live status on feed entries. Scheduled entries are skipped with the API enabled. A stream absent from the feed cannot trigger a live alert.
- **Twitch** requires an application [client ID and secret](https://dev.twitch.tv/docs/authentication/getting-tokens-oauth/#client-credentials-grant-flow) for Helix. Set `Media:TwitchClientId` and `Media:TwitchClientSecret`. Without them users can choose a public link only. Enabling alerts later requires the creator's confirmation.
- Upload titles must contain **Reforger**, including **ArmaReforger**. Twitch live streams must use the **Arma Reforger** category. A currently active eligible stream can appear immediately. Older uploads are skipped. The website normally checks YouTube every five minutes and Twitch every two minutes. Provider outages delay updates. Live cards expire after ten minutes without confirmation.
- The site checks older uploads in small batches and retires unavailable videos and their announcements. With no YouTube API key, older videos use public oEmbed metadata, which cannot distinguish an unlisted video that still allows embedding. Disconnecting or removing a post takes it down from GC immediately. Metadata that cannot be refreshed for 28 days is hidden until it can be checked again.
- Add secrets to the private installation `appsettings.json` or corresponding environment variables such as `Media__TwitchClientSecret`. Restart the website after changes. See [example settings](examples/appsettings.example.json). Keep credentials out of Git, chat, and workflow inputs.

## Moderation

Admin, Developer, game staff, Staff and PR roles can manage media. Set `Discord:AdminRoleId`, `Discord:DeveloperRoleId`, `Discord:GameMasterRoleId`, `Discord:StaffRoleId`, and `Discord:PublicRelationsRoleId` to pin roles. Otherwise the site uses the existing unique-name staff lookups. Media access grants no other website privileges.

- **Manage → Edit caption** changes the selected attachment on the website. Discord retains the original description. **Tag mission** applies to all files in the message.
- **Manage → Remove post** hides a post immediately. For Discord uploads the operation also deletes the entire source message, including its other files and text. For YouTube and Twitch it removes the associated alert and gallery entry. A creator can also remove their own work.
- **Revoke Media role** removes only the dedicated role, stops automatic imports and closes live listings. Previous posts remain until individually removed. Reassignment requires a new opt-in for automatic imports. **Creators** also gives staff a way to revoke after a post was removed.
- **Disconnect** removes a channel's imported entries and alerts. The service records moderation actions, retries pending Discord deletions, and keeps removed source IDs from reappearing. Discord deletions and attachment edits are reconciled by the gateway and message lookups. `check-media` reports pending deletions and provider availability without publishing a message.

## Verification

The .NET suite requires a fresh, disposable loopback PostgreSQL database called `gc_media_test_` followed by a 32-character GUID. Create the empty gc_web and gc_worker login roles in the test cluster first. Run from the checkout root with the test connection string as the sole argument to `dotnet run --project scripts/tests/MediaTests --`. The suite migrates the empty database, grants runtime privileges, and exercises the real website OAuth and CSRF handlers against simulated providers and test-only HTTPS. It does not call Discord.

Run `node --test scripts/tests/media-ui.test.mjs` with jsdom 31 available on the Node module path for offline interface checks. Neither test dependency ships with the site.
