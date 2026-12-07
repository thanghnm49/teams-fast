# Handoff

_Last updated: 2026-12-03, after Milestone H3 (H1, H2 and H3 uncommitted). Read this instead of re-reading the codebase: it maps the repo, the
state, how to run everything, and what is left. Keep it current, or fold it into PROGRESS.md and delete it._

## 1. What TeamsFast is

A native Windows Microsoft Teams client: C# / .NET 10 LTS + WPF (it replaced an earlier Rust/GPUI brief at the owner's
request). Local-first — encrypted per-account SQLite cache, MSAL sign-in with PKCE (WAM broker optional), a typed Graph
client with retry/throttling, polling sync with history paging, chat folders stored locally (optional OneDrive sync),
teams/channels with threads, message and people search, a calendar agenda with meeting toasts, and attachments.

Supporting docs: `README.md` (Entra registration, config, packaging), `ARCHITECTURE.md` (decisions, data flow, storage),
`GRAPH_API_MATRIX.md` (every endpoint, scope and fallback), `PROGRESS.md` (what was verified, and how), `BENCHMARKS.md`
(measured numbers), `SECURITY.md` (threat model, logging rules), `ROADMAP.md` (plan and state).

## 2. State right now

- **HEAD** is *Milestone G5: merged nav column, in-app file preview* (`f30df38`, plus a docs-only follow-up commit); before it
  `2dae7d8` (G4: folder tabs, hover react fix, taskbar badge, UI refresh) and `4a31b77` (G3: status session, hover bar, Windows
  toasts, jump to latest).
- **Working tree**: Milestones H1 (UI bug fixes), H2 (lighter rows and lists) and H3 (UI thread and poll work) are uncommitted on top of G5, together with an earlier uncommitted fix in `MainWindow.xaml` (the `</Grid>` around `PreviewPanel`). The `packages.lock.json` files show as modified because builds without `-r win-x64` prune them (section 6); do not commit that. No branches, no stashes.
- **Verified 2026-12-03 (H3)**: Debug and Release builds with 0 warnings, `dotnet format --verify-no-changes` clean, all 321 tests pass (H3 added 10, H1/H2 brought it to 311; G5 added the
  file-preview policy tests and changed the tab tests; see PROGRESS "Milestone G5"). The G5 layout and previews were never looked
  at or run (screen capture was declined), so check them first.
- **`artifacts/TeamsFast-win-x64-framework-dependent`** (and its `.zip`) was published 2026-12-01 from the G5 tree with
  `tools/publish.ps1` (Release build succeeded, 37.6 MB); it matches the G5 code, not the docs-only follow-up commit.
  The local `.env` beside the exe is the owner's config and is preserved across publishes (never zipped).
  Republished 2026-12-03 from the H1-H3 working tree (version 0.1.0), and `artifacts/installer/TeamsFast-Setup-0.1.0.exe`
  (Inno Setup, per-user, unsigned) was built from it with `tools/make-setup.ps1`; silent install and uninstall were tested.
- **Milestones**: phases 1–5, 5c (folders) and 5d (folder sync + rules) are done in code. 5b (realtime relay) is not
  started — it needs a tenant-hosted service and an owner decision. Phase 6 (production readiness) is partial: publish
  script, benchmarks, security docs. Nothing is validated against a live tenant (see section 9).

### What G5 changed (read before touching the left column or attachments)

- **One nav column (76 px) replaces the rail + folder strip.** `MainWindow.xaml`, `x:Name="NavColumn"`: header (New chat, Calendar toggle
  `NavToggleButton`), a scrolling middle (`FolderTabStrip`, divider, Teams list, Teams notice) and a footer (Settings, avatar menu
  `MeButton`). There is no Chats button: any folder tab returns to the chat list (`ShellViewModel.SelectTab` runs `ShowChats()` first;
  Ctrl+1..9 and Ctrl+PageUp/Down go through it). `FolderTabViewModel.IsHighlighted` = active tab AND chat view (not Calendar / a team),
  kept up to date by `ShellViewModel.UpdateTabHighlight`. `ChatSidebarLayout.Tabs` now always returns at least All, so the strip is always
  shown. The Sidebar grid holds only `SidebarInner`; collapsing it no longer hides navigation.
