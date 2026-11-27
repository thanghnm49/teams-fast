# Progress

_Last updated: 2026-11-27_

## Verified in this environment

- `dotnet build TeamsFast.slnx -c Release`: clean, with warnings as errors.
- `dotnet format --verify-no-changes`: clean.
- `dotnet test`: all tests pass (config, sanitizer, outgoing builder, Graph client/retry/log safety, encrypted storage, sync engine, channel endpoints, channel sync, conversation keys, encrypted key-value store).
- Teams rail, channel list, channel posts and the thread pane were checked by window capture in the dev preview (`--dev-preview --dev-team`), in dark theme.
- The app launches into the config-error, sign-in and dev-preview screens. Each was checked by window capture.
- `tools/publish.ps1` produces a ReadyToRun win-x64 package (36 MB framework-dependent).
- Startup, memory, CPU and scroll measurements are recorded in BENCHMARKS.md.

### Milestone A (2026-11-27)

- Channel posts take an optional subject (field above the composer, new posts only).
- Log noise: MSAL lines below Error are dropped in the callback (MSAL delivered Info/Verbose lines despite the Error level). Without `ChannelMember.Read.All` in GRAPH_SCOPES the channel member list is no longer requested, so the 403 warning is gone. `AppConfig.MissingOptionalTeamsScopes` lists absent optional scopes.
- Hide/unhide chats on the server (`hideForUser`/`unhideForUser`) from the chat context menu, plus "Show hidden chats".
- Tests: `MilestoneATests` (hide/unhide paths and body, hidden-chat filtering, member-list gating, optional scopes). Build, format and 89 tests pass. Not yet checked against a real tenant or in the running app.

### Milestone B — message search (2026-11-27)

- Ctrl+Shift+F (or the search button beside "Find a conversation") opens a search panel over the main area. It calls `POST /search/query` with `entityTypes: ["chatMessage"]` (no new scopes), 25 hits per page with "Load more results" (`from`/`size`), debounced typing or Enter.
- Each result shows the sender, time, conversation ("Team › Channel" or the chat title from the local chat list) and the snippet. `<c0>` matches are highlighted; the summary is parsed by `SearchSnippet` (Core/Html, same bounded parser as the sanitizer) into plain text runs, so markup in a hit is never rendered.
- Clicking a result (or Enter) opens the chat, or the channel and the post's thread. Channel navigation now retries opening the thread until the channel's first page has loaded (this also fixes the same race for channel toasts when the offline cache is off).
- The panel has an info line: the index lags new messages by a few minutes, and results can't be limited to one chat. GRAPH_API_MATRIX.md documents the same.
- Tests: `SearchTests` (request shape, empty/clamped queries, chat/channel/root/reply mapping incl. `parentMessageId` from the web link, paging, empty and 403 responses, highlight parsing and markup safety). Release build, format and 104 tests pass.
- Checked in the dev preview by window capture, dark theme: results list (`--dev-preview --dev-search=deploy`), empty result (`--dev-search=nothing`), opening a channel reply hit into the channel and its thread (`--dev-search-open=channel`), and opening a chat hit from team view (`--dev-search-open=chat`).
- Not verified against a real tenant: the live `/search/query` response shape (especially whether `replyToId`, `channelIdentity.teamId` and `parentMessageId` are present), index lag, and consent behaviour.

### People search in the sidebar (2026-11-27)

- Typing 2+ characters in the sidebar filter adds a "People in your organization" section below the matching chats (`/users?$search`, 300 ms debounce, stale queries cancelled, up to 8 people). Yourself and people whose 1:1 chat is already listed are excluded. Each row shows avatar, name, job title or mail, and presence (fetched for the shown people).
- Enter in the filter opens the first item; Down moves into the list; Up/Down, Enter and click work on people rows. Selecting a person opens the existing 1:1 chat (also a hidden one) or creates it with `POST /chats`. Alt+Up/Down chat cycling skips people rows.
- The sidebar list is now `SidebarItems` (chat rows and people rows, one virtualized ListBox with a template selector).
- Tests: `PeopleSearchTests` (min length, exclusions, cap, secondary line). Dev preview: `--dev-preview --dev-people=lan` (chats plus people, user already in a 1:1 excluded) and `--dev-people=priya --dev-people-open` (creates and opens the chat); checked by window capture, dark theme.
- Not verified against a real tenant: live `$search` results for guests/disabled accounts, and `POST /chats` returning an existing hidden 1:1 chat.

