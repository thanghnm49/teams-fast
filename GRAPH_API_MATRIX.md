# Microsoft Graph API matrix

All calls go to `https://graph.microsoft.com/v1.0` with **delegated** permissions. No beta endpoints and no application permissions are used.

The Status column uses three values:
- ✅ means implemented and covered by unit tests against a stub transport.
- ⚠️ means implemented with a documented limitation.
- ❌ means not supported or not implemented.

Verification against a live tenant has to be done by the deploying admin (see PROGRESS.md).

## Mobile

The iOS and Android apps use the same endpoints, delegated scopes, paging rules and throttling behaviour that are listed in this file; they add no endpoint and no scope. Milestone M1 calls only `GET /me` and `GET /me/chats` (the same `$expand`, `$orderby` and `$top` as the desktop). Milestone M2 (chats) adds no endpoint to the table below; iOS uses the desktop's chat calls as documented here: list/get/send/edit chat messages, `softDelete`, `setReaction`/`unsetReaction`, `markChatReadForUser`, `POST /chats`, `GET /chats/{id}`, `GET /users/{id}`, `GET /users?$search` (with `ConsistencyLevel: eventual`), `POST /communications/getPresencesByUserId` and hosted-content `$value` downloads for inline images (token only on graph.microsoft.com hops). Later mobile milestones add rows here as they use them. The mobile clients send the bearer token to `graph.microsoft.com` only, validate every `@odata.nextLink`, and follow content redirects by hand over https (see "Throttling and reliability").

## Implemented