- **File preview.** Click a file card or an inline image: `MessageBodyView` raises the bubbling `PreviewRequestedEvent`
  (`PreviewRequestedEventArgs.Target` = `PreviewTarget`), `MainWindow.OnPreviewRequested` calls `ShellViewModel.Preview.Open`.
  Pieces: `TeamsFast.Core/Files/FilePreviewPolicy.cs` (classify, size caps, sharing-url encoding; tested), `GraphClient.ResolveSharedItemAsync /
  DownloadDriveItemAsync / GetThumbnailAsync` (redirects followed by hand: https only, token never leaves Graph),
  `Services/FilePreviewService.cs` (64 MB memory LRU, card/thumbnail memo including failures), `Services/PdfPreview.cs` (Windows.Data.Pdf, one
  page open at a time), `ViewModels/FilePreviewViewModel.cs` (+ `PreviewPageViewModel`, pages render only while scrolled into view), overlay XAML
  `PreviewPanel` and `Preview*` handlers in `MainWindow.xaml(.cs)`. Office files are converted by Graph (`content?format=pdf`). Ctrl+click or the
  context menu still opens the browser. Esc closes. `ImageCache` still serves inline images.
- **Not verified:** nothing here was run against a live tenant, and the layout was not looked at (screen capture was declined during the
  session). Check the nav column in light and dark theme and a narrow window, then preview a PDF, .docx, .xlsx, .txt, image and .zip.

### What G4 changed (read before touching the sidebar or message template)

- **Folder tab strip** replaces the collapsible folder headers in normal use. `ChatSidebarLayout.Tabs` + `Build(..., activeTabKey)`
  (`TeamsFast.Core/Models/Folders.cs`); `FolderTabViewModel` (`SidebarItemViewModel.cs`); `ShellViewModel.FolderTabs/ActiveTabKey/
  UpdateFolderTabs/ReorderFolderAsync`; strip XAML + drag handlers in `MainWindow.xaml(.cs)` (`FolderTab_*`). Headers still
  appear while filtering and for Hidden. Drag reorder reuses `SyncEngine.MoveFolderAsync(id, delta)`. Active tab is stored
  in the cache kv as `ui.activeTab`.
- **Hover bar**: lives in a `Grid` wrapping the bubble, `TranslateTransform Y=-18`, shown by `IsMouseOver` of the
  `ListBoxItem` or `MessageViewModel.IsActionsOpen` (the "..." popup). Never put it back in a zero-height host: layout clips it.
- **Taskbar badge**: `Services/TaskbarBadge.cs` -> `MainWindow.UpdateTaskbarBadge` (`TaskbarItemInfo.Overlay`); setting
  `ShowTaskbarBadge`. Counts unread chats, not messages.
- **Title bar colors**: `ThemeService.ApplyTitleBar` (DWM attributes 35/36, after the palette swap).

### What H3 changed (read before touching the cache, message view models or polling)

Not measured (the owner said no benchmarks) and not run in the dev preview; see PROGRESS "Milestone H3".

- **Cache off the UI thread**: `CacheDatabase.OpenAsync` starts with `PoolSwitch`, so every public method continues on the thread pool. Anything that awaits the cache and then touches UI state must not use `ConfigureAwait(false)`. Fire-and-forget writes of one key must be chained (`ShellViewModel.RememberInOrderAsync`) because order is no longer implied by synchronous completion.
- **Render models**: `ViewModels/MessageRender.cs`. `MessageStreamViewModel.Prepare(...)` builds renders on any thread; `ReplaceAllAsync`, `LoadOlder` and `ShellViewModel.ApplyOnUiThread` use it; `Apply(update, prepared)`, `UpsertMessage(m, prepared)`. Updates during the first load are held and replayed (`TryDefer`); `UpsertMessage` drops a version older than the shown one. A render is used only for the exact message instance it was built from.
- **Poll**: `SyncEngine.SyncChatMessagesAsync` drops messages equal to the cache (`ChatMessageItem.ContentEquals`, `CacheDatabase.GetMessagesAsync`); no event, prune or write when nothing changed.
- **Threads**: 60 newest replies (`ChannelService.ThreadPageSize`), `LoadOlderRepliesAsync`, root kept by `PinnedHeadCount`, `ThreadList` pages like `MessageList`.
- **Hidden window**: `SyncEngine.IsWindowVisible` (from `MainWindow.IsVisibleChanged` via `ShellViewModel.SetWindowVisible`) stops open-chat polling; the chat list keeps polling. Channel polling is not affected.

### What H2 changed (read before touching message rows, templates or the sidebar list)

