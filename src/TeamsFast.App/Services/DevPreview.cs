#if DEBUG
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using TeamsFast.Core.Abstractions;

namespace TeamsFast.App.Services;

/// <summary>
/// DEVELOPMENT PREVIEW ONLY (compiled into Debug builds only, started with <c>--dev-preview</c>).
/// Serves synthetic Graph-shaped JSON so the UI can be inspected and profiled without a tenant.
/// The window title and a banner always label this mode as sample data; it is never real Teams data.
/// </summary>
internal static class DevPreview
{
    public const string Flag = "--dev-preview";

    /// <summary>With <see cref="Flag"/>: open the first team, its General channel and the first thread (for UI captures).</summary>
    public const string TeamFlag = "--dev-team";
    public const string MyId = "00000000-0000-0000-0000-0000000000aa";

    /// <summary>With <see cref="Flag"/>: <c>--dev-search=&lt;query&gt;</c> opens message search with that query (for UI captures).</summary>
    public const string SearchFlag = "--dev-search";

    /// <summary>With <see cref="SearchFlag"/>: <c>--dev-search-open=channel|chat</c> also opens the first channel reply or chat hit.</summary>
    public const string SearchOpenFlag = "--dev-search-open";

    /// <summary>With <see cref="Flag"/>: <c>--dev-people=&lt;filter&gt;</c> types that filter into the sidebar (chats + people in the directory).</summary>
    public const string PeopleFlag = "--dev-people";

    /// <summary>With <see cref="Flag"/>: open the calendar agenda (for UI captures).</summary>
    public const string CalendarFlag = "--dev-calendar";

    /// <summary>With <see cref="Flag"/>: put a generated image and a sample file into the composer (<c>--dev-attach-send</c> also sends them).</summary>
    public const string AttachFlag = "--dev-attach";

    /// <summary>With <see cref="Flag"/>: <c>--dev-theme=light|dark</c> forces the theme for this run without saving it (for UI captures).</summary>
    public const string ThemeFlag = "--dev-theme";

    /// <summary>With <see cref="Flag"/>: <c>--dev-screen=signin|config</c> shows a signed-out screen instead of the preview session.</summary>
    public const string ScreenFlag = "--dev-screen";

    /// <summary>With <see cref="Flag"/>: open the Settings page (for UI captures).</summary>
    public const string SettingsFlag = "--dev-settings";

    /// <summary>With <see cref="Flag"/>: turn on folder sync for this run (not saved) against a fake OneDrive app folder.</summary>
    public const string FolderSyncFlag = "--dev-folder-sync";

    /// <summary>With <see cref="Flag"/>: <c>--dev-tab=Projects</c> opens that folder tab (or <c>all</c>).</summary>
    public const string TabFlag = "--dev-tab";

    /// <summary>With <see cref="Flag"/>: <c>--dev-popup=presence|density|newchat|tooltip|newfolder|deletefolder|foldermenu|movemenu|rules</c> opens that popup or dialog (for UI captures).</summary>
    public const string PopupFlag = "--dev-popup";

    /// <summary>
    /// With <see cref="Flag"/>: <c>--dev-incoming[=seconds]</c> (default 5) makes "another user" post to the first chat every N seconds:
    /// messages with an inline image without a size or a code block, reactions from people without a display name, a reaction added to an older
    /// message, and a custom reaction. Used to check scrolling to the newest message, reaction names and unread state without a tenant.
    /// </summary>
    public const string IncomingFlag = "--dev-incoming";

    /// <summary>
    /// With <see cref="Flag"/>: <c>--dev-heavy</c> makes every third message a heavier body (wide code block, inline image with and without a size, table), so the
    /// scroll benchmarks exercise code blocks and image placeholders. Not part of the default preview, so earlier benchmark numbers stay comparable.
    /// </summary>
    public const string HeavyFlag = "--dev-heavy";

    public static bool Heavy { get; set; }

    /// <summary>Seconds between simulated incoming messages; 0 = off. Set once at startup from <see cref="IncomingFlag"/>.</summary>
    public static int IncomingIntervalSeconds { get; set; }

