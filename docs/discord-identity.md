# Discord identity and private data inspection

## Decision

Use one community-owned Discord application for website OAuth and the role listener. OAuth client credentials and a bot token are different credentials
with different purposes. A bot process is not required for website sign-in.
Do not register a second application merely to isolate features; use a separate
development registration only if needed to isolate credentials and callbacks.

The website owns its account IDs and permissions. Verified Discord IDs identify
external accounts; display names never identify or authorize users. First login
creates and links a GC account atomically; repeat login resolves that account.
This is not a migration/link to an existing old-site account. No accounts are
merged by username or email, and a different Discord account means a different
GC account. Additional providers require a separate ownership-proving flow.

The community Discord server's **Developer and Admin roles** grant private inspector access.
Configure `Discord:GuildId` and `Discord:BotToken`. Use `Discord:DeveloperRoleId` and `Discord:AdminRoleId` to pin each role by ID.

For the Global Conflicts production site, set the IIS application pool environment
variable `Discord__GuildId` to `635885194288562206` and recycle that pool.
Alternatively, set `"GuildId": "635885194288562206"` in the existing `Discord`
object in the server checkout's private `appsettings.json` and restart.
Each installation supplies its own guild ID.
These IDs identify the server and role, never a list of privileged people. The
legacy `Auth:AdminDiscordIds` setting is ignored and may be removed from old
configuration.

Every privileged request resolves the website account's verified Discord link,
then uses Discord's HTTPS Get Guild Member endpoint using the server-held bot
credential. Access requires the member to hold either privileged role. A configured role ID survives renames. For each unset ID, the website resolves a unique whole-role name (Developer or Admin) in the configured guild, ignoring case.

Results are cached only in server memory: positive checks for 30 seconds, denials
for 5 seconds, at most 1,024 entries. Concurrent checks share a serialized lookup;
canceled requests are not cached. Keys include guild, role, credential hash and
Discord identity. This prevents recording pagination from rate-limiting Discord.
No grants are cached in cookies or the database. Role removal takes effect after
at most 30 seconds; expired grants never survive lookup failures. Missing configuration, missing membership,
invalid responses, timeouts, rate limits and provider errors deny privileged access.
A 429 pauses lookups according to Retry-After (bounded to 1–3600 seconds, default 30).
Ordinary sign-in and account access remain independent of role lookup availability.
The existing internal `administrator` policy and `isAdmin` response field now mean
Developer-role access; they do not imply the Discord Administrator permission.

The website makes the REST lookup directly. The bot must be a member of the intended
guild, and privileged access checks work independently of the Gateway listener.
Reuse the community-owned application where appropriate; do not reset a live bot's
token merely to configure this site. Store its token server-side alongside the OAuth
secret, never in JavaScript, cookies, logs or Git. The code only reads membership.
Do not grant Administrator or Manage Roles just for this read operation.

Basic login still requests only `identify` and does not retain user provider tokens.
Using `guilds.members.read` instead would require securely retaining and refreshing
per-user OAuth tokens for subsequent permission checks; a community bot credential
keeps this slice smaller and also fits the planned bot integration. A shared cached
membership service can follow when traffic justifies it, with explicit freshness
and revocation behavior. No long-lived stale-role fallback is implemented.