In the tree, not benchmarked, not looked at on screen. `MessageBodyView` builds its content once per measure and shares its context menus; `ImageCache` remembers inline image sizes; `AvatarView` shares frozen brushes; `MainWindow.xaml` has one shared message `ContextMenu` and the `MessageHoverBarTemplate`/`ThreadLinkTemplate` templates; `ListSync.Apply` updates the sidebar incrementally; history pages are built before they enter the list; `--bench-scroll-hover` (Debug) drives real wheel input. Details in PROGRESS "Milestone H2".

### What H1 changed (read before touching scrolling, reactions or unread)

- **Scrolling**: `TeamsFast.Core/Ui/BottomPinTracker.cs` (pure, tested) decides when a message list follows its newest message; `App/Controls/PinnedListScroller.cs` feeds it from a `ListBox` (own scroll viewer only, wheel/keys/scrollbar as user intent) and scrolls; `MainWindow` has one for `MessageList` and one for `ThreadList`. `MessageStreamViewModel.ScrollToEndRequested` now carries `ScrollToEndEventArgs.FromMe`. Prepend keeps the first visible message in place (`RunAnchoredAsync`). Never recompute "pinned" from the offset alone again: content growth is not a user scroll.
- **Reactions**: `Core/Models/Reactions.cs` (`ReactionKeys`, `ReactionSummary`, `ReactionChip`), `Core/Models/PeopleDirectory.cs`, `Sync/UserNameResolver.cs` (`GET /users/{id}`), `MessageReaction.ReactionName/ContentUrl` for custom reactions. `SyncEngine/ChannelService.ToggleReactionAsync` are optimistic with rollback and ignore a second click in flight.
- **Unread**: `ConversationViewModel` marks the open chat read (debounce `ReadMarkPolicy.Debounce`) when messages from others arrive while the window is in front and the list is at the end; `SyncEngine.MarkReadAsync` considers the newest cached message; `SyncEngine.UpdateSummaryFromMessagesAsync` updates the chat summary after the open chat's message sync; `GraphMapper.ToChat` never moves `LastReadAt` or the last-message fields backwards.

## 3. Repo map

| Project | Role | Start here |
|---|---|---|
| `src/TeamsFast.App` | WPF shell, all UI, dev preview, benchmarks | `App.xaml.cs` (startup, CLI flags), `Views/MainWindow.xaml` + `.cs` (one window; `MainWindow.Bench.cs` is Debug-only), `ViewModels/ShellViewModel*.cs` (the hub: sidebar, selection, toasts, polling; `.Navigation.cs` = folder jumps and last chat, `.FolderSync.cs` = OneDrive folder sync glue) |
| | | `ViewModels/ConversationViewModel.cs` → `MessageStreamViewModel.cs` (one message list: paging, live updates, the 300/200-row cap), `MessageViewModel.cs`, `ChannelViewModel.cs`, `SearchViewModel.cs`, `CalendarViewModel.cs`, `SettingsViewModel.cs`, `ChatListItemViewModel.cs`/`SidebarItemViewModel.cs` |
| | | `Services/`: `AppSession.cs` (wires auth + graph + cache + sync), `DevPreview.cs` (synthetic Graph stub and `--dev-*` flags), `ImageCache.cs`, `SettingsStore.cs`, `ThemeService.cs`, `PerfCounters.cs` (`PerfCounters` + `LiveObjects`), `AppPaths.cs`, `FileLogger.cs` |
| | | `Themes/Colors.Dark.xaml`, `Colors.Light.xaml`, `Controls.xaml` (all implicit control styles and the `InputBox`/composer templates) |
| `src/TeamsFast.Core` | Models, pure logic, no I/O | `Models/*.cs` (`Reactions.cs`, `PeopleDirectory.cs`), `Ui/` (`BottomPinTracker`, `ReadMarkPolicy`), `Configuration/AppConfig.cs` (validation, scopes), `Html/` (tokenizer, sanitizer, outgoing builder, `SearchSnippet`, `UrlPolicy`), `Abstractions/Abstractions.cs` |
| `src/TeamsFast.Auth` | MSAL | `AuthService.cs` (PKCE, optional WAM, CAE) |
| `src/TeamsFast.Graph` | Graph calls | `GraphClient.cs` (typed calls, retry/throttle, token only to graph hosts), `GraphMapper.cs` |
| `src/TeamsFast.Storage` | Cache | `CacheDatabase.cs` (SQLite, schema v3, AES-GCM payloads, folders/rules/layout/assignments), `AesGcmCacheProtector.cs` |
| `src/TeamsFast.Sync` | Data engines | `SyncEngine.cs` + `SyncEngine.Folders.cs` (chats, messages, history, pruning, folders/rules/layout), `ChannelService.cs`, `CalendarService.cs`, `PresenceTracker.cs`, `FolderSyncService.cs` (`folders.json` in the OneDrive app folder, last-writer-wins) |
| `src/TeamsFast.Platform` | Windows | `ToastNotifier.cs` (lazy WinRT), `TrayIcon.cs`, `DpapiKeyStore.cs` |
| `tests/TeamsFast.Tests` | xunit, 321 tests, fake HTTP handler | `MilestoneH3Tests` (content equality, no-op poll, hidden window, thread paging, cache thread hop), `MilestoneH2Tests` (image sizing, list sync), `MilestoneH1Tests` (pin tracker, reactions, mark read), `GraphTests`, `StorageSyncTests`, `CoreTests`, `ChannelTests`, `SearchTests`, `PeopleSearchTests`, `CalendarTests`, `AttachmentTests`, `FolderTests`, `FolderSyncTests`, `FolderRuleTests`, `MilestoneATests` |
| `tools/` | Dev utilities | `publish.ps1`, `capture-window.ps1` (now `-FocusName`), `make-icon.ps1`, `sample-brightness.ps1` |