### Milestone D — calendar agenda (2026-11-27)

- New Calendar rail item (Ctrl+Shift+C, Esc closes) with today plus the next 7 days from `/me/calendarView` (`Prefer: outlook.timezone` with the Windows zone, `$select`, `$orderby=start/dateTime`, paging). Events are grouped by day, all-day events first, multi-day events on every day they cover. Each row shows time, subject, organizer, location and a show-as colour bar; Join (online meeting URL through the URL policy) and Open in Outlook.
- Polled every 5 minutes while signed in, plus Refresh. One toast per event occurrence when it starts within 5 minutes (a rescheduled event can remind again); it follows the notification settings, and the subject is hidden when message previews are off. Clicking the toast opens the agenda.
- `Calendars.Read` is in the default GRAPH_SCOPES. Without it, or on a 403, the panel shows an info notice and polling stops; the log has no warning. Other errors keep the last agenda and show "couldn't refresh".
- Tests: `CalendarTests` (query and Prefer header on every page, foreign nextLink rejected, zone conversion, safe links, grouping, window, reminders, service status for Ok/Failed/NotConsented, config). Dev preview: `--dev-preview --dev-calendar`, checked by window capture, dark theme.
- Not verified against a real tenant: the live time-zone handling of the Prefer header, paging, recurring-event instances, the 403 path, and real toast delivery.

### Milestone C — inline images and files (2026-11-27)

- Composer (chat, channel post, thread reply): paste (Ctrl+V / Shift+Insert) or drop images and files, or use the attach button. Images become thumbnail chips with a remove button; they must decode (signature check plus full decode, BMP re-encoded to PNG), ≤ 4 MB, ≤ 4 per message, and are sent as `hostedContents`. Files become chips with name and size, up to 10 per message and 250 MB each.
- Chat files upload to OneDrive "Microsoft Teams Chat Files" (simple PUT ≤ 4 MB, otherwise an upload session with chunked PUTs, retry and resume from `nextExpectedRanges`, `conflictBehavior=rename`), chat members get read access via `invite`, and the message carries a `reference` attachment plus `<attachment id>` in the body. Upload progress shows on the chip; on failure the text and chips stay in the composer.
- Channel files go into the channel's SharePoint folder (`filesFolder`). This needs the optional `Files.ReadWrite.All` (admin consent); without it the channel attach button is hidden and nothing is logged. Chat files need `Files.ReadWrite`, now in the default scopes.
- Safety: names sanitized (paths stripped, `# % ~$` and reserved names handled), local paths must be fully qualified regular files (no device paths, directories, reparse points/symlinks, empty files); the file dialog doesn't follow links; the upload URL never gets the bearer token; nothing is downloaded into the app; logs record only sizes, member counts, masked paths and status codes, never file names or contents.
- Tests: `AttachmentTests` (simple PUT path/query/auth, upload session body and chunk ranges without token, chunk retry with resume, failed session deleted, https-only upload URL, channel filesFolder upload path, invite body, hostedContents body, reference attachment shape, builder encoding, image sniffing, local-file validation incl. symlinks, upload names, eTag ids). Release build, format and 149 tests pass.
- Dev preview: `--dev-preview --dev-attach` (image and file chips) and `--dev-attach-send` (uploads a 6 MB file through the session chunks and renders the file card); checked by window capture, dark theme. The sent image shows only its alt text in the preview because the fake server echoes the relative hostedContents URL.
- Not verified against a real tenant: Graph accepting the hostedContents message, the invite permissions on chat files, the real upload-session host, and channel `filesFolder` with Files.ReadWrite.All.

### UI redesign, dark-mode controls and accessibility (2026-11-27)