| Feature | Method & endpoint | Delegated permission | Status | Notes |
|---|---|---|---|---|
| Profile | `GET /me?$select=id,displayName,mail,userPrincipalName,jobTitle` | User.Read | ✅ | Cached locally for instant startup |
| Reaction author names | `GET /users/{id}?$select=id,displayName` (only for reaction authors no member list or message names; once per id per session, misses remembered) | User.ReadBasic.All (already requested for avatars) | ⏳ not run on a live tenant | 403/404 leaves "Unknown user"; no new scope |
| Avatars | `GET /users/{id}/photos/{size}/$value` | User.ReadBasic.All | ✅ | 404/403 → initials. LRU cached in memory only |
| People search (new chat, sidebar filter) | `GET /users?$search="displayName:x" OR "mail:x"` + `ConsistencyLevel: eventual` | User.ReadBasic.All | ✅ | Sidebar: from 2 characters, 300 ms debounce, stale queries cancelled; yourself and people with a listed 1:1 chat are excluded; selecting a person opens the existing 1:1 chat or creates one (`POST /chats`). Enabled accounts only |
| List chats | `GET /me/chats?$expand=members,lastMessagePreview&$orderby=lastMessagePreview/createdDateTime desc&$top=50` | Chat.ReadWrite (Chat.ReadBasic suffices for read) | ✅ | `$expand=members` returns at most 25 members per chat |
| Chat detail / members | `GET /chats/{id}`, `GET /chats/{id}/members` | Chat.ReadWrite | ✅ | Members for @mention lists in large groups |
| Unread state | `chat.viewpoint.lastMessageReadDateTime` vs `lastMessagePreview.createdDateTime` | Chat.ReadWrite | ✅ | Graph has no per-chat unread count; the UI shows unread/not unread |
| Mark read | `POST /chats/{id}/markChatReadForUser` | Chat.ReadWrite | ✅ | Sent when a chat is opened while the window is focused |
| Hide / unhide chat | `POST /chats/{id}/hideForUser`, `POST /chats/{id}/unhideForUser` (body `{ user: { id, tenantId } }`) | Chat.ReadWrite | ✅ | Server-side, per user, applies on all devices. Teams unhides a chat by itself when a new message arrives. Hidden chats read from `viewpoint.isHidden`; "Show hidden chats" lists them in a HIDDEN section |
| Latest messages | `GET /chats/{id}/messages?$top=50&$orderby=createdDateTime desc` | Chat.ReadWrite | ✅ | `$top` ≤ 50 |
| History paging | `…/messages?$filter=createdDateTime lt {t}&$orderby=createdDateTime desc` | Chat.ReadWrite | ✅ | Graph supports only `lt` on createdDateTime, and the filter property must match `$orderby` |
| Incremental changes | `…/messages?$filter=lastModifiedDateTime gt {t}&$orderby=lastModifiedDateTime desc` | Chat.ReadWrite | ✅ | Catches new, edited, deleted and reacted messages. Uses a 2 s overlap window |
| Send message | `POST /chats/{id}/messages` | Chat.ReadWrite (ChatMessage.Send also works) | ✅ | HTML body built locally from plain text with encoding |
| @mentions | body `<at id="n">Name</at>` + `mentions[]` (`aadUser`) | Chat.ReadWrite | ✅ | |
| Reply | Sent as `<blockquote>` with sender/time, then the reply | Chat.ReadWrite | ⚠️ | No documented v1.0 contract for quoted replies in **chats** (`messageReference` attachments are documented for channels). Incoming Teams quote attachments *are* rendered |
| Edit | `PATCH /chats/{id}/messages/{mid}` | Chat.ReadWrite | ✅ | Own messages only (server-enforced) |
| Delete | `POST /users/{me}/chats/{id}/messages/{mid}/softDelete` | Chat.ReadWrite | ✅ | Own messages only |
| Reactions | `POST …/messages/{mid}/setReaction` / `unsetReaction` (`reactionType` = unicode emoji) | Chat.ReadWrite | ✅ | Legacy names (`like`, `heart`…) are normalized to emoji for display; emoji are compared without U+FE0F. Graph returns reaction authors without `displayName` (the app fills names from chat members and loaded messages, then `GET /users/{id}?$select=id,displayName`); custom reactions (`reactionType` custom, `displayName`, `reactionContentUrl`) are shown by name and cannot be toggled. The request is sent after the local change and rolled back on failure |
| Create chat | `POST /chats` (`oneOnOne`/`group`, `aadUserConversationMember` + `user@odata.bind`) | Chat.Create or Chat.ReadWrite | ✅ | Graph returns the existing 1:1 chat if there is one |
| Inline images | `GET …/hostedContents/{id}/$value` (absolute URL from the message body) | Chat.ReadWrite | ✅ | Token is attached only for the graph.microsoft.com host. Size-limited |
| Send inline images | `POST …/messages` with `hostedContents[{ "@microsoft.graph.temporaryId": "n", contentBytes, contentType }]` and `<img src="../hostedContents/n/$value">` in the body (chats, channel posts, replies) | Chat.ReadWrite / ChannelMessage.Send | ✅ | Pasted or dropped images; ≤ 4 MB each, ≤ 4 per message; PNG/JPEG/GIF/BMP accepted only after the signature check and a full decode (BMP re-encoded to PNG) |
| Send file (chat) | `PUT /me/drive/root:/Microsoft Teams Chat Files/{name}:/content?@microsoft.graph.conflictBehavior=rename` (≤ 4 MB), else `POST …:/createUploadSession` + chunked `PUT {uploadUrl}` (10 × 320 KiB, `Content-Range`), then `POST /drives/{d}/items/{id}/invite` and a `reference` attachment | Files.ReadWrite | ✅ | File names sanitized; ≤ 250 MB; paths, devices, reparse points and empty files rejected. A failed chunk is retried up to 4 times after `GET {uploadUrl}` reports `nextExpectedRanges`; a failed session is deleted. The upload URL is pre-authenticated and never gets the bearer token. Invite: chat members by object id, `roles: ["read"]`, `requireSignIn: true`, `sendInvitation: false`. Attachment id = GUID from the drive item's `eTag`, body `<attachment id="…"></attachment>` |
| Send file (channel) | `GET /teams/{t}/channels/{c}/filesFolder`, then the same upload into `drives/{driveId}/items/{folderId}:/{name}:` | **Files.ReadWrite.All (optional, admin consent)** + ChannelMessage.Send | ✅ | The attach button is hidden when Files.ReadWrite.All is not in GRAPH_SCOPES (no warning). No invite: channel members already have access to the channel folder |
| Resolve a file link for preview | `GET /shares/u!{base64url(webUrl)}/driveItem?$select=id,name,size,file,parentReference,webUrl` | Files.ReadWrite covers files shared with the user (Files.Read.All / Sites.Read.All may be needed for other SharePoint files) | ⚠️ not tested on a live tenant | https links only (no credentials in the URL). 401/403/404 show "open in browser" |
| Preview content / thumbnail | `GET /drives/{d}/items/{i}/content` (`?format=pdf` for Office), `…/thumbnails/0/medium/content` | same | ⚠️ not tested on a live tenant | Answers 302 to a pre-authenticated storage URL, followed by hand (https only, ≤ 3 hops); the auth handler never sends the token to that host. Caps: image 20 MB, PDF / Office 30 MB, text 1 MB. Bytes stay in a 64 MB memory cache, never on disk |
| File attachments (incoming) | `attachments[contentType=reference]` | — | ⚠️ | Shown as file chips that open the SharePoint/OneDrive URL in the browser. No in-app download |
| Presence (others) | `POST /communications/getPresencesByUserId` (≤ 650 ids) | Presence.Read.All | ✅ | Polled every 60 s while focused. Turned off for the session on 403 |
| Own presence session | `POST /users/{me}/presence/setPresence`, `…/clearPresence` (sessionId = app client id, `PT1H`, renewed every 30 min) | Presence.ReadWrite | ⏳ not run on a live tenant | Preferred status only shows while a presence session exists; 403 stops renewal and shows a message |
| Own presence | `GET /me/presence`, `POST /users/{me}/presence/setUserPreferredPresence`, `…/clearUserPreferredPresence` | Presence.ReadWrite | ✅ | Available, Busy, DND, BRB, Away, Appear offline, Reset |
| Join meeting | `chat.onlineMeetingInfo.joinWebUrl` | — | ✅ | Opens the URL with the shell (Teams client or browser) |
| Open in Teams | `chat.webUrl` | — | ✅ | |
| Calendar agenda (Ctrl+Shift+C) | `GET /me/calendarView?startDateTime&endDateTime&$select=id,subject,start,end,isAllDay,isCancelled,isOnlineMeeting,showAs,webLink,location,organizer,onlineMeeting&$orderby=start/dateTime&$top=50` + `Prefer: outlook.timezone="<Windows zone>"` | Calendars.Read | ✅ | Today plus the next 7 days, grouped by day; all-day and multi-day events handled; `nextLink` followed (validated, ≤ 10 pages) with the Prefer header on every page. Polled every 5 min while signed in. Join and "Open in Outlook" links go through the URL policy. One toast per event occurrence about 5 minutes before start, following the notification settings (subject hidden when previews are off). A 403 shows an info notice in the panel and stops polling (no warning) |
| Message search (Ctrl+Shift+F) | `POST /search/query` with `requests[{ entityTypes: ["chatMessage"], query: { queryString }, from, size: 25 }]` | Chat.Read (covered by Chat.ReadWrite) for chats; ChannelMessage.Read.All for channel messages | ⚠️ | Searches all of the user's chats and channels; paged with `from`/`size` and `moreResultsAvailable`. **The search index lags new messages by a few minutes**, and there is **no `$filter` by chat or channel** (KQL in `queryString` only). Hit `summary` marks matches with `<c0>…</c0>` (`<ddd/>` = truncation); it is parsed with the bounded HTML parser into plain text runs and matches are highlighted, never rendered as HTML. Hits give `from.emailAddress` (no user id), `chatId`, `channelIdentity { teamId, channelId }`; a channel reply's root id comes from `replyToId` or the `webLink` `parentMessageId`. Opening a channel hit opens the channel and that thread, but only if the root post is among the loaded/cached posts; opening a chat hit needs the chat in the loaded chat list (hidden chats are shown automatically). The limitation is also shown as an info line in the search panel |

