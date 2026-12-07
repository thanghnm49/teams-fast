# TeamsFast for Android

Kotlin + Jetpack Compose. Modules mirror the desktop layering: `core` (pure Kotlin) <- `graph` (OkHttp + kotlinx.serialization),
`storage` (encrypted SQLite), `sync`, `auth` (MSAL Android) <- `app`.

```
.\gradlew.bat assembleDebug assembleRelease test lint --no-daemon
```

## Configuration (real tenant)

Tenant values never live in the repository. Put them in `local.properties` (gitignored) and rebuild:

```
teamsfast.clientId=<application (client) id>
teamsfast.tenantId=<directory (tenant) id or verified domain>
# optional: signature hash of your release keystore (defaults to the debug keystore)
# teamsfast.signatureHash=<base64 sha1>
```

Register the app in Microsoft Entra ID as a single-tenant public client with a "Mobile and desktop applications" redirect URI of the form
`msauth://com.teamsfast.app/<URL-encoded signature hash>` and the delegated permissions from `GRAPH_API_MATRIX.md`.
The hash depends on the signing key. Print the exact URI for the current key:

```
.\gradlew.bat :app:printMsalRedirectUri
```

Equivalent by hand: `keytool -exportcert -alias androiddebugkey -keystore ~/.android/debug.keystore | openssl sha1 -binary | openssl base64`
(password `android`). The same hash fills the `BrowserTabActivity` intent filter in the manifest (`${msalSignatureHash}` placeholder).

## Dev preview (debug builds only)

With no client id configured, the debug build starts in a synthetic preview: a fake Graph transport (OkHttp interceptor, 30 chats incl.
Vietnamese names), no MSAL, a "Synthetic data" banner. The preview code lives in `app/src/debug`; release builds contain only a stub.

```
adb shell am start -n com.teamsfast.app/.MainActivity --ez devPreview true    # force the preview (even with ids configured)
adb shell am start -n com.teamsfast.app/.MainActivity --ez devPreview false   # force the real flow / configuration screen
```

## Chat (M2)

Home opens a conversation (tap) or a new chat (plus button). Conversation: bubbles (mine/others, grouped sender header with initials avatar and presence
dot, time, edited/deleted), natively rendered sanitized HTML (formatting, lists, code blocks, quotes, mentions, tables, inline images), reaction pills
("Name count", "You"), long-press menu (react, reply, copy, edit/delete own, retry/discard failed), composer (multiline, reply chip, edit mode, @mention
picker), jump-to-latest with a new-messages count, bottom pinning (`BottomPinTracker`), older history when scrolling to the top (cache first, then Graph,
position kept by row keys), the desktop row cap (300 rows, trimmed to 200 at the bottom), debounced monotonic read marks (`ReadMarkPolicy`).

- Links open only after `UrlPolicy.tryGetSafeLink` (http, https, mailto) in Custom Tabs.
- Images: Coil with a custom fetcher. Graph hosted content goes through `GraphApi.downloadGraphContent` (the token-safe transport: the bearer token is
  attached to https://graph.microsoft.com only and never follows a redirect elsewhere); other https images are fetched anonymously (no credentials,
  12 MiB cap). `ImageSizeMemo` keeps the decoded size of images without markup size so rows keep their height.
- Polling runs only while the screen is visible (`repeatOnLifecycle(STARTED)`); there is no background work or push yet.
- Accessibility: every bubble has a spoken description (sender, time, text, reactions) and custom actions (reply, options, links, reactions).

Dev preview (debug builds): a stateful fake Graph (`FakeGraph`) serves messages for every chat; the first chat ("Dự án Alpha") has 180 messages with a code
block, an inline image without size, a mention, reactions (incl. a custom one), an edited and a deleted message, a reply quote and lists. Send, edit,
delete, react, mark read, user search, create chat and presence all work against it. Post a message from someone else into the first chat every N seconds:

```
adb -s emulator-5554 shell am start -n com.teamsfast.app/.MainActivity --ez devPreview true --ei devIncoming 20
```

Note: `org.gradle.parallel=false` in `gradle.properties` - with parallel execution on Windows the Android library tasks sometimes failed with
"Unable to delete directory" (files held open by a concurrent task).
