# Security, privacy and limitations

## Authentication

- Uses MSAL.NET as a **public client**. No client secret or certificate is embedded or accepted.
- Release builds may embed the `.env` (client ID, tenant ID, scopes: public identifiers only) in `TeamsFast.exe` at build time (`publish.ps1 -ConfigFile`). It is the lowest-precedence source: environment variables, `%APPDATA%\TeamsFast\.env` and a `.env` next to the exe override it. The config file itself is never committed or shipped in the installer.
- **Authorization Code + PKCE** in the system browser via a loopback redirect (`http://localhost`, random port). Optionally, the **Windows WAM broker** can be used (`TEAMSFAST_USE_BROKER=true`) for device-based Conditional Access.
- **Single tenant**: the authority is `https://login.microsoftonline.com/<tenant>`. `common`, `organizations` and `consumers` are rejected.
- **Delegated permissions only.** The app requests exactly the scopes in `GRAPH_SCOPES` and never adds scopes on its own. Graph enforces what the signed-in user may see and do.
- MFA, Conditional Access, sign-in frequency and token revocation are handled by Entra ID. The app declares the client capability `cp1`, so **Continuous Access Evaluation** claims challenges are honoured:
  1. On a 401 with `claims`, the app does one silent refresh using those claims.
  2. If that fails, it asks the user to sign in again.
  3. Nothing is bypassed or cached around a challenge.

## Token storage

- Tokens live only in the MSAL token cache: `%LOCALAPPDATA%\TeamsFast\msal\msal_token_cache.bin`. The cache is encrypted with **DPAPI (CurrentUser scope)** by Microsoft.Identity.Client.Extensions.Msal.
- Tokens are never written to the app database, settings, logs or crash dialogs.
- The bearer token is attached only to requests whose host is `graph.microsoft.com`. Pagination links and hosted-content URLs are host-checked before the token is sent.

## Local data (offline cache)

| Data | Where | Protection |
|---|---|---|
| Chat list, messages, profile | `%LOCALAPPDATA%\TeamsFast\accounts\<account-key>\cache.db` | Payload columns encrypted with **AES-256-GCM** (random 96-bit nonce per record, authenticated). Ids and timestamps are plaintext for indexing |
| Teams, channels, channel posts and replies, paging links, channel "last viewed" times | Same database (messages table keyed by `channel\|team\|channel` / `thread\|team\|channel\|root`, plus the key-value table) | AES-256-GCM. Key-value **values** are encrypted; keys contain only Graph ids. Rows written in plaintext by earlier builds are deleted at startup |
| Cache key | `…\<account-key>\cache.key` | 32 random bytes, wrapped with DPAPI (CurrentUser) |
| Avatars, inline images | Memory only (LRU, 48 MB) | Never written to disk |
| Settings | `%APPDATA%\TeamsFast\settings.json` | UI preferences only; no tenant data |
| Logs | `%LOCALAPPDATA%\TeamsFast\logs` | See logging below |

- **Isolation**: each account (home account id → SHA-256) has its own directory, database and key. Data from different tenants or accounts is never mixed.
- **Retention**:
  - At most 2000 messages are kept per chat, and older rows are pruned after sync.
  - Soft-deleted messages are kept only as tombstones (no body).
  - Unsent channel posts and replies stay in memory only and are never written to disk.
  - Logs older than 7 days are deleted at startup.
- **Disable caching**: `TEAMSFAST_OFFLINE_CACHE=false` keeps everything in an in-memory database that is discarded on exit.
- **Clearing data**:
  - *Settings → Clear cache* deletes the account's database. It is refilled from Graph.
  - *Sign out and delete local data* removes the account from the MSAL cache and deletes its directory (database, WAL and key). It also clears the app's toasts from Action Center.
  - *Sign out* alone removes tokens but keeps the encrypted cache for a faster next sign-in.