References: [Discord OAuth](https://docs.discord.com/developers/topics/oauth2),
[Get Guild Member](https://docs.discord.com/developers/resources/guild#get-guild-member),
[rate limits](https://docs.discord.com/developers/topics/rate-limits).

## Player role updates

Enable **Server Members Intent** under **Bot** in the Discord Developer Portal for the
configured application. The web host opens one Gateway connection per instance with
the Guilds and Guild Members intents. It listens for joins, departures, membership
changes and role catalog changes. It does not request a guild-wide member download.

Migration 017 and the web runtime grants store one membership snapshot per linked
account and guild. The first observation establishes a baseline. A later difference
in membership or assigned role IDs records the time the website observed it.
The Roles & access account tab and the Discord roles player-profile tab refresh every
20 seconds while visible. Game profiles resolve through the verified Steam link.

After startup or reconnection the next view reconciles older snapshots through REST.
While connected, viewed memberships reconcile at least every 30 minutes. While
disconnected, views use a 30-second freshness window. The role catalog is shared
for up to one minute and guild role events invalidate it earlier. No background job
polls the player list. Discord outages can leave gaps in observed changes.

## Review of the old website

Read-only review of `Global-Conflicts-ArmA/global-conflicts-website` at
`f42986451fab1e4b88abc6f8bc7819452cb24f3b`. These findings describe repository
code, not a penetration test or confirmation of deployed configuration. No code
was copied into this implementation.

- [Authentication](https://github.com/Global-Conflicts-ArmA/global-conflicts-website/blob/f42986451fab1e4b88abc6f8bc7819452cb24f3b/pages/api/auth/%5B...nextauth%5D.ts):
  NextAuth Discord provider and MongoDB adapter establish persistent website
  identity. The profile/sign-in callbacks also query a bot `/users/{id}` endpoint
  for membership, nickname and roles. Bot failure prevents production login and
  is presented as a membership problem. Keep persistent provider identity;
  avoid conflating failed provider lookup with confirmed non-membership.
- The session callback refresh interval is 24 hours (despite a one-hour comment).
  Refresh failures preserve cached roles. The fallback bot URL is HTTP; actual
  deployment may override it. Privileged access needs an explicit freshness
  limit and authenticated service boundary, not an indefinitely stale role cache.
- That file includes a development branch substituting a fixed database user's
  identity. Do not carry this forward; automated tests use an isolated fake
  provider, never a bypass in the shipped website.
- [Permission middleware](https://github.com/Global-Conflicts-ArmA/global-conflicts-website/blob/f42986451fab1e4b88abc6f8bc7819452cb24f3b/middleware/check_auth_perms.ts):
  backend checks supplement UI checks, which is useful. Authority is expressed
  through human-readable role names and broad Admin override. Prefer stable
  provider IDs mapped to explicit website permissions. The list helper also
  uses JavaScript `in` for the ANY membership check, rather than value inclusion.
- [Profile](https://github.com/Global-Conflicts-ArmA/global-conflicts-website/blob/f42986451fab1e4b88abc6f8bc7819452cb24f3b/pages/user/index.tsx):
  presents Discord identity and separately linked Steam identity, a useful UX.
  The Steam callback verifies the provider through its helper and then writes
  the link to the currently signed-in user. We would additionally require an
  explicit, expiring link intent bound to that GC session and uniqueness rules.
- [Steam unlink](https://github.com/Global-Conflicts-ArmA/global-conflicts-website/blob/f42986451fab1e4b88abc6f8bc7819452cb24f3b/pages/api/steam/unlink/index.ts)
  mutates identity from a navigable link without an explicit method/anti-forgery
  check in the handler. New identity mutations must use protected POST actions.
- [Player mappings](https://github.com/Global-Conflicts-ArmA/global-conflicts-website/blob/f42986451fab1e4b88abc6f8bc7819452cb24f3b/pages/api/player-mappings.ts)
  allows staff-managed Discord/platform associations. These are administrative
  mappings, not equivalent to a user proving ownership of a second account.

## What ships in this slice

- `/account.html`: Discord sign-in, linked Discord identity, GC account ID and
  anti-forgery-protected sign-out. Admin inspector link appears only for admins.
- `/admin`: protected HTML outside the public static directory. Its read-only
  `/api/admin/*` endpoints independently enforce the administrator policy.
- Inspector: stream/status totals, latest 50 receipts, telemetry summary and
  bounded raw event windows (60 seconds, 100 records/page, existing chunk limits).
  Nothing is editable. No arbitrary SQL, filesystem paths, secrets or raw log
  viewer is exposed. Responses do not cache account/admin data.
- The inspector reads the **website's GC database**, not the old local `lobby2`
  proof database. It can legitimately be empty until data is sent to this host.
  All four streams now have projectors; see [mission pipeline](mission-pipeline.md).
- Default 30-day persistent, secure HTTP-only cookie sessions with a fixed expiry
  (no sliding renewal); OAuth state/correlation and PKCE;
  no saved user OAuth tokens. Logout clears the browser cookie, not all copies of a
  stolen session. Global session revocation is future work; admin grant removal
  independently denies privileged reads.

## Local configuration

1. In the community-owned [Discord Developer Portal](https://discord.com/developers/applications),
   use the intended application and register this exact OAuth redirect:
   `https://localhost:5081/auth/discord/callback`. Website sign-in needs the
   OAuth client ID and client secret. Role checks additionally need the bot token.
   Do not change the old
   website's callback or reset its secret as part of this setup.
2. Use the dedicated GC database described in the main README, apply its migrations
   with the schema owner, and use the restricted web runtime connection afterward.
   Do not run website migrations against the existing Lobby2 proof database.
3. Edit the private root file `appsettings.json`. Copy `docs/examples/appsettings.example.json` if missing. Use strict JSON without comments. `ClientId` and `ClientSecret` come from the application in Discord Developer Portal; `GuildId` identifies the community server, `DeveloperRoleId` its Developer role, and `BotToken` the private credential used for role checks. The file is ignored by Git, excluded from build output, and excluded from published builds. It is plaintext: keep it private. Restart after editing. Environment/command-line settings override it. No prompt script or personal user-ID list is used.
4. Run `dotnet dev-certs https --trust` once, then start with
   `dotnet run --project GC.Web.csproj --no-launch-profile -- --urls https://localhost:5081`
   with `ASPNETCORE_ENVIRONMENT=Development`. Open
   `https://localhost:5081/account.html` and complete Discord's consent yourself.
   The ordinary HTTP preview stays useful for the landing page but cannot sign in.
5. Production uses service-owned configuration/secrets and a real HTTPS origin.
   Add the exact production callback in Discord and set `AllowedHosts` accordingly.
   Trust forwarded headers only from a configured reverse proxy; key storage
   must remain outside the web root and readable only by the service identity.

Assign or remove the Developer or Admin role in Discord to manage inspector access.
Do not post OAuth secrets, bot tokens or database passwords in chat or commit them.
OAuth setup and live consent remain necessary
before claiming that a real community account has successfully signed in.

## Validation

The backend suite runs the real ASP.NET OAuth and cookie handlers against a fake
Discord HTTP backchannel in an isolated test host/database. It proves state
rejection, PKCE exchange, stable identity on repeated login, secure cookies,
anonymous/member/admin boundaries, role/link removal, ignored legacy user grants, provider failures and rate limits, and CSRF logout.
The fake provider is test-only; shipped endpoints cannot choose provider URLs
or impersonate an identity. Real Discord consent requires operator configuration.

## Mission launch posts

The mission launch dialog lets admins send a mission embed to the Discord AAR forum after the game host confirms startup. The website uses its configured Discord bot and guild. By default it looks for the forum named `after-action-reports`. Set `Discord:AarChannelId` to the forum ID if the name differs. Give the bot View Channel, Send Messages, Send Messages in Threads, and Embed Links in that forum.

Each post goes into a thread titled with the UTC weekday and date. Launches up to four hours apart continue the same thread across midnight. Choosing No skips the Discord post and still counts as a launch for that timing rule. The launch status dialog reports delivery failures separately from mission startup.

## Admin actions

The Member-readable Discord channel `#admin-logs` and the website session timeline highlight interventions such as GM unit control, player moderation, teleportation, gear spawning and changes to mission rules. A group operation uses its result when the game records one. Discord posts show the actor, action, and target. Blocked attempts remain visible in the website audit. Menu opens, routine checks, pending steps and unattributed inventory callbacks stay in the audit history.

On a session�s **Timeline** or **Admin actions** tab, select **Show routine admin events** to inspect every recorded admin event. New Lobby versions supply a visibility flag and summary. Older recordings use their action, target context and outcome. Website moderation, mission launches, session or dataset deletion and manual restarts also appear in Discord. Background website updates and permission checks stay in the database.

## Lobby labels and playtime roles

The existing server-authenticated Steam game-admin response also includes a boolean
`newGuy`. Unlinked players, absent guild members and players without Member get
`true`. Member holders get `false`. A failed Discord lookup omits the field.
The flag is independent of admin access and of any Discord New Guy role.
When true, optional `newGuyColor` carries the unique New Guy role's 24-bit RGB
color. Only the name changes color. The lobby uses gold if the swatch is missing.

Every five minutes the deployed website checks verified Steam links against recorded
dedicated matches. Member counts GAME only. Voter counts BRIEFING, GAME and POSTGAME. Both require three or more connected
players and a recorded assignment for that player. The latest complete source
data is required. Deleted sessions are excluded. Overlapping intervals count once.
This measures connection time during play, without an idle-input check.

- At 20 accumulated hours the bot adds Member once. Existing holders keep it.
  A completed promotion is never reissued or revoked by this job.
- At three hours in the trailing 720 hours the bot grants Voter only to Member
  holders. Losing Member, falling below three hours or unlinking removes Voter. The bot creates
  Voter in purple (#9B59B6) with no server privileges and stores its Discord ID.
  Configure voting channel permissions in Discord. An unrelated role with the
  same name is never adopted automatically.

The bot needs Manage Roles and a position above both roles. The production package
enables the job for its deployment guild. Override with
`Discord:PlaytimeRolesEnabled`. Operations diagnostics include `playtimeRoles`
with status, last check time, candidate count, changes and failures. A 403 means
the Discord bot cannot perform the operation. Check permissions and role order.

To exercise the endpoint and role transitions with a mock Discord API, use a new
empty local PostgreSQL database named gc_role_test and run
`dotnet run --project scripts/tests/PlaytimeRoles -- "Host=127.0.0.1;Database=gc_role_test;Username=postgres"`.

### Discord player list

Use `/players` in a GC Discord channel to see the latest game server roster.
Only you see the reply, including any additional pages. The app registers the
command when the GC gateway connects. Names can lag joins and departures until
the next statistics report. If reports are stale or disagree, try again in 30 seconds.

### Discord poll counts

Use Apps → Count votes on a native Discord poll for a private weighted result.
Alternatively use `/count messageid:<id> weighted:true ephemeral:true` in the same
channel. Omitting both switches gives a public breakdown without scores. If the
bot cannot read the poll by ID, use the message action.

Each selection counts in one group using current roles, in order of precedence
Admin, Game Moderator, Voter, Member. Staff and Member IDs use the production
GC roles (Admin, Arma GM and Member). Voter uses the role managed by website playtime sync. Each
Admin vote earns one point. Strict majorities of the Game Moderator and Voter
selections each earn one additional point. Members are informational.
Multi-select ballots count once per selected answer. Ties and zero scores do
not produce a winner.

Run GC site operations with `setup-polls` to register both guild commands and
allow Developers to view the polls channel, read history, send messages,
create polls, attach files, embed links, mention @Voter and use application commands there.
Run `update-developer-mentions` to enable Developer mentions server-wide and
repair channel overrides. Use `check-developer-mentions` for a read-only check.

Run `update-developer-messages` to grant Developer View Channel, Read Message
History and Manage Messages across the server, including private channels.
It fixes category overrides before individual channels. Run
`check-developer-messages` to verify role access without editing Discord.
Member-specific overrides and private thread membership are unchanged.
Discord groups all role mentions with @everyone and @here. Developers still
need access to post in a channel. Voter eligibility is unchanged.
Use `check-polls` to verify without edits. Both try counting a recent readable
poll without posting results. A null answers field means none was available.

### Discord game server presence

The Windows delivery worker samples one dedicated process every ten seconds.
It queries A2S on loopback and follows the console log created at process start.
GameHost:QueryPort overrides the launch configuration and default port 17777.
Set GameHost:LogsPath for a custom logs directory. The default checks beside
the capture profile and in the dedicated server's standard logs folder.
Only display names and game metadata leave the worker.

GC Lobby adds mission titles and phases when available. The bot updates its
activity independently of the viewer. A stopped process shows offline. A host
sample older than 45 seconds shows unavailable. The player list requires a
matching count. Use /players for a paginated list when the embed is full.

The signed site operations workflow provides check-server-viewer for inspection
and setup-server-viewer for one-time enrollment. Setup adopts a matching GC
message or claims the channel before sending once. The background job edits
the saved message every 30 seconds. It never sends a replacement. If setup
loses the Discord response, rerun setup to adopt the existing message.

### Member game chat

The signed GC site operations workflow uses `setup-game-chat` to create
`#game-chat` below Arma Reforger General with public reading and Member-only posting. The channel topic discloses the relay.
`check-game-chat` reports permissions, message content intent and whether the
game has polled in the past ten seconds. The relay pauses if the channel name,
topic or access rules no longer match. Discord administrators can bypass
channel permissions, but the bot checks Member on each inbound user message.

GC Lobby uses its existing dedicated website configuration to POST
`/api/game/chat` with the game control bearer key. Each request supplies session
and batch UUIDs and up to two messages with name and text. The response echoes
the batch and includes up to four Discord messages. A single game server polls
every 1.5 seconds, retrying the same batch on transient failures. Only current
text is relayed. No attachments, edits, bot output or historical messages are
imported. Queues are bounded, in memory and expire after ten seconds. Only
players eligible for GC Lobby Global receive the Discord rows.

When the host confirms the game process has stopped, the bot removes new
Member posts in this channel and privately asks the sender to retry when
online. It needs Manage Messages in this channel. If Discord refuses a DM,
a silent generic notice appears for ten seconds. Notices are limited to one
per sender every 30 seconds and one public fallback every 15 seconds. A missed
chat poll alone does not authorize deletion. Old messages are never scanned.