    /// <summary>Parses <c>--dev-incoming</c> / <c>--dev-incoming=N</c> from the command line (0 when absent).</summary>
    public static int ParseIncoming(IEnumerable<string> args)
    {
        foreach (var arg in args)
        {
            if (string.Equals(arg, IncomingFlag, StringComparison.OrdinalIgnoreCase))
            {
                return 5;
            }

            if (arg.StartsWith(IncomingFlag + "=", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(arg[(IncomingFlag.Length + 1)..], CultureInfo.InvariantCulture, out var seconds))
            {
                return Math.Clamp(seconds, 1, 600);
            }
        }

        return 0;
    }

    private static byte[]? _incomingPng;

    /// <summary>The image behind the simulated inline images (480x300 PNG, so a 160 px placeholder grows when it loads).</summary>
    private static byte[] IncomingPng()
    {
        if (_incomingPng is { } cached)
        {
            return cached;
        }

        return _incomingPng = System.Windows.Application.Current.Dispatcher.Invoke(() =>
        {
            var visual = new System.Windows.Media.DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                var brush = new System.Windows.Media.LinearGradientBrush(System.Windows.Media.Color.FromRgb(0xC7, 0x5B, 0x5F), System.Windows.Media.Color.FromRgb(0x5B, 0x8F, 0xC7), 45);
                dc.DrawRectangle(brush, null, new System.Windows.Rect(0, 0, 480, 300));
                var text = new System.Windows.Media.FormattedText("incoming image", CultureInfo.InvariantCulture, System.Windows.FlowDirection.LeftToRight,
                    new System.Windows.Media.Typeface("Segoe UI"), 32, System.Windows.Media.Brushes.White, 1.0);
                dc.DrawText(text, new System.Windows.Point(30, 130));
            }

            var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(480, 300, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            bmp.Render(visual);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            return ms.ToArray();
        });
    }

    /// <summary>A generated image (gradient with a label) for attachment captures.</summary>
    public static System.Windows.Media.Imaging.BitmapSource SampleImage()
    {
        var visual = new System.Windows.Media.DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var brush = new System.Windows.Media.LinearGradientBrush(System.Windows.Media.Color.FromRgb(0x5B, 0x5F, 0xC7), System.Windows.Media.Color.FromRgb(0x1F, 0xA3, 0x8A), 30);
            dc.DrawRectangle(brush, null, new System.Windows.Rect(0, 0, 640, 360));
            var text = new System.Windows.Media.FormattedText("Screenshot 2026-11-27", CultureInfo.InvariantCulture, System.Windows.FlowDirection.LeftToRight,
                new System.Windows.Media.Typeface("Segoe UI"), 40, System.Windows.Media.Brushes.White, 1.0);
            dc.DrawText(text, new System.Windows.Point(40, 150));
        }

        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(640, 360, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        bmp.Render(visual);
        bmp.Freeze();
        return bmp;
    }

    /// <summary>A small sample file under %TEMP% (dev preview only) to show a file chip.</summary>
    public static string SampleFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "TeamsFast.DevPreview");
        System.IO.Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "Báo cáo quý 4.pdf");
        File.WriteAllBytes(path, Encoding.ASCII.GetBytes("%PDF-1.4\n% synthetic preview file\n" + new string('x', 6 * 1024 * 1024)));
        return path;
    }

    /// <summary>Synthetic directory: a few chat peers (user-N, as in the chat list), people without a chat, and the preview user.</summary>
    private static readonly (string Id, string Name, string? Title, string Mail)[] DirectoryUsers =
    [
        ("user-0", "Nguyễn Thị Lan", "Product Manager", "lan.nguyen@example.invalid"),
        ("user-3", "Priya Raman", "Staff Engineer", "priya.raman@example.invalid"),
        ("dir-1", "Lan Anh Trịnh", "UX Researcher", "lananh.trinh@example.invalid"),
        ("dir-2", "Alan Lambert", "Finance", "alan.lambert@example.invalid"),
        ("dir-3", "Đặng Hoàng Lâm", null, "lam.dang@example.invalid"),
        ("dir-4", "Svetlana Ivanova", "Sales Director", "svetlana.ivanova@example.invalid"),
        ("dir-5", "Marco Rossi", "Support", "marco.rossi@example.invalid"),
        ("dir-6", "Hana Kobayashi", "Designer", "hana.kobayashi@example.invalid"),
        (MyId, "Preview User", null, "preview@example.invalid"),
    ];

    private static readonly string[] Names =
    [
        "Nguyễn Thị Lan", "Trần Minh Đức", "Alex Morgan", "Priya Raman", "Lê Hoàng Phúc", "Sofia García",
        "Kenji Watanabe", "Phạm Thu Hà", "Jonas Berg", "Amara Okafor", "Võ Quốc Bảo", "Emily Chen",
    ];

    private static readonly string[] Snippets =
    [
        "<p>Chào cả nhà 👋 hôm nay mình review PR lúc 3h nhé</p>",
        "<p>Can you check the <b>deployment</b> logs? Something looks off in <code>eu-west</code>.</p>",
        "<p>Sure — here is the plan:</p><ul><li>Rollback canary</li><li>Rerun migrations</li><li>Notify on-call</li></ul>",
        "<blockquote><p>We should ship on Friday</p></blockquote><p>Đồng ý, nhưng cần test thêm phần đồng bộ.</p>",
        "<pre>dotnet test --filter Category=Sync\n  Passed: 66</pre>",
        "<p>Docs: <a href=\"https://learn.microsoft.com/graph/api/chat-list-messages\">List chat messages</a></p>",
        "<p>Thanks! Mình sẽ cập nhật tài liệu tiếng Việt có dấu đầy đủ.</p>",
        "<p>Lunch? 🍜</p>",
        "<p><i>Edited</i> estimate: <s>2 days</s> <b>1 day</b></p>",
    ];

    public static AccountInfoPreview Account => new();

    public sealed class AccountInfoPreview
    {
        public Core.Models.AccountInfo Info { get; } = new("dev-preview.local", "dev-preview", MyId, "preview@example.invalid", "Preview User");
    }

    public sealed class Tokens : IAccessTokenProvider
    {
        public Task<string> GetAccessTokenAsync(string? claims, bool forceRefresh, CancellationToken cancellationToken) =>
            Task.FromResult("dev-preview-token");
    }

    /// <summary>Synthetic Graph transport. Generates deterministic chats and up to 600 messages per chat.</summary>
    public sealed class Handler : HttpMessageHandler
    {
        private const int MessagesPerChat = 600;
        private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
        private static string MyPresence = "Available";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(60, cancellationToken); // simulate network latency
            var path = request.RequestUri!.AbsolutePath;
            var query = Uri.UnescapeDataString(request.RequestUri.Query);
            if (path.EndsWith("/me", StringComparison.Ordinal))
            {
                return Json($$$$"""{"id":"{{{{MyId}}}}","displayName":"Preview User","mail":"preview@example.invalid"}""");
            }

            if (path.EndsWith("/me/chats", StringComparison.Ordinal))
            {
                return Json(Chats());
            }

            if (path.Contains("/photos/", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (path.EndsWith("/setUserPreferredPresence", StringComparison.Ordinal))
            {
                var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement;
                MyPresence = body.GetProperty("availability").GetString() ?? "Available";
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            if (path.EndsWith("/clearUserPreferredPresence", StringComparison.Ordinal))
            {
                MyPresence = "Available";
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            if (path.EndsWith("/setPresence", StringComparison.Ordinal) || path.EndsWith("/clearPresence", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            if (path.EndsWith("/me/presence", StringComparison.Ordinal))
            {
                return Json($$$"""{"id":"me","availability":"{{{MyPresence}}}","activity":"{{{MyPresence}}}"}""");
            }

            if (path.EndsWith("/getPresencesByUserId", StringComparison.Ordinal))
            {
                var ids = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement.GetProperty("ids").EnumerateArray().Select(e => e.GetString()).ToList();
                string[] states = ["Available", "Busy", "Away", "DoNotDisturb", "Offline"];
                var items = ids.Select((id, i) => id == MyId ? $$$$"""{"id":"{{{{id}}}}","availability":"{{{{MyPresence}}}}","activity":"{{{{MyPresence}}}}"}""" : $$$$"""{"id":"{{{{id}}}}","availability":"{{{{states[i % states.Length]}}}}","activity":"{{{{states[i % states.Length]}}}}"}""");
                return Json("{\"value\":[" + string.Join(',', items) + "]}");
            }

            if (path.EndsWith("/search/query", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
            {
                var req = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement.GetProperty("requests")[0];
                return Json(Search(
                    req.GetProperty("query").GetProperty("queryString").GetString() ?? string.Empty,
                    req.GetProperty("from").GetInt32(),
                    req.GetProperty("size").GetInt32()));
            }

            if (await AppFolderResponseAsync(request, cancellationToken) is { } appFolderResponse)
            {
                return appFolderResponse;
            }

            if (FileResponse(request, path) is { } fileResponse)
            {
                return fileResponse;
            }

            if (path.EndsWith("/me/calendarView", StringComparison.Ordinal))
            {
                var prefer = request.Headers.TryGetValues("Prefer", out var p) ? p.First() : string.Empty;
                var zoneName = prefer.Contains('"', StringComparison.Ordinal) ? prefer.Split('"')[1] : "UTC";
                return Json(CalendarView(zoneName));
            }

            if (path.EndsWith("/users", StringComparison.Ordinal) && query.Contains("$search=", StringComparison.Ordinal))
            {
                return Json(SearchUsers(query));
            }

            if (path.Contains("/hostedContents/", StringComparison.Ordinal))
            {
                var png = new ByteArrayContent(IncomingPng());
                png.Headers.ContentType = new("image/png");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = png };
            }

            if (request.Method == HttpMethod.Get && path.Split('/', StringSplitOptions.RemoveEmptyEntries) is [.., "users", { } lookupId])
            {
                // GET /users/{id}?$select=displayName: user-N takes the Nth name, except user-2 and non-"user-" ids, which are "not found".
                return lookupId == "user-2" || !lookupId.StartsWith("user-", StringComparison.Ordinal) || !int.TryParse(lookupId[5..], CultureInfo.InvariantCulture, out var nameIndex)
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : Json($$$$"""{"id":"{{{{lookupId}}}}","displayName":"{{{{Names[nameIndex % Names.Length]}}}}"}""");
            }

            if (path.EndsWith("/chats", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
            {
                return Json(CreateChat(await request.Content!.ReadAsStringAsync(cancellationToken)), HttpStatusCode.Created);
            }

            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (path.EndsWith("/me/joinedTeams", StringComparison.Ordinal))
            {
                return Json("{\"value\":[" + string.Join(',', Teams.Select((t, i) =>
                    $$$$"""{"id":"team-{{{{i}}}}","displayName":"{{{{t}}}}","description":"Synthetic preview team","isArchived":false}""")) + "]}");
            }

            var teamIdx = Array.IndexOf(segments, "teams");
            if (teamIdx >= 0 && segments.Length > teamIdx + 2 && segments[teamIdx + 2] == "channels")
            {
                return await ChannelResponseAsync(request, segments[(teamIdx + 1)..], query, cancellationToken);
            }

            var chatIdx = Array.IndexOf(segments, "chats");
            if (chatIdx >= 0 && segments.Length > chatIdx + 2 && segments[chatIdx + 2] == "messages")
            {
                var chatId = Uri.UnescapeDataString(segments[chatIdx + 1]);
                if (request.Method == HttpMethod.Post && segments.Length == chatIdx + 3)
                {
                    var sent = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement;
                    var body = sent.GetProperty("body").GetProperty("content").GetString();
                    var attachments = sent.TryGetProperty("attachments", out var a) ? a.GetRawText() : "[]";
                    return Json(Message(chatId, "srv-" + Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, MyId, "Preview User", body ?? string.Empty, 0, attachments), HttpStatusCode.Created);
                }

                if (request.Method != HttpMethod.Get)
                {
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                }

                if (query.Contains("lastModifiedDateTime gt", StringComparison.Ordinal))
                {
                    // Like Graph: everything modified after the cursor, which includes the newest message of the previous poll (the overlap).
                    var gt = query.IndexOf("lastModifiedDateTime gt ", StringComparison.Ordinal) + 24;
                    var since = DateTimeOffset.Parse(query[gt..].Split('&', ' ')[0], CultureInfo.InvariantCulture);
                    var changed = Enumerable.Range(0, 6)
                        .Select(i => (Created: Now.AddMinutes(-7 * i), Index: i))
                        .Where(x => (x.Index == 1 && IncomingEnabled(chatId) ? ModifiedOfSecond() : x.Created) > since)
                        .Select(x => (Order: x.Created, Json: BaseMessage(chatId, x.Index)))
                        .Concat(IncomingMessages(chatId).Where(x => x.Modified > since).Select(x => (Order: x.Modified, x.Json)))
                        .OrderByDescending(x => x.Order)
                        .Select(x => x.Json);
                    return Json("{\"value\":[" + string.Join(',', changed) + "]}");
                }

                var before = DateTimeOffset.MaxValue;
                var lt = query.IndexOf("createdDateTime lt ", StringComparison.Ordinal);
                if (lt >= 0)
                {
                    before = DateTimeOffset.Parse(query[(lt + 19)..].Split('&')[0], CultureInfo.InvariantCulture);
                }

                var page = Enumerable.Range(0, MessagesPerChat)
                    .Select(i => (Created: Now.AddMinutes(-7 * i), Index: i))
                    .Where(x => x.Created < before)
                    .Select(x => (x.Created, Json: BaseMessage(chatId, x.Index)))
                    .Concat(IncomingMessages(chatId).Where(x => x.Created < before).Select(x => (x.Created, x.Json)))
                    .OrderByDescending(x => x.Created)
                    .Take(50)
                    .Select(x => x.Json);
                return Json("{\"value\":[" + string.Join(',', page) + "]}");
            }

            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }

        private const int PostsPerChannel = 120;

        private static readonly string[] Teams = ["Engineering", "Phòng Kinh doanh", "Design Guild"];

        private static readonly (string Name, string Type)[] ChannelDefs =
        [
            ("General", "standard"), ("Releases", "standard"), ("Thiết kế", "private"), ("Announcements", "standard"), ("Partners", "shared"),
        ];

        private static readonly string[] Subjects = ["", "Release 2.4 checklist", "", "Họp giao ban tuần", "", ""];

        private static async Task<HttpResponseMessage> ChannelResponseAsync(HttpRequestMessage request, string[] seg, string query, CancellationToken ct)
        {
            // seg: {teamId} channels [{channelId} [messages [{id} [replies]]]]
            var teamId = Uri.UnescapeDataString(seg[0]);
            if (seg.Length == 2)
            {
                return Json("{\"value\":[" + string.Join(',', ChannelDefs.Select((c, i) =>
                    $$$$"""{"id":"19:{{{{teamId}}}}-ch{{{{i}}}}@thread.tacv2","displayName":"{{{{c.Name}}}}","description":"","membershipType":"{{{{c.Type}}}}","webUrl":"https://teams.microsoft.com/"}""")) + "]}");
            }

            var channelId = Uri.UnescapeDataString(seg[2]);
            if (seg.Length == 4 && seg[3] == "members")
            {
                return Json("{\"value\":[" + string.Join(',', Names.Select((n, i) => $$$$"""{"id":"m{{{{i}}}}","userId":"user-{{{{i}}}}","displayName":"{{{{n}}}}"}""")) + "]}");
            }

            if (request.Method == HttpMethod.Post)
            {
                var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement.GetProperty("body").GetProperty("content").GetString() ?? string.Empty;
                var isReply = seg.Length >= 6 && seg[5] == "replies";
                var id = (isReply ? "r-" : "p-") + Guid.NewGuid().ToString("N");
                var reply = isReply ? Uri.UnescapeDataString(seg[4]) : null;
                return Json(ChannelMessage(channelId, id, reply, DateTimeOffset.UtcNow, MyId, "Preview User", body, null, null), HttpStatusCode.Created);
            }

            if (seg.Length >= 6 && seg[5] == "replies")
            {
                var postIndex = PostIndex(Uri.UnescapeDataString(seg[4]));
                return Json("{\"value\":[" + string.Join(',', Replies(channelId, postIndex)) + "]}");
            }

            // List posts: sorted by newest activity of each reply chain, paged with $skiptoken (as Graph does).
            var top = 20;
            var skip = 0;
            foreach (var part in query.TrimStart('?').Split('&'))
            {
                if (part.StartsWith("$top=", StringComparison.Ordinal))
                {
                    top = int.Parse(part[5..], CultureInfo.InvariantCulture);
                }
                else if (part.StartsWith("$skiptoken=", StringComparison.Ordinal))
                {
                    skip = int.Parse(part[11..], CultureInfo.InvariantCulture);
                }
            }

            var expand = query.Contains("$expand=replies", StringComparison.Ordinal);
            var ordered = Enumerable.Range(0, PostsPerChannel).OrderByDescending(i => LastActivity(i)).ToList();
            var page = ordered.Skip(skip).Take(top).Select(i => ChannelMessage(
                channelId, $"p{i}", null, PostCreated(i), i % 3 == 0 ? MyId : $"user-{i % Names.Length}",
                i % 3 == 0 ? "Preview User" : Names[i % Names.Length], Snippets[i % Snippets.Length], Subjects[i % Subjects.Length],
                expand ? Replies(channelId, i) : null));
            var next = skip + top < PostsPerChannel
                ? $",\"@odata.nextLink\":\"https://graph.microsoft.com/v1.0/teams/{Uri.EscapeDataString(teamId)}/channels/{Uri.EscapeDataString(channelId)}/messages?$top={top}{(expand ? "&$expand=replies" : string.Empty)}&$skiptoken={skip + top}\""
                : string.Empty;
            return Json("{\"value\":[" + string.Join(',', page) + "]" + next + "}");
        }

        private static DateTimeOffset PostCreated(int i) => Now.AddMinutes(-95 * i - 30);

        private static int ReplyCount(int i) => i % 5;

        private static DateTimeOffset LastActivity(int i) => ReplyCount(i) == 0 ? PostCreated(i) : PostCreated(i).AddMinutes(11 * ReplyCount(i));

        private static int PostIndex(string id) => int.TryParse(id.TrimStart('p'), CultureInfo.InvariantCulture, out var i) ? i : 0;

        private static List<string> Replies(string channelId, int post) =>
            Enumerable.Range(0, ReplyCount(post)).Select(j => ChannelMessage(
                channelId, $"p{post}-r{j}", $"p{post}", PostCreated(post).AddMinutes(11 * (j + 1)),
                j % 2 == 0 ? $"user-{(post + j) % Names.Length}" : MyId,
                j % 2 == 0 ? Names[(post + j) % Names.Length] : "Preview User",
                Snippets[(post + j + 3) % Snippets.Length], null, null)).ToList();

        private static string ChannelMessage(string channelId, string id, string? replyTo, DateTimeOffset created, string senderId, string senderName, string html, string? subject, List<string>? replies)
        {
            var content = JsonEncodedText.Encode(html).ToString();
            var subj = string.IsNullOrEmpty(subject) ? "null" : "\"" + JsonEncodedText.Encode(subject) + "\"";
            var reply = replyTo is null ? "null" : "\"" + replyTo + "\"";
            var repliesJson = replies is null ? string.Empty : ",\"replies\":[" + string.Join(',', replies) + "]";
            return $$$$"""
                {"id":"{{{{id}}}}","replyToId":{{{{reply}}}},"messageType":"message","subject":{{{{subj}}}},"createdDateTime":"{{{{created:o}}}}","lastModifiedDateTime":"{{{{created:o}}}}",
                 "from":{"user":{"id":"{{{{senderId}}}}","displayName":"{{{{senderName}}}}"}},"body":{"contentType":"html","content":"{{{{content}}}}"},
                 "channelIdentity":{"channelId":"{{{{channelId}}}}"},"reactions":[],"mentions":[],"attachments":[]{{{{repliesJson}}}}}
                """;
        }

        private const int SearchHitCount = 40;

        private static readonly string[] SearchSentences =
        [
            "Can you check the {0} logs? Something looks off in eu-west<ddd/>",
            "<ddd/>đã cập nhật {0} cho bản 2.4, mọi người xem giúp nhé",
            "Rollback &amp; rerun: the {0} step failed twice on the canary",
            "Notes: <b>not bold</b> <script>alert(1)</script>{0} plan for Friday<ddd/>",
            "Mình nghĩ {0} nên chờ đến thứ Hai<ddd/>",
        ];

        /// <summary>
        /// Synthetic POST /search/query response: chat hits, channel root posts and channel replies (reply ids only in the web link,
        /// like Graph), paged with from/size. The query "nothing" returns no hits.
        /// </summary>
        private static string Search(string query, int from, int size)
        {
            var total = query.Contains("nothing", StringComparison.OrdinalIgnoreCase) ? 0 : SearchHitCount;
            var term = "<c0>" + WebUtility.HtmlEncode(query) + "</c0>";
            var hits = Enumerable.Range(from, Math.Max(0, Math.Min(size, total - from))).Select(i =>
            {
                var created = Now.AddHours(-3.5 * i).ToString("o", CultureInfo.InvariantCulture);
                var summary = JsonEncodedText.Encode(string.Format(CultureInfo.InvariantCulture, SearchSentences[i % SearchSentences.Length], term)).ToString();
                var sender = Names[i % Names.Length];
                string resource;
                if (i % 3 == 0)
                {
                    var chat = $"19:preview-{i % 40}@unq.gbl.spaces";
                    resource = $$$$"""
                        {"@odata.type":"#microsoft.graph.chatMessage","id":"{{{{chat}}}}-m{{{{i}}}}","createdDateTime":"{{{{created}}}}","chatId":"{{{{chat}}}}",
                         "webLink":"https://teams.microsoft.com/l/message/{{{{Uri.EscapeDataString(chat)}}}}/{{{{i}}}}?context=%7B%22contextType%22%3A%22chat%22%7D",
                         "from":{"emailAddress":{"name":"{{{{sender}}}}","address":"user{{{{i}}}}@example.invalid"}}}
                        """;
                }
                else
                {
                    var reply = i % 3 == 1;
                    var post = reply ? (i / 3) + (i / 12) + 1 : 20 + i; // replies go to posts that have replies (index not a multiple of 5)
                    var channel = "19:team-0-ch0@thread.tacv2";
                    var id = reply ? $"p{post}-r0" : $"p{post}";
                    var subject = !reply && i % 2 == 0 ? "\"Release 2.4 checklist\"" : "null";
                    resource = $$$$"""
                        {"@odata.type":"#microsoft.graph.chatMessage","id":"{{{{id}}}}","createdDateTime":"{{{{created}}}}","subject":{{{{subject}}}},"chatId":"{{{{channel}}}}",
                         "channelIdentity":{"teamId":"team-0","channelId":"{{{{channel}}}}"},
                         "webLink":"https://teams.microsoft.com/l/message/{{{{Uri.EscapeDataString(channel)}}}}/{{{{id}}}}?groupId=team-0&parentMessageId={{{{(reply ? $"p{post}" : id)}}}}&teamName=Engineering&channelName=General",
                         "from":{"emailAddress":{"name":"{{{{sender}}}}","address":"user{{{{i}}}}@example.invalid"}}}
                        """;
                }

                return $$$$"""{"hitId":"hit-{{{{i}}}}","rank":{{{{i + 1}}}},"summary":"{{{{summary}}}}","resource":{{{{resource}}}}}""";
            });
            var more = from + size < total ? "true" : "false";
            return $$$$"""{"value":[{"searchTerms":["{{{{JsonEncodedText.Encode(query)}}}}"],"hitsContainers":[{"hits":[{{{{string.Join(',', hits)}}}}],"total":{{{{total}}}},"moreResultsAvailable":{{{{more}}}}}]}]}""";
        }

        private static readonly Lock AppFolderGate = new();
        private static byte[]? _appFolderFile = SeedFolderLayout();
        private static int _appFolderVersion = 1;

        /// <summary>
        /// Synthetic OneDrive app folder for "Sync folders through OneDrive": GET metadata (eTag + download URL on a fake host),
        /// the download itself, and PUT …:/content honoring If-Match (412) and conflictBehavior=fail (409). Starts with a layout
        /// "uploaded by another PC": a "Shared from laptop" folder holding two chats.
        /// </summary>
        private static async Task<HttpResponseMessage?> AppFolderResponseAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "preview-download.invalid")
            {
                lock (AppFolderGate)
                {
                    return _appFolderFile is null
                        ? new HttpResponseMessage(HttpStatusCode.NotFound)
                        : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_appFolderFile) };
                }
            }

            var raw = Uri.UnescapeDataString(uri.AbsolutePath);
            if (!raw.Contains("/special/approot:/", StringComparison.Ordinal))
            {
                return null;
            }

            if (request.Method == HttpMethod.Get)
            {
                lock (AppFolderGate)
                {
                    return _appFolderFile is null
                        ? Json("""{"error":{"code":"itemNotFound","message":"The resource could not be found."}}""", HttpStatusCode.NotFound)
                        : Json($$$$"""{"id":"item-folders","eTag":"\"{{{{_appFolderVersion}}}}\"","size":{{{{_appFolderFile.Length}}}},"@microsoft.graph.downloadUrl":"https://preview-download.invalid/folders.json"}""");
                }
            }

            if (request.Method == HttpMethod.Put)
            {
                var body = await request.Content!.ReadAsByteArrayAsync(ct);
                var ifMatch = request.Headers.TryGetValues("If-Match", out var m) ? m.First() : null;
                lock (AppFolderGate)
                {
                    if (ifMatch is null ? _appFolderFile is not null : ifMatch != $"\"{_appFolderVersion}\"")
                    {
                        return Json("""{"error":{"code":"resourceModified","message":"The resource has changed."}}""",
                            ifMatch is null ? HttpStatusCode.Conflict : HttpStatusCode.PreconditionFailed);
                    }

                    _appFolderFile = body;
                    _appFolderVersion++;
                    return Json($$$$"""{"id":"item-folders","name":"folders.json","eTag":"\"{{{{_appFolderVersion}}}}\"","size":{{{{body.Length}}}}}""");
                }
            }

            return null;
        }

        private static byte[] SeedFolderLayout()
        {
            var at = DateTimeOffset.UtcNow.AddMinutes(-5);
            var shared = new Core.Models.SyncedFolder { Id = "preview-shared-folder", Name = "Shared from laptop", NameAt = at, SortOrder = 10, OrderAt = at, CollapsedAt = at };
            return new Core.Models.FolderLayout(
                [shared],
                [new("19:preview-6@unq.gbl.spaces", shared.Id, at), new("19:preview-9@unq.gbl.spaces", shared.Id, at)]).Serialize();
        }

        /// <summary>
        /// Synthetic file endpoints: simple PUT …:/content, createUploadSession + chunked PUTs to a fake pre-authenticated URL (202 with
        /// nextExpectedRanges, 201 at the end), invite, and a channel filesFolder. Uploaded bytes are discarded.
        /// </summary>
        private static HttpResponseMessage? FileResponse(HttpRequestMessage request, string path)
        {
            var uri = request.RequestUri!;
            var raw = Uri.UnescapeDataString(uri.AbsolutePath);
            if (uri.Host == "preview-upload.invalid" && request.Method == HttpMethod.Put)
            {
                var range = request.Content!.Headers.ContentRange!;
                return range.To + 1 < range.Length
                    ? Json($$$$"""{"nextExpectedRanges":["{{{{range.To + 1}}}}-"]}""", HttpStatusCode.Accepted)
                    : Json(DriveItem("Uploaded file"), HttpStatusCode.Created);
            }

            if (request.Method == HttpMethod.Put && raw.EndsWith(":/content", StringComparison.Ordinal))
            {
                var name = raw[..^9];
                return Json(DriveItem(name[(name.LastIndexOf('/') + 1)..]), HttpStatusCode.Created);
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/createUploadSession", StringComparison.Ordinal))
            {
                return Json("""{"uploadUrl":"https://preview-upload.invalid/session/1","nextExpectedRanges":["0-"]}""");
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/invite", StringComparison.Ordinal))
            {
                return Json("""{"value":[]}""");
            }

            if (path.EndsWith("/filesFolder", StringComparison.Ordinal))
            {
                return Json("""{"id":"folder-general","name":"General","webUrl":"https://example.invalid/sites/team/Shared%20Documents/General","parentReference":{"driveId":"drive-team"}}""");
            }

            return null;
        }

        private static string DriveItem(string name)
        {
            var etag = Guid.NewGuid().ToString("D").ToUpperInvariant();
            var encoded = JsonEncodedText.Encode(name);
            return $$$$"""
                {"id":"item-{{{{Guid.NewGuid():N}}}}","name":"{{{{encoded}}}}","eTag":"\"{{{{{etag}}}}},1\"","size":1,
                 "webUrl":"https://example.invalid/personal/preview/Documents/Microsoft%20Teams%20Chat%20Files/{{{{Uri.EscapeDataString(name)}}}}",
                 "parentReference":{"driveId":"drive-preview"}}
                """;
        }

        /// <summary>Synthetic GET /me/calendarView: wall-clock times in the Prefer zone, relative to today; one meeting starts in ~4 minutes.</summary>
        private static string CalendarView(string zoneName)
        {
            var zone = Core.Models.CalendarAgenda.ResolveZone(zoneName, TimeZoneInfo.Local);
            var nowLocal = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime;
            var today = nowLocal.Date;
            var soon = nowLocal.AddMinutes(4);
            soon = soon.AddSeconds(-soon.Second);
            const string Join = "https://teams.microsoft.com/l/meetup-join/19%3ameeting_preview%40thread.v2/0";
            (string Subject, DateTime Start, DateTime End, bool AllDay, string? Location, string Organizer, bool Online, string ShowAs, bool Cancelled)[] events =
            [
                ("Sprint 14 — release week", today, today.AddDays(3), true, null, "Alex Morgan", false, "free", false),
                ("Daily stand-up", today.AddHours(9).AddMinutes(30), today.AddHours(9).AddMinutes(45), false, "Microsoft Teams Meeting", "Nguyễn Thị Lan", true, "busy", false),
                ("Design review: sidebar people search", soon, soon.AddMinutes(30), false, "Phòng họp 3A", "Priya Raman", true, "busy", false),
                ("1:1 Đức / Preview", today.AddHours(15), today.AddHours(15).AddMinutes(30), false, null, "Trần Minh Đức", true, "tentative", false),
                ("Vendor call (moved)", today.AddHours(16).AddMinutes(30), today.AddHours(17), false, "Online", "Sofia García", false, "busy", true),
                ("Daily stand-up", today.AddDays(1).AddHours(9).AddMinutes(30), today.AddDays(1).AddHours(9).AddMinutes(45), false, "Microsoft Teams Meeting", "Nguyễn Thị Lan", true, "busy", false),
                ("Quarterly planning", today.AddDays(1).AddHours(13), today.AddDays(1).AddHours(15).AddMinutes(30), false, "Hội trường lớn", "Kenji Watanabe", true, "busy", false),
                ("Lunch with partners", today.AddDays(3).AddHours(12), today.AddDays(3).AddHours(13), false, "Phở 24, Lê Lợi", "Amara Okafor", false, "busy", false),
                ("Vacation", today.AddDays(6), today.AddDays(8), true, null, "Preview User", false, "oof", false),
            ];
            var items = events.Select((e, i) => $$$$"""
                {"id":"evt-{{{{i}}}}","subject":"{{{{JsonEncodedText.Encode(e.Subject)}}}}","isAllDay":{{{{(e.AllDay ? "true" : "false")}}}},"isCancelled":{{{{(e.Cancelled ? "true" : "false")}}}},
                 "isOnlineMeeting":{{{{(e.Online ? "true" : "false")}}}},"showAs":"{{{{e.ShowAs}}}}","webLink":"https://outlook.office.com/calendar/item/evt-{{{{i}}}}",
                 "start":{"dateTime":"{{{{e.Start.ToString("s", CultureInfo.InvariantCulture)}}}}","timeZone":"{{{{zoneName}}}}"},"end":{"dateTime":"{{{{e.End.ToString("s", CultureInfo.InvariantCulture)}}}}","timeZone":"{{{{zoneName}}}}"},
                 "location":{"displayName":{{{{(e.Location is null ? "\"\"" : "\"" + JsonEncodedText.Encode(e.Location) + "\"")}}}}},
                 "organizer":{"emailAddress":{"name":"{{{{JsonEncodedText.Encode(e.Organizer)}}}}","address":"organizer@example.invalid"}},
                 "onlineMeeting":{{{{(e.Online ? "{\"joinUrl\":\"" + Join + "\"}" : "null")}}}}}
                """);
            return "{\"value\":[" + string.Join(',', items) + "]}";
        }

        /// <summary>Synthetic GET /users?$search="displayName:x" OR …: substring match on name or mail, accents ignored.</summary>
        private static string SearchUsers(string query)
        {
            var start = query.IndexOf("displayName:", StringComparison.Ordinal);
            var term = start < 0 ? string.Empty : query[(start + 12)..].Split('"')[0];
            var compare = CultureInfo.InvariantCulture.CompareInfo;
            const CompareOptions Options = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;
            var users = DirectoryUsers
                .Where(u => term.Length > 0 && (compare.IndexOf(u.Name, term, Options) >= 0 || compare.IndexOf(u.Mail, term, Options) >= 0))
                .Select(u => $$$$"""{"id":"{{{{u.Id}}}}","displayName":"{{{{u.Name}}}}","mail":"{{{{u.Mail}}}}","userPrincipalName":"{{{{u.Mail}}}}","jobTitle":{{{{(u.Title is null ? "null" : "\"" + u.Title + "\"")}}}}}""");
            return "{\"value\":[" + string.Join(',', users) + "]}";
        }

        /// <summary>Synthetic POST /chats (oneOnOne): returns a new empty chat with both members.</summary>
        private static string CreateChat(string body)
        {
            var ids = JsonDocument.Parse(body).RootElement.GetProperty("members").EnumerateArray()
                .Select(m => m.GetProperty("user@odata.bind").GetString() ?? string.Empty)
                .Select(b => Uri.UnescapeDataString(b.Split('\'')[1]))
                .Where(id => id != MyId)
                .ToList();
            var peer = DirectoryUsers.FirstOrDefault(u => u.Id == ids.FirstOrDefault());
            var name = peer.Name ?? "Directory user";
            return $$$$"""
                {"id":"19:preview-new-{{{{peer.Id}}}}@unq.gbl.spaces","chatType":"oneOnOne","topic":null,"webUrl":"https://teams.microsoft.com/",
                 "viewpoint":{"isHidden":false},
                 "members":[{"userId":"{{{{MyId}}}}","displayName":"Preview User"},{"userId":"{{{{peer.Id}}}}","displayName":"{{{{name}}}}"}]}
                """;
        }

        private static string BaseMessage(string chatId, int index)
        {
            var created = Now.AddMinutes(-7 * index);
            var sender = index % 3 == 0 ? MyId : "user-" + (chatId.GetHashCode() & 0xF).ToString(CultureInfo.InvariantCulture);
            var name = sender == MyId ? "Preview User" : Names[(chatId.GetHashCode() & 0x7FFFFFFF) % Names.Length];
            if (index == 1 && IncomingEnabled(chatId))
            {
                // An older message that gains reactions later, from people the chat does not list and without a display name.
                var modified = ModifiedOfSecond();
                var extra = modified > created
                    ? $$$$""",{"reactionType":"like","createdDateTime":"{{{{modified:o}}}}","user":{"user":{"id":"user-1"}}},{"reactionType":"😆","createdDateTime":"{{{{modified:o}}}}","user":{"user":{"id":"user-3"}}}"""
                    : string.Empty;
                var reactions = $$$$"""[{"reactionType":"👍","createdDateTime":"{{{{created:o}}}}","user":{"user":{"id":"{{{{MyId}}}}"}}},{"reactionType":"❤️","createdDateTime":"{{{{created:o}}}}","user":{"user":{"id":"x"}}}{{{{extra}}}}]""";
                return Message(chatId, $"{chatId}-m{index}", created, sender, name, Snippets[index % Snippets.Length], index, reactions: reactions, modified: modified);
            }

            return Message(chatId, $"{chatId}-m{index}", created, sender, name, SnippetFor(chatId, index), index);
        }

        private static string SnippetFor(string chatId, int index)
        {
            if (!DevPreview.Heavy || index % 3 != 2)
            {
                return Snippets[index % Snippets.Length];
            }

            var hosted = $"https://graph.microsoft.com/v1.0/chats/{Uri.EscapeDataString(chatId)}/messages/{chatId}-m{index}/hostedContents/h{index}/$value";
            return (index / 3 % 4) switch
            {
                0 => "<p>Build output:</p><pre>dotnet test TeamsFast.slnx -c Debug --no-build -nodeReuse:false --logger \"console;verbosity=detailed\" --filter \"Category=Sync|Category=Storage\"\n  Passed: 66, Failed: 0, Skipped: 0, Total: 66, Duration: 3 s - TeamsFast.Tests.dll (net10.0)\n  Passed: 120, Failed: 0, Skipped: 0, Total: 120, Duration: 5 s - TeamsFast.Tests.dll (net10.0)\nBuild succeeded with 0 warnings and 0 errors in 00:00:41.38</pre>",
                1 => $"<p>Screenshot with a size in the markup</p><img src=\"{hosted}\" width=\"480\" height=\"300\" alt=\"sized {index}\">",
                2 => $"<p>Screenshot without a size</p><img src=\"{hosted}\" alt=\"unsized {index}\">",
                _ => "<p>Numbers:</p><table><tr><td>Run</td><td>p50</td><td>p95</td></tr><tr><td>1</td><td>0.74</td><td>5.49</td></tr><tr><td>2</td><td>0.72</td><td>5.14</td></tr></table>",
            };
        }

        /// <summary>When the second-newest message of the first chat gains its extra reactions (two intervals after startup); its creation time before that.</summary>
        private static DateTimeOffset ModifiedOfSecond() =>
            DevPreview.IncomingIntervalSeconds > 0 && DateTimeOffset.UtcNow >= Now.AddSeconds(2 * DevPreview.IncomingIntervalSeconds)
                ? Now.AddSeconds(2 * DevPreview.IncomingIntervalSeconds)
                : Now.AddMinutes(-7);

        private static bool IncomingEnabled(string chatId) =>
            DevPreview.IncomingIntervalSeconds > 0 && chatId.StartsWith("19:preview-0@", StringComparison.Ordinal);

        /// <summary>Messages "another user" has sent to the first chat so far (one per interval since startup), oldest first.</summary>
        private static IEnumerable<(DateTimeOffset Created, DateTimeOffset Modified, string Json)> IncomingMessages(string chatId)
        {
            if (!IncomingEnabled(chatId))
            {
                yield break;
            }

            var interval = DevPreview.IncomingIntervalSeconds;
            var count = (int)Math.Min(60, (DateTimeOffset.UtcNow - Now).TotalSeconds / interval);
            for (var k = 1; k <= count; k++)
            {
                var created = Now.AddSeconds(k * interval);
                yield return (created, created, IncomingMessage(chatId, k, created));
            }
        }

        private static string IncomingMessage(string chatId, int k, DateTimeOffset created)
        {
            var id = $"{chatId}-in{k}";
            var html = (k % 4) switch
            {
                1 => $"<p>Screenshot {k} (no size in the markup)</p><img src=\"https://graph.microsoft.com/v1.0/chats/{Uri.EscapeDataString(chatId)}/messages/{id}/hostedContents/h{k}/$value\" alt=\"incoming image {k}\">",
                2 => $"<p>Message {k}: try this</p><pre>dotnet test --filter Category=Sync --logger \"console;verbosity=detailed\" --no-build --no-restore -c Debug\n  Passed: {60 + k}</pre>",
                3 => $"<p>Message {k} from another user. Long enough to wrap onto a second line so the row height is not trivial: {Snippets[k % Snippets.Length]}</p>",
                _ => $"<p>Message {k} from another user</p>",
            };
            var reactions = k switch
            {
                _ when k % 4 == 0 => $$$$"""[{"reactionType":"like","createdDateTime":"{{{{created:o}}}}","user":{"user":{"id":"user-1"}}},{"reactionType":"❤","createdDateTime":"{{{{created:o}}}}","user":{"user":{"id":"user-2"}}},{"reactionType":"👍","createdDateTime":"{{{{created:o}}}}","user":{"user":{"id":"{{{{MyId}}}}"}}}]""",
                3 => $$$$"""[{"reactionType":"custom","displayName":"party-parrot","reactionContentUrl":"https://example.invalid/parrot.gif","createdDateTime":"{{{{created:o}}}}","user":{"user":{"id":"user-2"}}}]""",
                _ => "[]",
            };
            return Message(chatId, id, created, "user-0", Names[0], html, 3 * k + 1, reactions: reactions);
        }

        private static string Chats()
        {
            var sb = new StringBuilder("{\"value\":[");
            for (var i = 0; i < 40; i++)
            {
                var peer = Names[i % Names.Length];
                var group = i % 4 == 3;
                var created = Now.AddMinutes(-23 * i).ToString("o", CultureInfo.InvariantCulture);
                var read = Now.AddMinutes(-23 * i - (i % 3 == 0 ? 5 : -5)).ToString("o", CultureInfo.InvariantCulture);
                if (i > 0)
                {
                    sb.Append(',');
                }

                var members = group
                    ? $$$$"""[{"userId":"{{{{MyId}}}}","displayName":"Preview User"},{"userId":"user-{{{{i}}}}","displayName":"{{{{peer}}}}"},{"userId":"user-{{{{i + 1}}}}","displayName":"{{{{Names[(i + 1) % Names.Length]}}}}"},{"userId":"user-{{{{i + 2}}}}","displayName":"{{{{Names[(i + 2) % Names.Length]}}}}"}]"""
                    : $$$$"""[{"userId":"{{{{MyId}}}}","displayName":"Preview User"},{"userId":"user-{{{{i}}}}","displayName":"{{{{peer}}}}"}]""";
                var topic = group ? $"\"Project {(char)('A' + (i % 26))} – sync\"" : "null";
                var preview = JsonEncodedText.Encode(Snippets[i % Snippets.Length]).ToString();
                sb.Append(CultureInfo.InvariantCulture, $$$$"""
                    {"id":"19:preview-{{{{i}}}}@unq.gbl.spaces","chatType":"{{{{(group ? "group" : "oneOnOne")}}}}","topic":{{{{topic}}}},
                     "webUrl":"https://teams.microsoft.com/","viewpoint":{"isHidden":false,"lastMessageReadDateTime":"{{{{read}}}}"},
                     "lastMessagePreview":{"id":"p{{{{i}}}}","createdDateTime":"{{{{created}}}}","body":{"contentType":"html","content":"{{{{preview}}}}"},"from":{"user":{"id":"user-{{{{i}}}}","displayName":"{{{{peer}}}}"}}},
                     "members":{{{{members}}}}}
                    """);
            }

            return sb.Append("]}").ToString();
        }

        private static string Message(string chatId, string id, DateTimeOffset created, string senderId, string senderName, string html, int index, string attachments = "[]",
            string? reactions = null, DateTimeOffset? modified = null)
        {
            var content = JsonEncodedText.Encode(html).ToString();
            var lastModified = modified ?? created;
            reactions ??= index % 5 == 1
                ? $$$$"""[{"reactionType":"👍","createdDateTime":"{{{{created:o}}}}","user":{"user":{"id":"{{{{MyId}}}}"}}},{"reactionType":"❤️","createdDateTime":"{{{{created:o}}}}","user":{"user":{"id":"x"}}}]"""
                : "[]";
            var edited = index % 9 == 8 ? $"\"{created:o}\"" : "null";
            var deleted = index % 37 == 36 ? $"\"{created:o}\"" : "null";
            return $$$$"""
                {"id":"{{{{id}}}}","chatId":"{{{{chatId}}}}","messageType":"message","createdDateTime":"{{{{created:o}}}}","lastModifiedDateTime":"{{{{lastModified:o}}}}",
                 "lastEditedDateTime":{{{{edited}}}},"deletedDateTime":{{{{deleted}}}},
                 "from":{"user":{"id":"{{{{senderId}}}}","displayName":"{{{{senderName}}}}"}},"body":{"contentType":"html","content":"{{{{content}}}}"},
                 "reactions":{{{{reactions}}}},"mentions":[],"attachments":{{{{attachments}}}}}
                """;
        }

        private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
#endif
