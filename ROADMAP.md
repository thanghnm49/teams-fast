# Roadmap

The stack is C#/.NET 10 LTS + WPF. It replaced the original Rust/GPUI brief at the owner's request; the phase structure is unchanged.

| Phase | Scope | State |
|---|---|---|
| 1. Foundation | Solution, central package management and lock files, config loader and validation, MSAL auth (PKCE, WAM optional, CAE), typed Graph client with retry/throttling, logging without secrets | ✅ Done |
| 2. Messaging MVP | Chat list, conversation view, sanitized native rendering, send, mentions, reply-as-quote, edit, delete, reactions, mark read, new chat | ✅ Done |
| 3. Storage & sync | Encrypted SQLite cache per account, local-first startup, adaptive polling, history paging, optimistic send, reconciliation, pruning | ✅ Done |
| 4. Desktop UX | Fluent dark/light, compact density, font scaling, tray, toasts, single instance, keyboard shortcuts, presence, multi-account, settings, accessibility names, high DPI | ✅ Done |
| 5. Teams, channels, calendar, files | Teams rail, channels, channel posts with paging, threads (reply, edit, delete, reactions, mentions), local channel activity, channel toasts, post subjects, server-side hide (Milestone A), message search (Milestone B), people search in the sidebar, calendar agenda with meeting reminders (Milestone D), inline images and file upload as reference attachments (Milestone C) | ✅ Done in code; live-tenant validation pending |
| 5c. Chat folders (Milestone G) | TeamsFast-local folders that group chats like Teams' custom sections: a built-in Favorites folder (replaces the favorite flag), user folders with create/rename/delete/reorder, collapsible headers with unread counts, "Move to folder" and drag-and-drop, stored per account in the encrypted cache | ✅ Done in code (Graph has no API for Teams' chat sections, so nothing to validate against a tenant) |
| 5e. Milestone G4 | Vertical folder tab strip (All, Favorites, user folders; click filters, drag to reorder, drop a chat on a tab to file it, Ctrl+1..9 / Ctrl+PageUp/Down), hover react bar fix, unread count on the taskbar icon, moderate UI refresh (rounder bubbles/rows/composer, title bar colors) | ✅ Done in code; mouse behavior checked in the dev preview only |
| 5f. Milestone G5 | One merged nav column (new chat + calendar on top, folders and teams in the middle, settings + account at the bottom); in-app preview of images, PDF, Office and text files from file cards and inline images | Built and unit-tested; not looked at or run on a live tenant |
| 5g. Milestone H1 | UI bug fixes: list follows the newest message (pure `BottomPinTracker`), reaction author names with "You" and a directory lookup, optimistic reactions with rollback, new messages update the chat summary at once, open chat marked read while in front, monotonic read marker, `--dev-incoming` preview tool | Built, unit-tested and checked in the dev preview; not verified on a live tenant |
| 5h. Milestone H2 | Lighter message rows and lists (single body rebuild, shared menus and templates, image size memo, shared avatar brushes, incremental sidebar updates, paged history built before insert) | In the tree; not benchmarked and not looked at on screen |
| 5i. Milestone H3 | SQLite off the UI thread, render models built on the thread pool, poll results that match the cache are dropped, threads open with 60 replies and page older ones, no open-chat polling while hidden to the tray | Built and unit-tested; no measurements by the owner's choice; not verified on a live tenant |
| 5d. Chat folders G2 | Opt-in folder sync across PCs through `folders.json` in the OneDrive app folder (per-field last-writer-wins with tombstones, eTag/If-Match, debounced upload, pull every 3 min); folder rules that file chats not placed by hand (kind, title text ignoring case and Vietnamese diacritics, member) | ✅ Done in code; live-tenant validation of the app folder pending |
| 5b. Optional realtime relay | A small tenant-hosted HTTPS service that receives Graph change notifications (`/chats/getAllMessages` or per-chat subscriptions) and fans them out to signed-in clients over WebSocket. The polling path stays as the fallback | ⏳ Not started (requires server infrastructure and a decision from the tenant owner) |
| 6. Production readiness | Code signing, MSIX or installer, a toast COM activator (relaunch from Action Center), auto-update channel, crash reporting (opt-in, no content), live-tenant soak test and benchmarks, accessibility audit with Narrator | ◐ Partially done: publish script with ReadyToRun and zip, benchmarks on synthetic data (scrolling, and conversation/thread switching with a no-leak check), security documentation |

