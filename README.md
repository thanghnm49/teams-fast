# TeamsFast

A lightweight, native Windows desktop client for Microsoft Teams **chats**. It is built with C#/.NET 10 LTS and WPF and talks directly to **Microsoft Graph v1.0** with Entra ID delegated authentication. It uses no web wrapper, no WebView2 and no embedded browser UI.

> Status: chats (1:1, group, meeting chats) and teams/channels (posts, threads) are implemented end to end. Calendar, files, search and a realtime relay are not built yet. See [ROADMAP.md](ROADMAP.md) and [PROGRESS.md](PROGRESS.md).

| Document | Contents |
|---|---|
| [ARCHITECTURE.md](ARCHITECTURE.md) | Projects, data flow, threading, key decisions |
| [GRAPH_API_MATRIX.md](GRAPH_API_MATRIX.md) | Every Graph call, permission, status and known Graph limitation |
| [SECURITY.md](SECURITY.md) | Token handling, local data, retention, sanitization, limitations |
| [BENCHMARKS.md](BENCHMARKS.md) | Measured startup, memory, CPU and scrolling numbers |
| [ROADMAP.md](ROADMAP.md) / [PROGRESS.md](PROGRESS.md) | Phases and current state |

## Features

- Sign-in with Entra ID (Authorization Code + PKCE in the system browser, or optionally the Windows WAM broker). MFA, Conditional Access and CAE claims challenges are honoured, never bypassed.
- Multiple accounts, account switching, sign-out, and "sign out and delete local data".
- Chat list: unread state, last-message preview, favorites and chat folders (local, collapsible, drag a chat onto a folder), search filter (Ctrl+K), presence dots, lazy avatars.
- Conversation:
  - Virtualized message list with incremental history paging.
  - Sanitized HTML rendered with native WPF text: bold, italic, code, quotes, lists, tables, links and @mentions.
  - Inline Graph-hosted images (authenticated). External images are off by default.
  - Reactions, edit, delete, reply (sent as a quote), @mentions, and optimistic send with retry.
- Teams and channels: team rail, channel list (General first, private/shared icons), channel posts with subjects and reply summaries, a thread pane for replying, editing, deleting and reacting, and a local "new activity" dot per channel.
- New 1:1 or group chat (user search), own presence selector, join meeting / open in Teams links.
- Encrypted offline cache (SQLite + AES-256-GCM, key protected by DPAPI). Cached chats show instantly on startup.
- Adaptive polling sync: faster while focused, slower in the background, with throttling-aware backoff.
- Native Windows toasts and a tray icon. Close-to-tray, single instance.
- Dark/light/system theme (own control styles, WCAG AA text contrast), chat bubbles with your own messages on the right, compact density, font scaling, per-monitor high DPI, Vietnamese IME, keyboard navigation and UI Automation names.

## Requirements

- Windows 10 1809+ or Windows 11, x64.
- To run the framework-dependent package: [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0). The self-contained package needs nothing.
- To build: .NET SDK 10.0.300 or later (pinned in `global.json`).

## 1. Register the app in Entra ID (one-time, tenant admin)

1. Go to **Entra admin center → App registrations → New registration**.
   - Name: `TeamsFast`.
   - Supported account types: **Accounts in this organizational directory only** (single tenant).
2. Go to **Authentication → Add a platform → Mobile and desktop applications**.
   - Add the redirect URI `http://localhost`.
   - Optional, for WAM/broker: also add `ms-appx-web://microsoft.aad.brokerplugin/<client-id>`.
   - Leave **Allow public client flows** set to *No*. It is not needed; no device-code or ROPC flow is used.
