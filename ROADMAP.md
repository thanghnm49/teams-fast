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
| 5d. Chat folders G2 | Opt-in folder sync across PCs through `folders.json` in the OneDrive app folder (per-field last-writer-wins with tombstones, eTag/If-Match, debounced upload, pull every 3 min); folder rules that file chats not placed by hand (kind, title text ignoring case and Vietnamese diacritics, member) | ✅ Done in code; live-tenant validation of the app folder pending |
| 5b. Optional realtime relay | A small tenant-hosted HTTPS service that receives Graph change notifications (`/chats/getAllMessages` or per-chat subscriptions) and fans them out to signed-in clients over WebSocket. The polling path stays as the fallback | ⏳ Not started (requires server infrastructure and a decision from the tenant owner) |
| 6. Production readiness | Code signing, MSIX or installer, a toast COM activator (relaunch from Action Center), auto-update channel, crash reporting (opt-in, no content), live-tenant soak test and benchmarks, accessibility audit with Narrator | ◐ Partially done: publish script with ReadyToRun and zip, benchmarks on synthetic data (scrolling, and conversation/thread switching with a no-leak check), security documentation |

## Next steps, in priority order

1. Live-tenant validation of every row in GRAPH_API_MATRIX.md, plus BENCHMARKS.md numbers against real data.
2. Code signing plus an MSIX package, which also gives a stable AUMID for background toast activation.
3. Milestone E (deferred by the owner).
4. Relay service, if near-instant delivery across all chats and channels is required.
5. Chat folder follow-ups (Milestone G):
   - More rule conditions (e-mail domain of members, chat created after a date) and a "back to automatic" action for chats placed by hand.
   - Channels in folders (folders currently hold chats only; the Teams rail is separate).
   - Keyboard access to folder headers themselves (rename, reorder, delete). Today Left/Right on a chat row collapse and expand folders and Ctrl+1..9 jumps to a folder, but the header menu needs a mouse.
