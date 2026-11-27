# Architecture

## Goals and constraints

- A native Windows desktop client for Teams chats on Microsoft Graph v1.0 with delegated auth. It uses no web UI, no WebView2 and no Electron.
- C#/.NET 10 LTS and WPF with the app's own lightweight dark/light control styles. Third-party dependencies are kept minimal, and all are Microsoft-maintained or CommunityToolkit.
- The UI thread must never block. The app is local-first, so cached data renders before the network answers.
- Maintainability comes before visual effects.

## Decision log

| Decision | Alternatives considered | Why |
|---|---|---|
| **WPF on .NET 10 LTS** | The original brief targeted Rust/GPUI. WinUI 3, Avalonia and MAUI were also options. | The user mandated it. WPF is mature, ships in the .NET SDK, has a native Fluent theme (.NET 9+), and has UI Automation and IME support built in. The machine had no Rust/MSVC toolchain. |
| **Hand-written Graph client** | Microsoft.Graph SDK (Kiota) | The SDK adds ~40 MB of assemblies plus reflection-heavy models. We call ~25 endpoints. Typed DTOs with System.Text.Json source generation are small and trimmable, and they make the retry, throttling and logging rules explicit. |
| **MSAL.NET + Extensions.Msal** | Custom OAuth | MSAL is the supported library for Entra ID. It handles PKCE, the loopback browser flow, WAM, CAE (`cp1`) claims challenges and a DPAPI-protected cache. |
| **SQLite (Microsoft.Data.Sqlite) + AES-GCM payloads** | SQLCipher, LiteDB, JSON files | Microsoft.Data.Sqlite is first-party. Encrypting payload columns with an AES-256-GCM key wrapped by DPAPI gives at-rest protection without a native crypto fork. Indexable metadata (ids, timestamps) stays plaintext for queries. |
| **Adaptive polling** instead of change notifications | Graph subscriptions with webhooks or a relay | Desktop clients cannot receive webhooks directly. Chat change notifications require a public HTTPS endpoint, encrypted resource data needs a certificate, and lifetimes are short. Polling with `lastModifiedDateTime gt` is correct and simple, and it stays within throttling limits. The relay is a later phase (see ROADMAP). |
| **Native WPF rendering of sanitized HTML** | WebView2, FlowDocument from raw HTML | This was a security and memory requirement. HTML is parsed into a whitelisted `MessageDocument` model and rendered with `TextBlock`/`Run`/`Hyperlink`/`Border`. Script can never execute, because there is no HTML engine at all. |
| **Chat folders are local** (Milestone G) | Graph chat properties, an extension/open-extension on the chat | Graph exposes no API for Teams' custom chat sections, and chat extensions are shared with every member. Folders live per account in the encrypted cache (`folders`, `chat_folders`); syncing them across PCs through the OneDrive app folder is a roadmap follow-up. |
| **CommunityToolkit.Mvvm source generators** | Hand-written INotifyPropertyChanged, ReactiveUI | Compile-time generated, no reflection, and Microsoft-maintained. |

## Projects and dependencies

```
TeamsFast.App (WPF, net10.0-windows10.0.19041.0)
 ├── TeamsFast.Sync ──► TeamsFast.Graph ──► TeamsFast.Core
 │        └──────────► TeamsFast.Storage ─► TeamsFast.Core
 ├── TeamsFast.Auth (MSAL) ─────────────────► TeamsFast.Core
 └── TeamsFast.Platform (DPAPI, toasts, tray)
```

`Core`, `Graph`, `Storage` and `Sync` target portable `net10.0` and have no WPF dependency, so they are fully unit-testable. The tests cover config, sanitizer, Graph client and retry, encrypted storage, and the sync engine against a stub HTTP handler.

## Runtime data flow

```
 Graph v1.0 ◄─HTTPS── GraphRetryHandler ◄─ GraphAuthHandler ◄─ GraphClient ◄─ SyncEngine ──► CacheDatabase (SQLite, AES-GCM)
                                               │ token                         │ events (ChatsUpdated, MessagesUpdated,
                                           AuthService (MSAL)                  │  ConnectionChanged, IncomingActivity)
                                                                               ▼
                                                    ShellViewModel / ConversationViewModel (UI thread via Dispatcher)
                                                                               ▼
                                                       WPF views (virtualized ListBox, MessageBodyView)
```

1. **Startup**:
   - Show the window first.
   - In the background, MSAL restores the cached account silently.
   - `AppSession` opens that account's database.
   - `SyncEngine.LoadCacheAsync` emits cached chats and messages, so the UI is populated within milliseconds.
   - Network sync then starts. If silent auth fails, the sign-in screen appears. Interactive sign-in only happens on a user click.
2. **Chat list sync** runs every 15 s while focused and every 60 s in the background.
   - It calls `/me/chats` with `$expand=members,lastMessagePreview` and `$orderby=lastMessagePreview/createdDateTime desc` (up to 6 pages initially).
   - Results are merged with cached rows. Only meaningful changes emit UI updates.
3. **Active chat sync** runs every 5 s while focused and every 30 s in the background.
   - It asks for messages with `lastModifiedDateTime gt cursor−2s` (edits, deletes and reactions all bump this).
   - Upserts are keyed by message id, and incoming changes are applied incrementally to the `ObservableCollection` (insert/replace/remove, with no reset).
   - **History paging** uses `createdDateTime lt oldest`. It is served from the cache first and falls back to Graph.