3. Go to **API permissions → Microsoft Graph → Delegated** and add:
   `User.Read`, `User.ReadBasic.All`, `Chat.ReadWrite`, `Presence.Read.All`, `Presence.ReadWrite`.
   Then choose **Grant admin consent** if your tenant requires it.

   For teams and channels, also add:
   - Required: `Team.ReadBasic.All`, `Channel.ReadBasic.All`, `ChannelMessage.Read.All` (**admin consent required**).
   - Optional: `ChannelMessage.Send` (post and reply), `ChannelMessage.ReadWrite` (edit/delete own channel messages), `ChannelMember.Read.All` (@mention picker).

   Add the same names to `GRAPH_SCOPES`, then sign out and sign in again so the new consent is picked up. Without the three required scopes, the rail shows a notice instead of teams.
4. Do **not** create a client secret or certificate. This is a public client, and the app refuses any secret.

The app requests only the scopes in `GRAPH_SCOPES` and never adds more at runtime. If a scope is missing, the related feature degrades. For example, presence is hidden on 403.

## 2. Configure

Copy `.env.example` to one of these locations (highest precedence first):

1. Real environment variables.
2. `%APPDATA%\TeamsFast\.env`
3. `.env` next to `TeamsFast.exe`
4. Config embedded in `TeamsFast.exe` at build time (lowest). `tools/publish.ps1` and `tools/make-setup.ps1` take `-ConfigFile <path>` (default: the local `.env` kept in the publish folder, else the repo-root `.env`), so the installer works without a `.env`. It holds only public-client IDs and is never committed.

```ini
AZURE_CLIENT_ID=<application (client) id>
AZURE_TENANT_ID=<tenant id or verified domain>
AZURE_REDIRECT_URI=http://localhost
GRAPH_SCOPES=User.Read User.ReadBasic.All Chat.ReadWrite Presence.Read.All Presence.ReadWrite
TEAMSFAST_USE_BROKER=false
TEAMSFAST_OFFLINE_CACHE=true
```

Validation rules:
- `common`, `organizations` and `consumers` are rejected as tenants.
- Only loopback `http://` redirect URIs are accepted.
- `/.default` scopes are rejected.

If the configuration is invalid, the app opens on a screen that explains the problem.

## 3. Build, test, run

```powershell
dotnet build TeamsFast.slnx -c Release
```

```powershell
dotnet test TeamsFast.slnx -c Release
```

```powershell
dotnet run --project src/TeamsFast.App -c Release
```

Formatting and analyzers (warnings are errors):

```powershell
dotnet format TeamsFast.slnx --verify-no-changes
```

### Development preview (Debug builds only)

`TeamsFast.exe --dev-preview` starts the UI against a **synthetic** in-process Graph stub, with 40 chats and 600 messages each. The window title and a banner both say that it is sample data and is not connected to Teams. Add `--bench-scroll` to run the scroll benchmark used in [BENCHMARKS.md](BENCHMARKS.md). This code is compiled out of Release builds.

## 4. Package for Windows

```powershell
powershell -File tools/publish.ps1
```

```powershell
powershell -File tools/publish.ps1 -SelfContained
```

The script writes `artifacts/TeamsFast-win-x64-<flavor>/` plus a `.zip`. Builds are ReadyToRun-compiled by default.

To install, unzip the package anywhere, for example `%LOCALAPPDATA%\Programs\TeamsFast`, put your `.env` next to the exe or in `%APPDATA%\TeamsFast`, and run `TeamsFast.exe`. No admin rights are needed. Toasts register an AppUserModelID under HKCU on first use.

### Installer (Setup.exe)

```powershell
powershell -File tools/make-setup.ps1                # publishes, then builds the installer
powershell -File tools/make-setup.ps1 -SkipPublish   # reuse the existing publish output
```