## 4. Commands

In this sandbox `dotnet` and the app's log/cache directories are outside what the confined shell may write, so run these
with full access (see section 6):

```powershell
# quick loop (assets already restored)
dotnet build TeamsFast.slnx -c Debug --no-restore -nodeReuse:false
dotnet build TeamsFast.slnx -c Release --no-restore -nodeReuse:false
dotnet format --verify-no-changes --no-restore
dotnet test TeamsFast.slnx -c Debug --no-build -nodeReuse:false      # 321 tests

# packaging (restores the win-x64 graph of packages.lock.json)
powershell -File tools/publish.ps1                                  # artifacts/, keeps the local .env
powershell -File tools/make-setup.ps1 [-SkipPublish]                # artifacts/installer/TeamsFast-Setup-<version>.exe (needs Inno Setup 6)
```

Run the Debug build for every UI flag; all of them are inside `#if DEBUG` and absent from Release:

```powershell
$exe = 'src\TeamsFast.App\bin\Debug\net10.0-windows10.0.19041.0\TeamsFast.exe'
& $exe --dev-preview                      # synthetic chat view
& $exe --dev-preview --dev-team           # channel + thread
& $exe --dev-preview --dev-search=deploy  # message search   (--dev-search-open=channel|chat)
& $exe --dev-preview --dev-people=lan     # people search    (--dev-people-open)
& $exe --dev-preview --dev-calendar       # agenda
& $exe --dev-preview --dev-attach         # attachment chips (--dev-attach-send uploads)
& $exe --dev-preview --dev-settings       # Settings        (--dev-settings=CardName)
& $exe --dev-preview --dev-popup=presence|density|newchat|tooltip|newfolder|deletefolder|foldermenu|movemenu|rules
& $exe --dev-preview --dev-theme=light --dev-screen=signin|config
& $exe --dev-preview --dev-folder-sync    # merges a fake OneDrive app folder
& $exe --dev-preview --dev-tab=Projects    # opens a folder tab
& $exe --dev-preview --dev-incoming=3      # another user posts to the first chat every 3 s (default 5): inline image without a size, code block,
                                           #   reactions without display names (like/heart, a custom one), an older message that gains reactions

```

Benchmarks (Debug, dev preview) print one `perf ...` line to `%LOCALAPPDATA%\TeamsFast\logs\teamsfast-<yyyyMMdd>.log`:

```powershell
& $exe --dev-preview --bench-scroll                     # scrolling, layout and frames
& $exe --dev-preview --bench-chats=37                   # switch 37 chats, leak check (--bench-keep to keep the window)
& $exe --dev-preview --dev-team --bench-threads=12      # switch 12 threads, leak check
```

Captures (`-FocusName` focuses a control by `AutomationProperties.Name`, which is how caret/focus state becomes visible):

```powershell
powershell -File tools/capture-window.ps1 -Exe $exe -Out shot.png -WaitSeconds 6 `
    -Arguments '--dev-preview' -FocusName 'Find a chat or person'