4. **Sending is optimistic.**
   - A `local:{guid}` message appears immediately and is then replaced by the server copy.
   - On failure the message stays visible as *Failed*, with Retry and Discard.
   - Pending sends interrupted by an exit become Failed on the next start. They are never re-sent silently.
   - Reconciliation matches my own server messages to local ones by text within ±2 minutes, so a send that succeeded but whose response was lost is not duplicated.
5. **Throttling**:
   - 429 and 503 honour `Retry-After`; otherwise the delay is exponential backoff with jitter.
   - Non-idempotent POSTs are retried only on 429/503, when the server did not process them.
   - The retry handler notifies the sync engine, which pauses polling for the delay.
6. **Auth errors**:
   - A 401 with a CAE `claims` challenge triggers one token refresh with those claims.
   - A second failure raises `AuthenticationRequiredException`. Sync pauses, and the UI shows a "sign in again" bar. Interactive auth with the claims happens only on user action.

7. **Teams and channels** (`ChannelService`, separate from `SyncEngine`):
   - Teams and channels are loaded from the encrypted key-value cache first, then refreshed from Graph.
   - Only the open channel is polled: `…/messages?$top=15&$expand=replies` every 10 s while focused, 60 s in the background (50 posts on first open). Graph has no `$filter`, `$orderby` or delta for channel messages, so changes are found by comparing a content signature of each post and reply.
   - Posts are stored under the key `channel|{team}|{channel}`, replies under `thread|{team}|{channel}|{root}` (`ConversationKey`). The cache and UI reuse the chat message pipeline.
   - Older posts follow the stored `@odata.nextLink`. Opening a thread loads all replies via `…/replies` and updates the post's reply summary.
   - A sweep every 2 minutes asks each channel of the open team for its latest activity and compares it with the local "last viewed" time to show the activity dot.
   - Mentions of me and replies to my posts raise toasts. The first poll of a channel is a baseline and raises none.

## Threading model

- All network, SQLite, crypto and HTML parsing work runs on the thread pool. Libraries use `ConfigureAwait(false)`.
- `SyncEngine` raises events from background threads. View models marshal them onto the dispatcher with `Dispatcher.InvokeAsync`.
- Images are decoded off-thread, frozen, and cached in a bounded LRU (48 MB, at most 4 concurrent downloads). `DecodePixelWidth` keeps decoded sizes to what is displayed.
- Single SQLite connection per account, serialized by a semaphore. The database uses WAL mode.

## UI composition

- `App.xaml` merges a colour dictionary (`Colors.Dark.xaml` or `Colors.Light.xaml`, swapped at runtime) and `Controls.xaml`. Fluent `ThemeMode` is not used: it inserted its dictionary at merged index 0, which `ThemeService` replaced with the colour dictionary, so standard controls fell back to Aero2 with black text. `Controls.xaml` has an implicit style for every standard control the app uses (CheckBox, RadioButton, ComboBox, Slider, ScrollBar, ToolTip, ContextMenu/MenuItem, ProgressBar, ListBox, Button, TextBox). All app colours are `DynamicResource`, so theme switches need no restart. The title bar follows via `DWMWA_USE_IMMERSIVE_DARK_MODE`.
- Font size and density are resources (`UiFontSize`, paddings) that are updated live from Settings.
- Lists use `VirtualizingStackPanel` with `VirtualizationMode=Recycling` and `ScrollUnit=Pixel`. Message grouping (consecutive messages from the same sender within 7 minutes) is computed in view models, so recycled containers need no visual-tree walks.
- The chat sidebar is one virtualized `ListBox` whose rows are chats, section headers and directory people. `ChatSidebarLayout.Build` (Core) computes the rows from chats, folders and the filter; `ShellViewModel.RebuildSidebar` maps them to reused view models (`ChatListItemViewModel`, `FolderHeaderViewModel`, `PersonResultViewModel`) and applies them with `SyncList` (moves, not resets). A `StyleSelector` gives header rows a non-focusable container, so keyboard navigation and selection skip them.
- `MessageBodyView` is a custom control that builds a small visual tree from `MessageDocument` once per message.
- `AvatarView` loads photos lazily through `ImageCache`, with initials as the fallback.
- `MessageStreamViewModel` is the shared base for anything that shows a message list with a composer: `ConversationViewModel` (chats), `ChannelViewModel` (channel posts) and `ThreadViewModel` (the reply pane beside a channel). The composer key handling and the @mention popup are shared between the main and thread composers.

## Storage layout

```
%LOCALAPPDATA%\TeamsFast\
  msal\msal_token_cache.bin        MSAL cache, DPAPI (CurrentUser)
  accounts\<sha256(home account id)[0..32]>\
    cache.key                      AES-256 key, DPAPI-wrapped (CurrentUser)
    cache.db (+ -wal, -shm)        SQLite. Payload columns are AES-GCM encrypted. Schema via PRAGMA user_version:
                                   v1 chats, messages, kv; v2 folders (encrypted names) and chat_folders (chat → folder).
  logs\teamsfast-YYYYMMDD.log      7-day rolling, no tokens and no message content
%APPDATA%\TeamsFast\settings.json  UI preferences only
```

Each account has its own directory, key and database, so data is isolated between accounts and tenants. See [SECURITY.md](SECURITY.md).

## Error handling principles

- Errors from Graph are mapped to a typed `GraphServiceException` (status and Graph error code). The UI shows short human messages and never raw payloads.
- Connectivity loss shows an "Offline — showing cached messages" banner. Sync retries with backoff.
- A cache that is undecryptable or corrupt is treated as a miss and refilled from Graph. Startup is never blocked by the cache.