- **File preview.** Clicking a file card resolves its sharing URL through Graph (`/shares/{id}/driveItem`) with the user's token and downloads the content (or Graph's PDF rendering) into memory only: a 64 MB LRU, cleared on sign-out and account switch, nothing written to disk unless the user presses Download and picks a path. Redirects are followed by hand, https only, at most three; the bearer token is only ever attached to graph.microsoft.com. SVG is never previewed (it can carry script), text is shown as plain text, PDFs are rendered to bitmaps by the Windows PDF renderer. Size caps apply (image 20 MB, PDF / Office 30 MB, text 1 MB, Download 64 MB). Failed lookups are remembered per URL for the session, so a file without access does not retry. URLs and file names are not logged.
- **Folder sync (opt-in, off by default).** *Settings → Chat folders → Sync folders through OneDrive* stores one file, `folders.json`, in the app's OneDrive folder (`/me/drive/special/approot`, shown in OneDrive as `Apps/<app registration name>`). It holds only: folder ids (random), folder **names**, their order, collapsed state, **folder rules** (chat kind, the title text to match, and for a person rule that person's Entra object id and display name), the **chat ids** assigned to each folder, deleted-folder markers, and the time each of these last changed. No message content, chat titles, e-mail addresses or other member names. Folder names are plaintext in that file (OneDrive's own encryption at rest applies, not TeamsFast's), and anyone with access to the user's OneDrive can read them; do not put secrets in folder names. When the setting is off nothing is read or uploaded, and turning it off leaves the file in place (delete it from OneDrive to remove it). Uses the existing `Files.ReadWrite` scope; `Files.ReadWrite.AppFolder` is accepted as a narrower alternative when chat file uploads are not needed. Writes use `If-Match` (or create-only), so one PC never silently overwrites another's edits. Locally the timestamped layout is kept in the encrypted key-value table (`folders.layout`), and folder rules in the `folders.rules` column, AES-GCM encrypted like folder names.
- DPAPI ties data to the Windows user account. Another Windows user, or a copy of the files on another machine, cannot decrypt it. An attacker running code **as the same Windows user** can; this is the standard desktop threat-model boundary. For stricter policy, disable the offline cache.

## Message content safety

- Incoming HTML is **never rendered by an HTML engine**. It is parsed by a bounded parser (256 KB input limit, depth limit 48) into a whitelisted document model:
  - Elements that are dropped entirely: `script`, `style`, `iframe`, `object`, `embed`, `form`, `svg`, `math`, `template` and similar.
  - Attributes other than `href`/`src`/`itemid` are never read.
  - Event handlers and inline styles are ignored.
- Links:
  - Only `http`, `https` and `mailto` are allowed. URLs with embedded credentials are rejected.
  - Links are re-validated at click time and opened through the shell. The real target is shown as a tooltip.
- Images:
  - Only `https` images are loaded.
  - Graph-hosted images use the user's token (Graph host only).
  - **External images are off by default**, to prevent tracking pixels. There is an opt-in in Settings.
  - Downloads are size-limited and decoded to display size.
- Outgoing text is HTML-encoded before it is wrapped in markup, so users cannot inject HTML into what others receive.
- Attachment file names are sanitized: path separators, reserved names and invalid characters are removed. Attachments open their `https` SharePoint/OneDrive URL in the browser; nothing is executed locally.

## Logging

- `Information` level by default. Logs contain operation names, HTTP method and path **with ids and query strings stripped**, status codes, durations and exception types.
- Logs never contain access or refresh tokens, message bodies, previews, file names, display names or email addresses.
- MSAL logging is set to `Error`, with PII logging disabled.

## Platform