```

## 5. What the last two commits did

`5538064` (previous session) — the conversation benchmarks and the memory work:

- `Service/PerfCounters.cs`: `PerfCounters` (named timings) and `LiveObjects` (weak table of view models, so a benchmark
  can prove old conversations are collected). `MessageStreamViewModel` and `MessageViewModel` register themselves.
- Benchmarks `--bench-chats` / `--bench-threads` in `MainWindow.Bench.cs`; result: no leak (see BENCHMARKS).
- Message cap in `MessageStreamViewModel`: at most 300 rows, trimmed to 200 only when the user is at the bottom, never
  while reading history or editing; scrolling up reloads from the cache. `ImageCache`'s "missing" key set is bounded.
- Navigation polish: Ctrl+1..9 jumps to the Nth folder, the last open chat is restored per account, the Teams rail
  shows a dot for teams with new channel activity.

`602afc7` (this session) — the caret fix, from a user screenshot:

- Root cause: WPF's `TextBoxBase` already insets the text view by `Padding`, and the `InputBox`, composer,
  thread-composer and subject templates *also* bound `Padding` to `PART_ContentHost.Margin`, so text and caret sat one
  padding-width right of the placeholder (sidebar search: 61 px vs the placeholder at 31 px).
- Fix: no `Margin` on any `PART_ContentHost`; placeholders moved to the real text origin (30 px search fields, 12 px
  composer/subject, 10 px new-chat dialog); `SearchBox` `Padding` back to 30 (it had been halved to compensate); subject
  `Padding="4,6"` behind its 8 px underline. Never bind `Padding` to the content host again.
- `tools/capture-window.ps1 -FocusName` (UI Automation focus before the capture) and `.gitattributes`
  (`* text=auto eol=lf`, after the tree drifted to CRLF).
- Verified by pixel measurement and captures: caret at the placeholder's left edge in the sidebar search, the message
  search and the composer.

## 6. Environment (this machine, this sandbox)

- **Sandbox writes**: the confined shell cannot write inside repo subdirectories, `%LOCALAPPDATA%` or `%TEMP%` of the
  app. `dotnet build/test/publish`, reading the app log, and any script that writes files need a command run with full
  access. Symptoms if not: `MSB4018 UnauthorizedAccessException` on `obj\...`, or `touch: Permission denied`. It is a
  sandbox/integrity-label issue, not a repository defect — do not "repair" file permissions for it.
- **Stale MSBuild nodes**: `dotnet build` prints `Build FAILED` with `0 Error(s)` and no message. Add `-nodeReuse:false`.
- **Lock files**: `dotnet build` without `-r win-x64` prunes the `net10.0/win-x64` sections from the committed
  `packages.lock.json` files. Use `--no-restore` for quick checks, or `tools/publish.ps1`, which restores them.
- **Line endings**: `.gitattributes` pins LF. If `git status` lists files you never touched, that is a CRLF write.
- **Single instance**: the app exits if an instance is already running; a capture tool then finds no window
  (`hwnd cannot be IntPtr.Zero`). `Get-Process TeamsFast | Stop-Process -Force` first.
- **Captures of a running app**: in this environment the window can start minimized (UI Automation `WindowPattern.SetWindowVisualState(Normal)` restores it) and another window may hold the foreground, which the app reads as "window not in front" (open chat not marked read). `SetForegroundWindow` after a synthetic Alt key press works; check `GetForegroundWindow` before judging read/unread behavior.
- **Rendering**: software rendering is the default (the GPU driver added ~170 MB of images); Settings → Performance
  switches to hardware for benchmarks, `TEAMSFAST_RENDER=hardware|software` overrides per run.
- **Config**: `.env` beside the exe, `%APPDATA%\TeamsFast\.env`, or real environment variables (that order, reversed
  precedence). Template in `.env.example`. Without a valid `AZURE_CLIENT_ID`/`AZURE_TENANT_ID` the app shows the
  configuration screen; with `--dev-preview` it runs on synthetic data and needs nothing.

## 7. Conventions

- Warnings are errors (`TreatWarningsAsErrors`, `AnalysisLevel latest`); `dotnet format --verify-no-changes` must stay
  clean; every behavior change comes with tests (the count is 321 — keep it moving up, not down).
- Update the docs in the same commit: `PROGRESS.md` (verified behavior, "Fixed during development"), `BENCHMARKS.md`
  (measured numbers only, with the method), `GRAPH_API_MATRIX.md` (endpoints/scopes/403 behavior), `ROADMAP.md` (state),
  `SECURITY.md` (new data flows, logging rules).
- Debug-only code lives inside `#if DEBUG`: `DevPreview`, `--dev-*`/`--bench-*` flags, `MainWindow.Bench.cs`,
  `LiveObjects.Track` calls. Release must never reference them.