### Teams and channels

The rail lists teams only when `GRAPH_SCOPES` contains all three read scopes (Team.ReadBasic.All, Channel.ReadBasic.All, ChannelMessage.Read.All). Otherwise it shows a notice that names the missing scopes. The app never requests them by itself. ChannelMessage.Read.All requires admin consent.

| Feature | Method & endpoint | Delegated permission | Status | Notes |
|---|---|---|---|---|
| Joined teams | `GET /me/joinedTeams` | Team.ReadBasic.All | ✅ | No OData parameters are supported. `nextLink` is followed. Archived teams are listed last |
| Channels | `GET /teams/{id}/channels?$select=id,displayName,description,membershipType,webUrl` | Channel.ReadBasic.All | ✅ | Private/shared channels appear only if the user is a member. General is listed first |
| Channel posts | `GET /teams/{t}/channels/{c}/messages?$top=50&$expand=replies` | ChannelMessage.Read.All | ⚠️ | Root posts only, `$top` ≤ 50. **No `$filter`/`$orderby`/delta**: Graph sorts by last activity of the whole reply chain. The open channel's first page (15 posts after the initial 50) is polled every 10 s while focused, 60 s in the background. Changes are detected by comparing content signatures |
| Older posts | `@odata.nextLink` of the posts list | ChannelMessage.Read.All | ✅ | The next link is stored encrypted per channel |
| Thread replies | `$expand=replies` on the list, then `GET …/messages/{id}/replies?$top=50` | ChannelMessage.Read.All | ⚠️ | The expand returns only the most recent replies, with `replies@odata.nextLink` if there are more. Opening a thread loads the full reply set |
| New post | `POST /teams/{t}/channels/{c}/messages` | ChannelMessage.Send | ✅ | Optional `subject` field above the composer for new posts (not editable afterwards) |
| Reply in thread | `POST …/messages/{id}/replies` | ChannelMessage.Send | ✅ | Real channel replies (not quotes) |
| Edit / delete | `PATCH` and `POST …/softDelete` on `…/messages/{id}` or `…/messages/{root}/replies/{id}` | ChannelMessage.ReadWrite | ✅ | Optional scope. Without it the server returns 403, shown on the message |
| Reactions | `POST …/setReaction` / `unsetReaction` (also on replies) | ChannelMessage.Send | ✅ | |
| @mentions | body `<at>` + `mentions[]` (`aadUser`) | ChannelMember.Read.All for the member list | ⚠️ | Optional scope; when it is not in GRAPH_SCOPES the member list is never requested (no 403 in the log) and the mention picker is empty. Team and channel @mentions (`conversation`/`tag`) are not supported |
| Channel activity dot | Local "last viewed" time per channel vs. `GET …/messages?$top=1&$expand=replies` every 2 min for the open team | ChannelMessage.Read.All | ⚠️ | Graph v1.0 has **no channel read state**. The dot is a local estimate and does not sync with other Teams clients |
| Toasts for channels | Mentions of me, or replies to my posts, in the open channel or team sweep | — | ⚠️ | Only channels that are polled are seen (the open channel and the open team's sweep) |

### Chat folder sync (opt-in)

| Feature | Endpoint | Permission | Status | Notes |
|---|---|---|---|---|
| Read the shared folder layout | `GET /me/drive/special/approot:/folders.json?$select=id,eTag,size,@microsoft.graph.downloadUrl`, then `GET {downloadUrl}` | Files.ReadWrite (or Files.ReadWrite.AppFolder) | ✅ stub-tested | 404 = no PC has uploaded yet. The download URL is pre-authenticated and never gets the token. ≤ 1 MB |
| Write the shared folder layout | `PUT /me/drive/special/approot:/folders.json:/content` with `If-Match: {eTag}`, or `?@microsoft.graph.conflictBehavior=fail` for the first upload | Files.ReadWrite (or Files.ReadWrite.AppFolder) | ✅ stub-tested | 412/409 = another PC wrote first: download, merge, retry (at most 4 rounds). Pulled at start and every 3 min; local edits are uploaded 3 s after the last one. Only while *Sync folders through OneDrive* is on. Not yet verified on a live tenant (approot is provisioned on first access) |

## Not supported by Graph v1.0, or not implemented

| Capability | Status | Reason / plan |
|---|---|---|
| Push/realtime for chats without a server | ❌ | Change notifications need a public HTTPS webhook (and a certificate for resource data). Polling is used. An optional relay is on the roadmap |
| `delta` for chat messages of a single chat | ❌ | `GET /chats/{id}/messages/delta` is not in v1.0. Only `/chats/getAllMessages` exists, and it is a metered/protected API |
| Typing indicators, read receipts per user | ❌ | Not exposed by Graph |
| Adaptive Cards / message extensions | ⚠️ | Shown as a "card — open in Teams" placeholder. Rendering cards natively is out of scope |
| Calls / meetings media | ❌ | Requires the Real-time Media platform (application permissions, server). Out of scope |
| Channel change notifications / delta | ❌ | Channel messages have no delegated delta in v1.0. Change notifications need a webhook (phase 5b). Only the open channel is polled |
| Channel read/unread state | ❌ | Not exposed by Graph v1.0. Approximated locally (see above) |
| Creating teams/channels, managing members, tags | ❌ | Out of scope; would need additional write scopes |
| Downloading files into the app, calendar editing/RSVP | ❌ | By design: incoming files open in the browser; the agenda is read-only (`Calendars.Read`) |
| Pin/mute/hide chats server-side | ❌ | Graph v1.0 has `hideForUser`/`unhideForUser`, but they are not wired yet. Favorites are local-only |
| Colour emoji | ⚠️ | WPF renders emoji in monochrome (DirectWrite colour fonts are not supported by WPF). Unicode is preserved exactly when sending |

## Throttling and reliability

- Teams Graph limits are per app per user (roughly 4 rps for chat messages per chat/user). The default intervals generate well under 1 request per second per user.
- `Retry-After` is always honoured. Otherwise the delay is exponential backoff (1 s base, 60 s cap) with equal jitter, up to 5 attempts in total.
- `nextLink` hosts are validated as graph.microsoft.com before following, and the bearer token is attached only to that host.