- Runs unelevated (per-user). A per-user Start-menu shortcut `TeamsFast.lnk` (carrying the AppUserModelID) is created so Windows lists the app and delivers toasts; the notification setting is logged without message content. Toast registration writes only under `HKCU\Software\Classes\AppUserModelId\TeamsFast.Desktop`.
- Single-instance mutex and event are scoped to the session (`Local\`).
- No inbound network listener except MSAL's short-lived loopback listener during interactive sign-in.

## Mobile (iOS and Android)

The mobile apps follow the same rules as the desktop app: public client, single tenant, delegated permissions only, no client secret, no message content or token in logs.

- **Tokens.** iOS: MSAL for iOS keeps them in its own keychain cache (access group `com.microsoft.identity.universalstorage`). Android (as designed): MSAL for Android keeps them in its account store. The apps never copy tokens into their own database, preferences, files or logs. Interactive sign-in uses the system web session (PKCE); the redirect is `msauth.com.teamsfast.app://auth` on iOS. The client declares `cp1`, so claims challenges are honoured exactly as on the desktop (one silent attempt with the claims, then an interactive prompt).
- **Graph traffic.** The bearer token is attached only to `https://graph.microsoft.com` URLs. The iOS transport never follows redirects on its own; the client follows content redirects by hand (https only, no credentials in the URL, at most 3 hops) and sends no token to the redirect target. `@odata.nextLink` values must point to graph.microsoft.com. 429 and 5xx are retried with `Retry-After` or jittered exponential backoff.
- **Cache key.** One random 256-bit key per account. iOS: in the Keychain with `kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly` (never synced or migrated to another device), in the app's keychain access group so the NotificationService extension can read it later. Android (as designed): in the Android Keystore.
- **Cache database.** One SQLite file per account (the file name is a hash of the account id). iOS: in the App Group container `group.com.teamsfast.app` when the entitlement is available (otherwise Application Support), written through GRDB with the desktop schema (version 3). Chat summaries and message payloads are AES-256-GCM encrypted (layout `version | nonce | tag | ciphertext`, as on the desktop); only ids and timestamps used for ordering are clear. A row that fails authentication is skipped, never shown. If the Keychain is unavailable the iOS app keeps the cache in memory only; nothing unencrypted is written.
- **Message bodies** are untrusted. Teams HTML goes through a whitelist sanitizer before anything is drawn (no scripts, styles, frames, forms, event handlers or `javascript:`/`data:` URLs); the screen shows native text, never a web view. Message bodies, reactions and mentions are cached AES-GCM encrypted like the chat summaries.
- **Inline images** keep the token on Graph hosts: only `https://graph.microsoft.com` image URLs are fetched with the bearer token (hosted content), every other https host is fetched anonymously, redirects are followed by hand and drop the token, `http:` and credentialed URLs are refused, downloads are size-capped. Pictures are cached on disk in the account folder encrypted with the cache key (no picture is written in the clear) and removed with the account on sign-out.
- **Links** are opened only after `UrlPolicy` accepted them (absolute http, https or mailto, no credentials): http(s) in an in-app Safari view, mailto by the system. Nothing else leaves the app.
- **Sign-out** removes the account's MSAL tokens, its database files, its cached pictures and its cache key from the device.
- **Logging.** The iOS code does not log tokens, message content, display names or URLs with query strings (it does not log at all in M1); the Android code follows the same rule. Graph errors surface only the status, Graph's error code and message, and the request id.
- **Dev preview.** The iOS dev preview (synthetic Graph data, no sign-in) is compiled into Debug builds only (`#if DEBUG`); Release builds contain no preview code, and Debug builds label it with a "Synthetic data" banner.
- **Not built yet.** No push relay (M6): until then the apps poll while in the foreground only (15 s chat list) and receive no background notifications. The iOS app has not been code-signed or run on a device.

## Known limitations

- Realtime updates use polling (5 s for the active chat while focused). Messages from other chats can arrive up to 15–60 s late. See GRAPH_API_MATRIX.md.
- Replies are sent as quoted text, because chats have no documented v1.0 quoted-reply contract.
- Adaptive Cards are not rendered (a placeholder links to Teams).
- WPF renders emoji in monochrome.
- No message search, file upload, channels, calendar or calls yet (see ROADMAP.md).
- Notifications are in-process toasts. Clicking a toast after the app has exited does not relaunch it (no COM activator is registered).
- The app has not been code-signed. Sign the published exe with your organization's certificate for SmartScreen and AppLocker/WDAC.

## Reporting

Report vulnerabilities privately to the repository owner. Do not open public issues for them.
