# Handoff

_Last written: 2026-11-30, by the DSH session that added the conversation benchmarks and the caret fix. This file is
session continuity, not project history: PROGRESS.md is the project log, BENCHMARKS.md holds the numbers, ROADMAP.md the
plan. Delete this file once its content is either committed or folded into PROGRESS.md._

## 1. Where the tree stands

- **HEAD** `5538064` — *Milestone G2: memory cap, conversation benchmarks, folder jumps, last chat* (2026-11-30,
  author thanghnm, Co-Authored-By Claude). It contains the benchmark harness from the previous session and the
  300/200-row message cap, Ctrl+1..9 folder jumps, last-chat restore and the Teams rail activity dot.
- **Uncommitted, nothing staged** — the caret fix, ready to review and commit:

  | Path | What changed |
  |---|---|
  | `src/TeamsFast.App/Themes/Controls.xaml` | `InputBox`: `PART_ContentHost` without the duplicated `Padding` margin (+ comment) |
  | `src/TeamsFast.App/Views/MainWindow.xaml` | same for composer, thread composer, subject box; placeholder margins 30 / 12; `SearchBox` `Padding` 15 → 30; subject `Padding` 12 → 4 |
  | `src/TeamsFast.App/Views/NewChatWindow.xaml` | placeholder margins 11 → 10 |
  | `tools/capture-window.ps1` | new `-FocusName` option (UI Automation focus before the capture) — added to verify the fix |
  | `PROGRESS.md` | one bullet under "Fixed during development", plus this Handoff section |
  | `.gitattributes` | **new file, never committed**: `* text=auto eol=lf` (see section 3) |
  | `HANDOFF.md` | **new file**, this document — decide whether to commit or delete it after folding it into PROGRESS.md |

- **Verified on this tree (2026-11-30)**: Debug and Release build with 0 warnings, `dotnet format
  --verify-no-changes` clean, 212 tests pass.
- **`artifacts/` was republished 2026-11-30 08:44** from HEAD + the uncommitted fix (37.4 MB, local `.env` kept), so the
  exe is current; republish after any further edit.

## 2. The pending change: caret sat inside its own placeholder

Reported with a screenshot: the sidebar search box, focused and empty, drew its caret ~30 px into
"Chats and people (Ctrl+K)".

Cause: WPF's `TextBoxBase` already insets the text view by `Padding`. The `InputBox`/composer/subject templates *also*
bound `Padding` to `PART_ContentHost`'s `Margin`, so text and caret were inset twice while the placeholder (a separate
`TextBlock`) was placed at the single-padding position:

| Box | `Padding` | Text caret before | Placeholder | After the fix |
|---|---|---|---|---|
| Sidebar search | 30 | 61 px | 31 px | 30 / 30 |
| Message search | 15 | 30 px | 31 px (looked right only because `Padding` had been halved to compensate) | 30 / 30 |
| Composer | 12 | 24 px | 14 px | 12 / 12 |
| Subject | 12 (+8 border, +4 margin) | 24 px | 14 px | 12 / 12 |
| New chat dialog | 10 | 20 px | 11 px | 10 / 10 |

Measured after the fix on captures: typed text and placeholder start at the same x (113) and share the vertical centre
(59.5), and the caret sits at the placeholder's left edge in the sidebar search, the message-search field and the
composer.

Before committing, re-check:

```powershell
git status --short                      # the files listed in section 1, nothing else; .shots/ must not exist
dotnet build TeamsFast.slnx -c Debug --no-restore -nodeReuse:false
dotnet format --verify-no-changes --no-restore
dotnet test TeamsFast.slnx -c Debug --no-build -nodeReuse:false
powershell -File tools/capture-window.ps1 -Exe src\TeamsFast.App\bin\Debug\net10.0-windows10.0.19041.0\TeamsFast.exe `
    -Out shot.png -WaitSeconds 6 -Arguments '--dev-preview' -FocusName 'Find a chat or person'
```

Suggested subject: `Fix: text boxes indented text and caret twice (search caret inside its placeholder)`.

## 3. Environment notes (this machine, this sandbox)

- **The DSH sandbox cannot write inside the repository's subdirectories.** `dotnet build`, `dotnet test`,
  `tools/publish.ps1` and reading `%LOCALAPPDATA%\TeamsFast\logs` all need a command run with full access, otherwise the
  build fails with `MSB4018 UnauthorizedAccessException` on `obj\...` caches or the shell reports `Permission denied`.
  This is a sandbox/integrity-label mismatch, not a repository defect — do not "fix" file permissions for it.
- **Stale MSBuild nodes** make `dotnet build` print `Build FAILED` with `0 Error(s)` and no message. Add
  `-nodeReuse:false`.
- **Lock files**: `dotnet build` without `-r win-x64` prunes the `net10.0/win-x64` sections from the committed
  `packages.lock.json` files. Prefer `--no-restore` for quick checks; `tools/publish.ps1` restores them.
- **Line endings**: the new (still uncommitted) `.gitattributes` pins `* text=auto eol=lf`. Before it existed the tree
  drifted to CRLF and one edit showed up as ~2.8k rewritten lines. Keep files LF; if `git status` lists files you never
  touched, that is this.
- **Single instance**: `capture-window.ps1` starts the exe; if an instance is already running the new process exits and
  the tool cannot find a window (`hwnd cannot be IntPtr.Zero`). Kill leftovers first:
  `Get-Process TeamsFast | Stop-Process -Force`.
- **Logs and benchmarks**: `%LOCALAPPDATA%\TeamsFast\logs\teamsfast-<yyyyMMdd>.log`, lines starting with `perf `.
  All `--dev-*` and `--bench-*` flags live inside `#if DEBUG` and are absent from Release.
- **GUI captures work in this environment** (desktop session, software rendering); `-FocusName` is how to capture state
  that only exists with keyboard focus (caret, hover-less focus visuals).

## 4. Already done — do not redo

- **Conversation switching leak check** (`MessageStreamViewModel`, PROGRESS "Conversation switching", BENCHMARKS
  "Switching conversations"): no leak; visiting 30 or 37 chats ends with 1 live stream and only the open conversation's
  rows alive. `PerfCounters`/`LiveObjects` in `Services/PerfCounters.cs`, counters in `ShellViewModel`, `ImageCache`
  "missing" set bounded.
- **Message cap** (300 rows, trimmed to 200 at the bottom) and its benchmark, plus Ctrl+1..9 folder jumps, last-chat
  restore and the rail dot — see HEAD's commit message and BENCHMARKS "Message cap".

## 5. Next steps, in order

1. Review and commit the caret fix (section 2). It is the only pending code change.
2. Republish (`tools/publish.ps1`) only if the fix changes before committing — `artifacts/` already contains HEAD + the fix.
3. Live-tenant validation of every row in GRAPH_API_MATRIX.md, and BENCHMARKS numbers on real data (the preview has no
   avatars — the image cache reports `entries=0` — and only short synthetic messages).
4. Optional: a soak mode for the switch benchmark (switch conversations on a timer for an hour) if a retention curve is
   wanted; re-run `--bench-chats`/`--bench-threads` after the message cap to refresh BENCHMARKS.
5. ROADMAP phase 6: code signing, MSIX with a stable AUMID, toast COM activator, auto-update.

## 6. Not verified anywhere yet

Interactive sign-in (WAM, CAE), every Graph call against live data, toasts with real incoming messages, multi-account
switching, Narrator reading the app, high-contrast themes, drag-and-drop and folder-header keyboard access with real
input, and the OneDrive app-folder path for folder sync. See PROGRESS "Not verified here" and SECURITY.md.