- Commit style follows the history: `Area: summary` (`Fix: ...`, `Milestone G2: ...`).
- The owner's rule: do not commit, push or rewrite history unless asked; leave the tree clean or say what is pending.

## 8. Next steps, in priority order

00. **Look at H2 and H3 by eye**: the H2 templates (message rows, hover bar, thread link, reaction pills; light and dark), open a chat and a long thread (scroll up for older replies), hide the window to the tray and show it again (the open chat should refresh at once). None of H2/H3 was benchmarked or visually checked; benchmark only if the owner asks (`--bench-chats`, `--bench-scroll`, `--bench-scroll-hover`).

0. **Not yet checked by eye**: the taskbar overlay (red count on the icon), the tray tooltip, the folder strip in light theme
   with long folder names, dropping a chat on a tab, Ctrl+PageUp/Down, and the published exe itself (only the Debug dev
   preview was driven with a real mouse).
1. **Live-tenant validation** — the biggest unknown. Sign-in (WAM, CAE), every row of `GRAPH_API_MATRIX.md`, toasts with
   real messages, multi-account switching, and the OneDrive app folder for folder sync. The dev preview cannot cover any
   of it.
2. **BENCHMARKS on real data** — the preview has no avatars (image cache reports `entries=0`) and short messages. Optional
   soak mode (switch conversations on a timer for an hour) if a retention curve is wanted; re-run `--bench-chats` /
   `--bench-threads` after future memory work.
3. **ROADMAP phase 6** — code signing, MSIX with a stable AUMID, a toast COM activator (relaunch from Action Center),
   auto-update, opt-in crash reporting, accessibility audit with Narrator.
4. **Milestone E** — deferred by the owner (see ROADMAP).
5. **G5 follow-ups** — per-folder icons, Left/Right between the images of one message in the preview, syntax highlighting for text,
   search inside a document, a tab-strip collapse for very short windows.
   **G4 follow-ups** — tab icons/emoji per folder, unread count per message instead of per chat on the badge, chat order
   within a folder (pin/drag), keyboard reorder of tabs (Alt+Up/Down), a tab strip collapse for narrow windows,
   concurrent-reorder merge test for folder sync (order is a per-folder integer, so two PCs reordering at once can
   interleave), remaining UI refresh items from the plan (conversation header 56 px, thin scrollbars, grouped-bubble corners).
6. **Folder follow-ups** — more rule conditions (member e-mail domain, created-after), "back to automatic" for chats
   placed by hand, channels in folders, keyboard access to folder headers.

## 9. Not verified anywhere yet

Interactive sign-in (WAM/CAE), every Graph call against live data, toast delivery, multi-account switching, Narrator
reading the app, high-contrast themes, folder-tab drag-and-drop in the published build, keyboard access to tabs and headers with real input, and the OneDrive
app-folder path (provisioning, eTag format, clock skew between two PCs). Also unmeasured on real data: the 300-row cap's
saving per row. See PROGRESS "Not verified here", `SECURITY.md` and `GRAPH_API_MATRIX.md`.

## 10. If you get stuck

- **Reproduce a screen without a tenant**: `--dev-preview` + the flag list in section 4; the title bar and a banner say
  it is synthetic data.
- **A performance question**: run the matching benchmark and read the `perf` line; the method is described at the top of
  each BENCHMARKS section.
- **A visual/theme question**: `Themes/Colors.*.xaml` for palette, `Themes/Controls.xaml` for behavior; contrast ratios
  and the reasons behind the palette are in PROGRESS ("UI redesign").
- **A sync/storage question**: `CacheDatabase` holds the schema and the encrypted payload shape; `SyncEngine` decides what
  survives pruning; `PROGRESS.md` explains why folders and assignments live apart from `chats`.
- **A Graph question**: `GRAPH_API_MATRIX.md` first — it records scopes, consent requirements and what the app does on
  403/not-consented, which is usually the answer.
