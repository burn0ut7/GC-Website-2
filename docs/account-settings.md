# Account settings

The local website account page separates profile/preferences from connected accounts.
Preferences are saved per GC account in PostgreSQL: time zone, clock
format, initial video volume and reduced motion. The landing page reads these
settings after sign-in. Device accessibility preferences always take precedence.
Discord supplies the website display name. The community-server nickname takes priority, followed by the global display name and username. Sign-in, guild member events and membership reconciliation keep the name current. Website preference writes cannot change it.

Discord remains the only sign-in method and cannot be disconnected. Arma Reforger,
Steam and Patreon are explicitly unavailable; no ownership or integration is implied.
Technical identifiers are available in an expandable section.

GET/PUT /api/account/settings require a valid linked identity. PUT also requires
antiforgery proof, validates all values and limits the request to 8 KiB. The account
is taken from the authenticated session, never from a supplied user ID. Responses
are not cached. Migration 006 and the runtime grant script add the preferences table.

Design references: GitHub's separation of account preferences and security settings
(https://docs.github.com/en/account-and-profile/how-tos/account-settings), and EA's
connected-account management and explicit unlink consequences
(https://help.ea.com/en/articles/ea-account/unlink-ea-account/).

Validation: integration tests cover persistence, account isolation, validation,
antiforgery and request limits; schedule tests cover clock formats and DST. Browser
checks use a separate loopback-only test fixture with a demo account, not an auth
bypass in the application.

Navigation uses the shared SiteNavigation registry. Explore loads the user's links when the page starts. A random sign-in marker keeps the saved display hints separate between accounts. A new tab can reuse 30 seconds of hints. The current tab can display the last menu for up to five minutes while rechecking it after 20 seconds. Every protected endpoint independently authorizes access.

The [administration workspace](administration.md) is available to community Admins and Developers. Its paged directory links accounts with verified players, media and activity. Database browsing stays read-only. Changes go through permission-checked actions.