- Bug: in dark theme the Settings radio buttons, every checkbox label and the Density combo were near-black on the dark background. Cause: `ThemeService` swapped merged dictionary 0, which was the Fluent dictionary that `ThemeMode` had inserted there, so standard controls fell back to Aero2 and the system `ControlText` brush. Fluent `ThemeMode` is no longer used. `Themes/Controls.xaml` now has an implicit, theme-aware style (with its own template where Aero2 hardcodes colours) for CheckBox, RadioButton, ComboBox/ComboBoxItem, Slider, ScrollBar, ToolTip, ContextMenu/MenuItem/Separator, ProgressBar, ListBox/ListBoxItem, Button and TextBox.
- Palette (`Colors.Dark.xaml`, `Colors.Light.xaml`) reworked for WCAG AA. Measured with the WCAG formula: dark text primary/secondary/muted on the conversation background 13.8 / 8.5 / 5.9:1, muted on a selected row 4.6:1, white on accent buttons 5.1:1, control outlines 3.3:1. Light: 16.5 / 8.6 / 6.2:1, muted on a selected row 4.8:1, accent buttons 6.2:1, outlines 3.3:1. New keys: `PanelBackground`, `PopupBackground`, `BorderBrushStrong`, `AccentFill` (filled controls; `AccentBrush` stays for accent text/icons), `FocusBrush`, `MineBubble`, `MineBubbleBorder`, `OtherBubble`, `InsetBackground`, `DangerFill`. Code blocks, quotes and file chips use translucent insets so they read on either bubble.
- Layout: three distinct panel tones (rail, sidebar, conversation) with hairline separators, the thread pane on its own panel tone, sidebar selection with an accent marker bar, composer in a rounded frame that turns accent while focused, filled send button, Settings as cards with aligned labels (theme as a segmented control), calendar and search with the same page title and card style. Section labels are sentence case ("Favorites", "Recent", "Hidden", "People in your organization").
- Messages: chat messages and thread replies are bubbles. Mine are right-aligned on the accent-tinted `MineBubble`, with no avatar or name (time only on the first of a group). Others are left-aligned on a neutral bubble with avatar and name on the first message of a group (same 7-minute grouping as before). Channel root posts keep a full-width card with avatar and name; my posts get the mine tint and a "You" tag. Reactions sit under the bubble on its side, the hover toolbar on the bubble's side, failed sends get a red outline, deleted messages an outlined empty bubble, system events centred muted text. One visual tree for all variants; layout flags (`IsMineBubble`, `ShowAvatar`, `ShowHeaderLine`, `ShowSenderName`, `ShowYouTag`) are precomputed in `MessageViewModel` so recycled rows evaluate plain bindings.
- New chat dialog: dark title bar in dark theme (it was light), an empty-state hint, outlined Cancel.
- Accessibility (Milestone E): every icon-only button has `AutomationProperties.Name` (rail, sidebar, conversation header, composer cancel/attach/send, hover toolbar, reactions, thread link, settings/calendar/search close, new-chat chips). Keyboard focus shows a 2 px `FocusBrush` ring (9.5:1 dark, 8.6:1 light) through `FocusVisualStyle`, so it appears for keyboard navigation and not for mouse clicks; text inputs and the composer show an accent outline while focused. Narrator names: message rows read "sender (You for mine), full time, subject, text, edited, reactions, not sent"; chat rows read "title, unread, time, last message"; people, search results and channels read their name and details. Tab order follows the visual order rail → sidebar → conversation header → message list → composer; the rail uses local tab navigation.
- Checked by window capture (`--dev-preview` with the new Debug-only flags `--dev-theme=dark|light`, `--dev-settings`, `--dev-popup=presence|density|newchat|tooltip`, `--dev-screen=signin|config`), in dark and light: config error, sign-in, chat, channel + thread pane, settings, density dropdown, presence context menu with submenu, tooltip, new chat dialog, message search, people search, calendar, composer with attachment chips. Toasts are native and were not checked.
- Not checked: the keyboard focus ring on screen (captures run in a background window, which Windows does not let take keyboard focus; the ring's colour contrast was computed, not seen), a real Narrator session (names were checked in XAML and by the view models, not by listening), high-contrast Windows themes, a live tenant, and the message context menu itself (it uses the same MenuItem style as the presence menu, which was captured).
- Scroll benchmark before/after is in BENCHMARKS.md: frame p50/p95 unchanged; per-step message layout and CPU slightly higher.

### Milestone G — chat folders (2026-11-27)

- Graph has no API for Teams' custom chat sections, so folders are TeamsFast-local, stored per account in the encrypted cache. Schema v2 (`user_version` 2) adds `folders` (id, sort order, collapsed, AES-GCM encrypted name) and `chat_folders` (chat id → folder id, one folder per chat, `ON DELETE CASCADE` to the folder). Assignments live apart from `chats`, so chat re-sync and message pruning never touch them; "Clear local cache" and sign-out-and-clear delete the account directory and with it the folders.
- Favorites is the built-in, non-deletable, non-renamable folder `favorites`. The migration moves every `chats.favorite = 1` row into it (the column is cleared and no longer read). "Toggle favorite" moves a chat into Favorites or, if it is there, back to Recent. `ChatSummary.IsFavorite` is now `FolderId == "favorites"`; `FolderId` is not part of the encrypted chat payload.
- Sidebar: `ChatSidebarLayout.Build` (Core, pure) orders Favorites, user folders by sort order, Recent (unfiled, or in a folder that no longer exists), then Hidden when "Show hidden chats" is on (hidden wins over a folder). With no user folders and no favorites the list stays flat, as before. Headers are real list rows (`FolderHeaderViewModel`) in the same recycling-virtualized `ListBox`, so `SyncList` still moves rows instead of rebuilding them. Header containers are not focusable: Up/Down and Alt+Up/Down skip them, Down from the filter box lands on the first chat. Folder headers collapse on click (state persisted), show the folder's unread count, and read as "Folder Projects, 2 unread, expanded" to Narrator. Ctrl+K filtering searches every folder, shows collapsed folders that have matches expanded (without changing the stored state) and drops sections with no match; people search stays below. Opening a chat that sits in a collapsed folder (toast, search, new chat) expands that folder.
- Actions: header context menu (Collapse/Expand, Rename folder…, Move up, Move down, Delete folder… with a confirmation that says chats go back to Recent, New folder…), chat context menu "Move to folder" (folders, New folder…, Remove from folder), and dragging a chat row onto a folder header, onto a chat in that folder, or onto Recent. Keyboard: Left on a chat row collapses its folder, Right expands the collapsed folder just above the focused row. Names use a small themed `PromptWindow` (MessageBox ignores the app theme).
- Tests: `FolderTests.cs`, 19 tests: v1 → v2 migration of favorites, CRUD and encrypted names at rest, one folder per chat, unknown folder rejected, delete returns chats to Recent and Favorites is protected, prune + chat re-sync keep assignments, clearing the account cache removes folders, ordering, engine create/move/favorite/reorder/rename/collapse/delete/restart, and sidebar layout (section order, collapsed headers with unread, empty folders as drop targets, filter across folders, hidden-only, accessible names, name normalization). Build (Release), format and 168 tests pass.
- Dev preview seeds a favorite, an expanded "Projects" folder (group chats) and a collapsed "Customers" folder. Checked by window capture in dark and light: sidebar, header context menu, chat "Move to folder" submenu, New folder and Delete folder dialogs (new Debug popups `--dev-popup=newfolder|deletefolder|foldermenu|movemenu`). `--bench-scroll`: no regression (BENCHMARKS.md, "Chat folders").
- Not checked: drag-and-drop and arrow-key navigation by real input (captures run in a background window; the handlers are wired but were exercised only by code review), Narrator reading the header names aloud, and folders with the offline cache disabled by policy (in-memory cache: folders then last only for the session). Nothing here calls Graph, so there is nothing to validate against a tenant.

## Not verified here (needs a real tenant)

- Interactive sign-in, WAM broker, and CAE challenge handling against Entra ID.
- Every Graph call against live data, including all channel endpoints. These calls are verified only against documented request and response shapes in stub-based tests.
- Toast delivery with real incoming messages, and multi-account switching with two real accounts.

## Fixed during development

- At the very top of the message list, wheel-up or PageUp raised no `ScrollChanged`, so older history never loaded. Wheel and key handlers now also trigger history paging. This was found by the scroll benchmark.
- MSAL warnings flooded the log, so MSAL logging is now set to Error. The light title bar in dark theme now uses the DWM immersive dark mode attribute.
- File-name sanitizer treated `a:b.txt` as a drive path. Separators are now split manually.
- Dark theme: checkbox, radio button and combo text was nearly black. Fluent `ThemeMode` inserted its dictionary at merged index 0, `ThemeService` replaced index 0 with the colour dictionary, and the controls fell back to Aero2. Fixed with the app's own implicit control styles (see "UI redesign").
- Dark theme: message text was nearly black on the dark background. The message `ListBoxItem` fell back to the system `ControlText` brush. The item style and `MessageBodyView` now set `TextPrimary` explicitly. Verified by pixel sampling of a capture (brightest text pixel 30 → 231).
- Security: the key-value table (profile, cursors) was stored in plaintext. Values are now AES-GCM encrypted like other payloads, and legacy plaintext rows are deleted on startup.

## Open items

See ROADMAP.md, phases 5, 5b and 6. Known limitations are listed in SECURITY.md and GRAPH_API_MATRIX.md.