This needs [Inno Setup 6](https://jrsoftware.org/isinfo.php) and writes `artifacts/installer/TeamsFast-Setup-<version>.exe`. The installer is per-user (no admin rights, default folder `%LOCALAPPDATA%\Programs\TeamsFast`), x64 only, adds a Start Menu shortcut (desktop shortcut optional) and an uninstaller, and closes a running TeamsFast first. It never installs a `.env`, and uninstalling keeps `%LOCALAPPDATA%\TeamsFast` and `%APPDATA%\TeamsFast`. It checks for the [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0) and warns if it is missing. The installer is unsigned, so Windows SmartScreen shows an "unknown publisher" warning: choose **More info → Run anyway**.

To uninstall manually, choose **Settings → Sign out and delete local data** for each account, exit from the tray, then delete the folder, `%LOCALAPPDATA%\TeamsFast` and `%APPDATA%\TeamsFast`.

## Mobile apps (iOS / Android)

Native mobile clients live under `mobile/` and aim at desktop parity (see "Mobile (Milestones M)" in `ROADMAP.md`).

```
mobile/ios/        SwiftUI app (XcodeGen project.yml), NotificationService extension, Packages/TeamsFastKit (TFCore, TFGraph, TFStorage, TFSync)
mobile/android/    Kotlin / Jetpack Compose app (Gradle)
mobile/fixtures/   shared JSON test vectors, produced from the desktop code and checked by both mobile test suites
```

**Entra registration additions** (Authentication -> Add a platform; MSAL is added in milestone M1):

- iOS: platform *iOS / macOS*, bundle id `com.teamsfast.app`, which gives the redirect URI `msauth.com.teamsfast.app://auth`.
- Android: platform *Android*, package `com.teamsfast.app` and the signature hash of the signing key. The redirect URI is `msauth://com.teamsfast.app/<url-encoded base64 signature hash>`. Get the hash of the debug key with:

  ```
  keytool -exportcert -alias androiddebugkey -keystore %USERPROFILE%\.android\debug.keystore -storepass android | openssl sha1 -binary | openssl base64
  ```

  URL-encode the result (`+` -> `%2B`, `/` -> `%2F`, `=` -> `%3D`). Release builds need the hash of the release key.

**Client and tenant id**:

- iOS: copy `mobile/ios/Config/Secrets.example.xcconfig` to `Secrets.xcconfig` (gitignored) and set `TEAMSFAST_CLIENT_ID` and `TEAMSFAST_TENANT_ID`.
- Android: add `teamsfast.clientId=...` and `teamsfast.tenantId=...` to `mobile/android/local.properties` (gitignored).

**Build**:

- Android, locally: `cd mobile/android; ./gradlew.bat assembleDebug test`.
- iOS builds and tests only run in GitHub Actions (`.github/workflows/ios.yml`: XcodeGen, `swift test`, `xcodebuild` on a simulator, no signing); there is no Mac or Xcode on the development machine. This repository currently has no git remote: the owner must create a GitHub repository and push for the workflows to run.

## Keyboard

| Key | Action |
|---|---|
| Ctrl+K | Focus conversation search |
| Ctrl+B / Ctrl+, | Toggle sidebar / settings |
| Ctrl+N | New chat |
| Alt+↑ / Alt+↓ | Previous / next chat |
| Enter / Shift+Enter | Send / newline (IME composition is respected) |
| ↑ in empty composer | Edit your last message |
| Esc | Cancel reply/edit, close popups |
| @ | Mention a chat member |

## Repository layout

```
src/TeamsFast.Core      models, config, HTML sanitizer, outgoing message builder (no Windows deps)
src/TeamsFast.Graph     typed Graph v1.0 client: auth/retry handlers, DTOs (source-generated JSON), mapper
src/TeamsFast.Auth      MSAL public client, DPAPI token cache, optional WAM broker
src/TeamsFast.Storage   SQLite cache with AES-GCM payload encryption
src/TeamsFast.Sync      local-first sync engine, presence tracker
src/TeamsFast.Platform  DPAPI key store, Windows toasts, tray icon
src/TeamsFast.App       WPF app (MVVM with CommunityToolkit.Mvvm)
tests/TeamsFast.Tests   unit/integration tests (no network)
tools/                  publish, icon generation, window capture/measurement
```