## Mobile (Milestones M)

Native apps (SwiftUI for iOS, Kotlin/Compose for Android) aiming at desktop parity. Shared JSON vectors in `mobile/fixtures/` keep the ports honest. iOS builds only in GitHub Actions.

| Milestone | Scope | State |
|---|---|---|
| M0. Foundation & CI | `mobile/ios` (XcodeGen, SwiftUI shell, notification extension stub, `TeamsFastKit` package) and `mobile/android` (Gradle, Compose shell), shared fixtures and exporter, GitHub Actions for both, config via `Secrets.xcconfig` / `local.properties` | ✅ Done in code. Android: Gradle build and unit tests verified locally. iOS: written without a Mac, so it is awaiting its first GitHub Actions run |
| M1. Auth, Graph, cache | MSAL sign-in (PKCE), typed Graph client with retry/throttling, encrypted local cache, local-first chat list (`GET /me`, `GET /me/chats`) | ✅ Done in code. Android verified on an emulator 2026-12-07. iOS (MSAL iOS, URLSession Graph client, GRDB + AES-GCM cache, chat-list sync, Home screen, DEBUG dev preview) written without a Mac: awaiting the first CI run |
| M2. Chat | Chat list, conversation view, sanitized rendering, send, edit, delete, reactions, mark read, sync | ◐ Built. iOS: HTML sanitizer, message cache and sync, conversation screen, composer with mentions, reactions, read marks, presence, new chat, dev preview with synthetic messages; written without a Mac, awaiting the first CI run and a device check (see PROGRESS.md "Mobile M2"). Android: see PROGRESS.md |
| M3. Teams, channels, search | Teams and channels, threads, message and people search | Not started |
| M4. Calendar & files | Calendar agenda, attachments, file preview | Not started |
| M5. Folders & folder sync | Local chat folders and rules, OneDrive `folders.json` sync | Not started |
| M6. Relay & push | Small relay service that keeps no user tokens and no message content. The app creates delegated Graph subscriptions with `includeResourceData=false` pointing at the relay; the relay pushes "chat X has new messages" via APNs/FCM; the iOS Notification Service Extension / Android FCM handler fetch the content from Graph. Owner decisions needed: relay host, Apple Developer account, Firebase project | Not started |
| M7. Release | Signing, TestFlight / Play internal track, accessibility pass, store metadata | Not started |

## Next steps, in priority order

0. Look at the H2 templates (message rows, hover bar, thread link, reaction pills) in light and dark theme, and open a chat, a thread and scroll history once to see H3 work as intended; benchmark H2/H3 only if the owner asks.
1. Live-tenant validation of every row in GRAPH_API_MATRIX.md, plus BENCHMARKS.md numbers against real data.
2. Code signing plus an MSIX package, which also gives a stable AUMID for background toast activation.
3. Milestone E (deferred by the owner).
4. Relay service, if near-instant delivery across all chats and channels is required.
5. Chat folder follow-ups (Milestone G):
   - More rule conditions (e-mail domain of members, chat created after a date) and a "back to automatic" action for chats placed by hand.
   - Channels in folders (folders currently hold chats only; the Teams rail is separate).
   - Keyboard access to folder headers themselves (rename, reorder, delete). Today Left/Right on a chat row collapse and expand folders and Ctrl+1..9 jumps to a folder, but the header menu needs a mouse.
