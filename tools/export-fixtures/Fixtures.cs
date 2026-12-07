using System.Globalization;
using System.Text.Json.Nodes;
using TeamsFast.Core.Files;
using TeamsFast.Core.Html;
using TeamsFast.Core.Models;
using TeamsFast.Core.Ui;

namespace TeamsFast.ExportFixtures;

internal static class Fixtures
{
    public static IEnumerable<(string Area, JsonArray Cases)> All()
    {
        yield return ("sanitizer", Sanitizer());
        yield return ("url-policy", Urls());
        yield return ("search-snippet", Snippets());
        yield return ("text-fold", Folds());
        yield return ("folder-rules", FolderRules());
        yield return ("read-mark-policy", ReadMark());
        yield return ("bottom-pin-tracker", PinTracker());
        yield return ("reaction-summary", Reactions());
        yield return ("file-preview-policy", FilePreview());
    }

    private static JsonObject Case(string name, JsonNode? input, JsonNode? expected) =>
        new() { ["name"] = name, ["input"] = input, ["expected"] = expected };

    private static JsonArray Array(IEnumerable<JsonNode?> items) => new([.. items]);

    // ---- sanitizer -------------------------------------------------------------------------------------------------

    private static JsonArray Sanitizer()
    {
        var deep = string.Concat(Enumerable.Repeat("<div><span>", 500)) + "x";
        (string Name, string Content, string Type)[] inputs =
        [
            ("empty", string.Empty, "html"),
            ("strips-script-style-iframe", "<p>Hi<script>alert(1)</script><style>p{}</style><iframe src='https://x'>frame</iframe></p>", "html"),
            ("unsafe-link-javascript", "<a href=\"javascript:alert(1)\">click</a>", "html"),
            ("unsafe-link-mixed-case-javascript", "<a href=\"JaVaScRiPt:alert(1)\">click</a>", "html"),
            ("unsafe-link-data", "<a href=\"data:text/html,<script>\">click</a>", "html"),
            ("unsafe-link-file", "<a href=\"file:///c:/windows\">click</a>", "html"),
            ("unsafe-link-relative", "<a href=\"/relative\">click</a>", "html"),
            ("unsafe-link-credentials", "<a href=\"https://user:pass@example.com\">click</a>", "html"),
            ("safe-link-strips-handlers", "<a href=\"https://contoso.com/a?b=1&amp;c=2\" onclick=\"evil()\">site</a>", "html"),
            ("mailto-link", "<a href=\"mailto:lan@contoso.com\">mail</a>", "html"),
            ("images-https-graph-auth", "<img src=\"https://graph.microsoft.com/v1.0/chats/1/messages/2/hostedContents/3/$value\" alt=\"pic\"><img src=\"http://insecure/x.png\" alt=\"insecure\"><img src=\"data:image/png;base64,AAA\">", "html"),
            ("image-size-attributes", "<img src=\"https://contoso.com/a.png\" alt=\"a\" width=\"120\" height=\"80\">", "html"),
            ("mention-and-emoji", "<p>Hello <at id=\"0\">Nguyễn Văn A</at> <emoji id=\"smile\" alt=\"🙂\" title=\"Smile\"></emoji></p>", "html"),
            ("vietnamese-and-entities", "<div>Tiếng Việt có dấu &amp; &lt;ok&gt; &quot;quoted&quot;</div>", "html"),
            ("formatting-lists-quote-code-table-attachment", "<p><b>bold</b> <i>it</i> <s>gone</s> <code>x</code></p><ul><li>one</li><li>two</li></ul><blockquote><p>quoted</p></blockquote><pre>a\n  b</pre><table><tr><th>H</th></tr><tr><td>C</td></tr></table><attachment id=\"abc\"></attachment>", "html"),
            ("ordered-list-and-heading", "<h2>Title</h2><ol><li>first</li><li>second</li></ol><hr>", "html"),
            ("code-block-with-markup", "<pre><code>if (a &lt; b) {\n    run();\n}</code></pre>", "html"),
            ("teams-reply-with-mention-and-quote", "<blockquote itemscope=\"\" itemtype=\"http://schema.skype.com/Reply\"><strong>Lan</strong><p>ok</p></blockquote><p><at id=\"0\">Lan</at> thanks 👍</p>", "html"),
            ("event-handlers-removed", "<p onmouseover=\"steal()\" style=\"x\">safe <b onclick=\"x()\">bold</b></p>", "html"),
            ("form-and-object-dropped", "<form action=\"https://evil\"><input name=\"a\"></form><object data=\"x\"></object><embed src=\"x\"><p>kept</p>", "html"),
            ("svg-and-math-dropped", "<svg onload=\"x()\"><script>1</script></svg><math></math><p>after</p>", "html"),
            ("deeply-nested-and-unclosed", deep + "<p unclosed <b>bold", "html"),
            ("lone-less-than", "<", "html"),
            ("less-than-in-text", "a < b", "html"),
            ("plain-text-not-html", "<b>not bold</b>\nline2 https://contoso.com", "text"),
            ("plain-text-paragraphs", "one\ntwo\n\nthree www.example.com.", "text"),
        ];

        var cases = new JsonArray();
        foreach (var (name, content, type) in inputs)
        {
            var doc = MessageSanitizer.Sanitize(content, type);
            cases.Add(Case(
                name,
                new JsonObject { ["content"] = content, ["contentType"] = type },
                new JsonObject { ["blocks"] = Blocks(doc.Blocks), ["plainText"] = doc.ToPlainText() }));
        }

        return cases;
    }

    private static JsonArray Blocks(IEnumerable<MessageBlock> blocks) => Array(blocks.Select(Block));

    private static JsonNode Block(MessageBlock block) => block switch
    {
        ParagraphBlock p => new JsonObject { ["type"] = "paragraph", ["inlines"] = Inlines(p.Inlines) },
        HeadingBlock h => new JsonObject { ["type"] = "heading", ["level"] = h.Level, ["inlines"] = Inlines(h.Inlines) },
        QuoteBlock q => new JsonObject { ["type"] = "quote", ["blocks"] = Blocks(q.Blocks) },
        CodeBlock c => new JsonObject { ["type"] = "code", ["text"] = c.Text },
        ListBlock l => new JsonObject { ["type"] = "list", ["ordered"] = l.Ordered, ["items"] = Array(l.Items.Select(i => (JsonNode?)Blocks(i))) },
        TableBlock t => new JsonObject { ["type"] = "table", ["rows"] = Array(t.Rows.Select(r => (JsonNode?)Array(r.Select(cell => (JsonNode?)Inlines(cell))))) },
        RuleBlock => new JsonObject { ["type"] = "rule" },
        AttachmentRefBlock a => new JsonObject { ["type"] = "attachment", ["id"] = a.AttachmentId },
        _ => throw new InvalidOperationException("Unknown block " + block.GetType().Name),
    };

    private static JsonArray Inlines(IEnumerable<MessageInline> inlines) => Array(inlines.Select(Inline));

    private static JsonNode Inline(MessageInline inline) => inline switch
    {
        TextInline t => new JsonObject { ["type"] = "text", ["text"] = t.Text, ["style"] = Style(t.Style) },
        LinkInline l => new JsonObject { ["type"] = "link", ["text"] = l.Text, ["url"] = l.Target.AbsoluteUri, ["style"] = Style(l.Style) },
        MentionInline m => new JsonObject { ["type"] = "mention", ["id"] = m.Id, ["text"] = m.Text },
        LineBreakInline => new JsonObject { ["type"] = "lineBreak" },
        ImageInline i => new JsonObject
        {
            ["type"] = "image",
            ["src"] = i.Source.AbsoluteUri,
            ["alt"] = i.Alt,
            ["width"] = i.Width,
            ["height"] = i.Height,
            ["requiresAuthentication"] = i.RequiresAuthentication,
        },
        _ => throw new InvalidOperationException("Unknown inline " + inline.GetType().Name),
    };

    private static JsonArray Style(TextStyle style)
    {
        var names = new JsonArray();
        foreach (var flag in new[] { TextStyle.Bold, TextStyle.Italic, TextStyle.Underline, TextStyle.Strike, TextStyle.Code })
        {
            if (style.HasFlag(flag))
            {
                names.Add(flag.ToString().ToLowerInvariant());
            }
        }

        return names;
    }

    // ---- url policy ------------------------------------------------------------------------------------------------

    private static JsonArray Urls()
    {
        var cases = new JsonArray();

        string?[] links =
        [
            "https://contoso.com/path?q=1", "http://contoso.com", "  https://contoso.com/trim  ", "mailto:a@b.com",
            "javascript:alert(1)", "JaVaScRiPt:alert(1)", "data:text/html,x", "vbscript:x", "file:///c:/windows", "/relative",
            "ftp://contoso.com", "https://user:pass@example.com", "https://", string.Empty, "   ", null,
            "https://" + new string('a', 4100),
        ];
        foreach (var href in links)
        {
            var ok = UrlPolicy.TryGetSafeLink(href, out var uri);
            cases.Add(Case(
                "safe-link:" + Label(href),
                new JsonObject { ["function"] = "safeLink", ["href"] = href },
                new JsonObject { ["safe"] = ok, ["uri"] = ok ? uri.AbsoluteUri : null }));
        }

        string?[] images =
        [
            "https://contoso.com/a.png", "http://contoso.com/a.png", "data:image/png;base64,AAA", "https://user:pw@contoso.com/a.png",
            "https://graph.microsoft.com/v1.0/chats/1/messages/2/hostedContents/3/$value", "https://GRAPH.microsoft.com/v1.0/x",
            "https://graph.microsoft.com:8443/v1.0/x", "https://graph.microsoft.com.evil.com/v1.0/x", string.Empty, null,
        ];
        foreach (var src in images)
        {
            var ok = UrlPolicy.TryGetImageSource(src, out var uri, out var auth);
            cases.Add(Case(
                "image-source:" + Label(src),
                new JsonObject { ["function"] = "imageSource", ["src"] = src },
                new JsonObject { ["ok"] = ok, ["uri"] = ok ? uri.AbsoluteUri : null, ["requiresAuthentication"] = auth }));
        }

        string[] texts =
        [
            "no links here", "see https://contoso.com/a, then www.example.com/x.", "(https://contoso.com/paren) and https://a.b/c?d=1!",
            "javascript:alert(1) http://ok.example", "WWW.EXAMPLE.COM", "Liên kết https://contoso.com/tiếng-việt xong",
        ];
        foreach (var text in texts)
        {
            var found = UrlPolicy.FindUrls(text).Select(m => (JsonNode?)new JsonObject { ["index"] = m.Index, ["text"] = m.Text, ["uri"] = m.Uri.AbsoluteUri });
            cases.Add(Case(
                "find-urls:" + Label(text),
                new JsonObject { ["function"] = "findUrls", ["text"] = text },
                new JsonObject { ["matches"] = Array(found) }));
        }

        string?[] names =
        [
            "report.pdf", "..\\..\\Windows\\evil.exe", "../../etc/passwd", "CON.txt", "con", "a:b.txt", "name with spaces.docx",
            "trailing dot.", "  padded  ", string.Empty, null, "tài liệu.docx", new string('x', 250) + ".txt",
        ];
        foreach (var name in names)
        {
            cases.Add(Case(
                "file-name:" + Label(name),
                new JsonObject { ["function"] = "sanitizeFileName", ["name"] = name },
                new JsonObject { ["result"] = UrlPolicy.SanitizeFileName(name) }));
        }

        return cases;
    }

    private static string Label(string? value) =>
        value is null ? "null" : value.Length == 0 ? "empty" : value.Length > 40 ? value[..40] + "..." : value;

    // ---- search snippet --------------------------------------------------------------------------------------------

    private static JsonArray Snippets()
    {
        string?[] inputs =
        [
            null, string.Empty, "   ", "plain text", "hello <c0>world</c0> and <c1>more</c1>", "start<ddd/>middle<ddd/>end",
            "line one\nline  two\t\tthree", "a<br>b", "<b>not</b> <c0>hit</c0> <script>x()</script>", "Họp <c0>dự án</c0> tuần sau",
            string.Concat(Enumerable.Repeat("word ", 300)), "<c0>trailing space </c0> ", "<cx>not a hit</cx> <c12>hit</c12>",
        ];
        var cases = new JsonArray();
        foreach (var summary in inputs)
        {
            var runs = SearchSnippet.Parse(summary);
            cases.Add(Case(
                "snippet:" + Label(summary),
                new JsonObject { ["summary"] = summary },
                new JsonObject
                {
                    ["runs"] = Array(runs.Select(r => (JsonNode?)new JsonObject { ["text"] = r.Text, ["style"] = Style(r.Style) })),
                    ["plainText"] = SearchSnippet.ToPlainText(runs),
                }));
        }

        return cases;
    }

    // ---- folder rules ----------------------------------------------------------------------------------------------

    private static JsonArray Folds()
    {
        string[] inputs =
        [
            "Dự Án", "dự án", "ĐƯỜNG Đi", "Đồ án  tốt   nghiệp", "  Ưu tiên  ", "Hà Nội - Sài Gòn", "ASCII Only", "Ünïcödé café", "tab\tand\nnewline", string.Empty,
            "ơ ư ă â ê ô", "Nguyễn Văn A",
        ];
        var cases = new JsonArray();
        foreach (var text in inputs)
        {
            cases.Add(Case("fold:" + Label(text), new JsonObject { ["text"] = text }, new JsonObject { ["folded"] = TextFold.Fold(text) }));
        }

        return cases;
    }

    private static JsonArray FolderRules()
    {
        var cases = new JsonArray();
        const string me = "me-1";
        (string Name, string[] Titles, string Needle)[] titleCases =
        [
            ("title-diacritics-fold", ["Dự Án Alpha", "Project alpha", "Báo cáo", "Đường dây"], "du an"),
            ("title-d-bar", ["Đồ án", "Do an", "Đ"], "do an"),
            ("title-case-insensitive", ["IMP. weekly", "imp sync", "other"], "imp."),
            ("title-whitespace-collapse", ["a   b", "a b", "ab"], "a  b"),
        ];
        foreach (var (name, titles, needle) in titleCases)
        {
            var folder = new ChatFolder("f1", "F", 0, false) { Rules = FolderRuleSet.Create([new FolderRule { TitleContains = needle }]) };
            var resolver = FolderRuleResolver.Create([folder], me);
            var results = titles.Select(t => (JsonNode?)new JsonObject
            {
                ["title"] = t,
                ["folderId"] = resolver?.Resolve(new ChatSummary { Id = "c", Kind = ChatKind.Group, Topic = t }),
            });
            cases.Add(Case(name, new JsonObject { ["titleContains"] = needle, ["titles"] = Array(titles.Select(t => (JsonNode?)t)) }, new JsonObject { ["results"] = Array(results) }));
        }

        // Kind, member and OR/AND semantics, and folder order ("first folder wins").
        var folders = new List<ChatFolder>
        {
            new("meetings", "Meetings", 0, false) { Rules = FolderRuleSet.Create([new FolderRule { Kind = ChatKind.Meeting }]) },
            new("lan", "Lan", 1, false) { Rules = FolderRuleSet.Create([new FolderRule { MemberId = "LAN-ID" }, new FolderRule { TitleContains = "lan" }]) },
            new("proj", "Projects", 2, false) { Rules = FolderRuleSet.Create([new FolderRule { Kind = ChatKind.Group, TitleContains = "dự án" }]) },
        };
        var multi = FolderRuleResolver.Create(folders, me);
        (string Name, ChatSummary Chat)[] chats =
        [
            ("meeting", new ChatSummary { Id = "1", Kind = ChatKind.Meeting, Topic = "Sprint review" }),
            ("member-case-insensitive", new ChatSummary { Id = "2", Kind = ChatKind.OneOnOne, Members = [new ChatMember("lan-id", "Lan", null), new ChatMember(me, "Me", null)] }),
            ("title-or-rule", new ChatSummary { Id = "3", Kind = ChatKind.Group, Topic = "Plan with LAN" }),
            ("group-and-title", new ChatSummary { Id = "4", Kind = ChatKind.Group, Topic = "DỰ ÁN X" }),
            ("title-but-wrong-kind", new ChatSummary { Id = "5", Kind = ChatKind.OneOnOne, Topic = "dự án" }),
            ("no-match", new ChatSummary { Id = "6", Kind = ChatKind.Group, Topic = "Random" }),
            ("meeting-wins-over-later-folders", new ChatSummary { Id = "7", Kind = ChatKind.Meeting, Topic = "dự án lan" }),
        ];
        var inputFolders = Array(folders.Select(f => (JsonNode?)new JsonObject
        {
            ["id"] = f.Id,
            ["sortOrder"] = f.SortOrder,
            ["rules"] = Array(f.Rules!.Items.Select(r => (JsonNode?)new JsonObject
            {
                ["kind"] = r.Kind?.ToString(),
                ["titleContains"] = r.TitleContains,
                ["memberId"] = r.MemberId,
            })),
        }));
        foreach (var (name, chat) in chats)
        {
            cases.Add(Case(
                "resolve:" + name,
                new JsonObject
                {
                    ["myUserId"] = me,
                    ["folders"] = inputFolders.DeepClone(),
                    ["chat"] = new JsonObject
                    {
                        ["id"] = chat.Id,
                        ["kind"] = chat.Kind.ToString(),
                        ["topic"] = chat.Topic,
                        ["members"] = Array(chat.Members.Select(m => (JsonNode?)new JsonObject { ["userId"] = m.UserId, ["displayName"] = m.DisplayName })),
                    },
                },
                new JsonObject { ["folderId"] = multi!.Resolve(chat) }));
        }

        return cases;
    }

    // ---- read mark policy ------------------------------------------------------------------------------------------

    private static JsonArray ReadMark()
    {
        var cases = new JsonArray();
        foreach (var fg in new[] { false, true })
        {
            foreach (var pinned in new[] { false, true })
            {
                foreach (var unseen in new[] { false, true })
                {
                    cases.Add(Case(
                        string.Create(CultureInfo.InvariantCulture, $"foreground={fg},pinned={pinned},unseen={unseen}"),
                        new JsonObject { ["windowForeground"] = fg, ["pinnedToBottom"] = pinned, ["hasUnseenFromOthers"] = unseen },
                        new JsonObject { ["shouldMarkRead"] = ReadMarkPolicy.ShouldMarkRead(fg, pinned, unseen) }));
                }
            }
        }

        cases.Add(Case("debounce", new JsonObject { ["query"] = "debounceMilliseconds" }, new JsonObject { ["value"] = (long)ReadMarkPolicy.Debounce.TotalMilliseconds }));
        return cases;
    }

    // ---- bottom pin tracker ----------------------------------------------------------------------------------------

    private static JsonArray PinTracker()
    {
        var cases = new JsonArray
        {
            // Each scenario is a list of steps; "expected" lists the action returned by the step and the state after it.
            Scenario("starts-pinned", []),
            Scenario(
                "user-scroll-up-unpins-then-scroll-down-repins",
                [
                    Step.Intent(), Step.Scroll(offset: 100, scrollable: 1000, vertical: -200), Step.Clear(),
                    Step.Intent(), Step.Scroll(offset: 980, scrollable: 1000, vertical: 880),
                ]),
            Scenario("content-growth-while-pinned-scrolls-to-end", [Step.Scroll(offset: 1000, scrollable: 1200, vertical: 0, extent: 200)]),
            Scenario(
                "content-growth-does-not-unpin",
                [
                    Step.Scroll(offset: 800, scrollable: 1000, vertical: 0, extent: 300),
                    Step.Scroll(offset: 1000, scrollable: 1000, vertical: 0, extent: 0, viewport: 0),
                ]),
            Scenario(
                "unpinned-stays-unpinned-on-growth",
                [
                    Step.Intent(), Step.Scroll(offset: 100, scrollable: 1000, vertical: -900), Step.Clear(),
                    Step.Scroll(offset: 100, scrollable: 1500, vertical: 0, extent: 500),
                ]),
            Scenario(
                "unpinned-regains-pin-when-view-reaches-end-without-user",
                [
                    Step.Intent(), Step.Scroll(offset: 100, scrollable: 1000, vertical: -900), Step.Clear(),
                    Step.Scroll(offset: 100, scrollable: 120, vertical: 0, extent: -880),
                ]),
            Scenario("within-tolerance-counts-as-bottom", [Step.Intent(), Step.Scroll(offset: 970, scrollable: 1000, vertical: -10)]),
            Scenario(
                "scrollbar-drag-unpins-and-release-keeps-state",
                [Step.Drag(true), Step.Scroll(offset: 200, scrollable: 1000, vertical: -800), Step.Drag(false)]),
            Scenario(
                "request-end-from-others-follows-only-when-pinned",
                [
                    Step.RequestEnd(false),
                    Step.Intent(), Step.Scroll(offset: 100, scrollable: 1000, vertical: -900), Step.Clear(),
                    Step.RequestEnd(false),
                    Step.RequestEnd(true),
                ]),
            Scenario(
                "jump-to-latest-repins",
                [Step.Intent(), Step.Scroll(offset: 100, scrollable: 1000, vertical: -900), Step.Clear(), Step.Jump()]),
            Scenario(
                "anchor-ignores-scroll-and-restores",
                [Step.Begin(), Step.Scroll(offset: 0, scrollable: 2000, vertical: 0, extent: 1000), Step.RequestEnd(false), Step.End(20)]),
            Scenario("anchor-cancelled-when-nothing-added", [Step.Begin(), Step.End(0), Step.End(5)]),
            Scenario("my-message-cancels-anchor", [Step.Begin(), Step.RequestEnd(true), Step.End(3)]),
            Scenario(
                "reset-clears-state",
                [Step.Intent(), Step.Scroll(offset: 0, scrollable: 1000, vertical: -1000), Step.Begin(), Step.Reset()]),
        };
        return cases;
    }

    private sealed record Step(string Op, double Offset = 0, double Scrollable = 0, double Vertical = 0, double Extent = 0, double Viewport = 0, bool Flag = false, int Rows = 0)
    {
        public static Step Intent() => new("userScrollIntent");

        public static Step Clear() => new("clearUserScrollIntent");

        public static Step Scroll(double offset, double scrollable, double vertical, double extent = 0, double viewport = 0) =>
            new("scroll", offset, scrollable, vertical, extent, viewport);

        public static Step Drag(bool dragging) => new("setDragging", Flag: dragging);

        public static Step RequestEnd(bool fromMe) => new("requestEnd", Flag: fromMe);

        public static Step Jump() => new("jumpToLatest");

        public static Step Begin() => new("beginAnchor");

        public static Step End(int rows) => new("endAnchor", Rows: rows);

        public static Step Reset() => new("reset");

        public JsonObject ToJson()
        {
            var o = new JsonObject { ["op"] = Op };
            switch (Op)
            {
                case "scroll":
                    o["offset"] = Offset;
                    o["scrollableHeight"] = Scrollable;
                    o["verticalChange"] = Vertical;
                    o["extentChange"] = Extent;
                    o["viewportChange"] = Viewport;
                    break;
                case "setDragging":
                    o["dragging"] = Flag;
                    break;
                case "requestEnd":
                    o["fromMe"] = Flag;
                    break;
                case "endAnchor":
                    o["rowsAddedAbove"] = Rows;
                    break;
            }

            return o;
        }
    }

    private static JsonObject Scenario(string name, Step[] steps)
    {
        var tracker = new BottomPinTracker();
        var results = new JsonArray();
        foreach (var s in steps)
        {
            string? action = null;
            bool? restore = null;
            switch (s.Op)
            {
                case "userScrollIntent": tracker.OnUserScrollIntent(); break;
                case "clearUserScrollIntent": tracker.ClearUserScrollIntent(); break;
                case "scroll": action = tracker.OnScroll(s.Offset, s.Scrollable, s.Vertical, s.Extent, s.Viewport).ToString(); break;
                case "setDragging": tracker.SetDragging(s.Flag); break;
                case "requestEnd": action = tracker.RequestEnd(s.Flag).ToString(); break;
                case "jumpToLatest": action = tracker.JumpToLatest().ToString(); break;
                case "beginAnchor": tracker.BeginAnchor(); break;
                case "endAnchor": restore = tracker.EndAnchor(s.Rows); break;
                case "reset": tracker.Reset(); break;
                default: throw new InvalidOperationException(s.Op);
            }

            results.Add(new JsonObject
            {
                ["action"] = action,
                ["restore"] = restore,
                ["isPinned"] = tracker.IsPinned,
                ["isAnchoring"] = tracker.IsAnchoring,
            });
        }

        return Case(
            name,
            new JsonObject { ["bottomTolerance"] = BottomPinTracker.BottomTolerance, ["steps"] = Array(steps.Select(s => (JsonNode?)s.ToJson())) },
            new JsonObject { ["initialPinned"] = true, ["afterEachStep"] = results });
    }

    // ---- reaction summary ------------------------------------------------------------------------------------------

    private static JsonArray Reactions()
    {
        var cases = new JsonArray();
        var t = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        (string Name, MessageReaction[] Reactions, string? Me, (string Id, string Name)[] People)[] inputs =
        [
            ("empty", [], "me", []),
            ("groups-by-emoji-and-marks-mine", [new("👍", "me", null, t), new("👍", "u1", "Lan", t), new("❤️", "u2", null, t)], "me", []),
            ("variation-selector-same-reaction", [new("❤️", "u1", "Lan", t), new("❤", "u2", "Minh", t)], "me", []),
            ("duplicate-user-counts-once", [new("👍", "u1", "Lan", t), new("👍", "U1", "Lan", t)], "me", []),
            ("directory-names-win-over-graph-names", [new("😂", "u1", "Graph Name", t), new("😂", "u2", null, t)], "me", [("u1", "Lan Nguyễn"), ("u2", "Minh Trần")]),
            ("unknown-user", [new("👍", "u9", null, t), new("👍", "u8", "  ", t)], "me", []),
            ("custom-reaction", [new("custom", "u1", "Lan", t, "party_parrot", "https://x/y.png")], "me", []),
            ("me-case-insensitive", [new("🎉", "ME", null, t)], "me", []),
        ];
        foreach (var (name, reactions, me, people) in inputs)
        {
            var dir = new PeopleDirectory();
            foreach (var (id, display) in people)
            {
                dir.Add(id, display);
            }

            var chips = ReactionSummary.Build(reactions, me, dir);
            cases.Add(Case(
                name,
                new JsonObject
                {
                    ["myUserId"] = me,
                    ["people"] = Array(people.Select(p => (JsonNode?)new JsonObject { ["id"] = p.Id, ["name"] = p.Name })),
                    ["reactions"] = Array(reactions.Select(r => (JsonNode?)new JsonObject
                    {
                        ["reactionType"] = r.ReactionType,
                        ["userId"] = r.UserId,
                        ["displayName"] = r.DisplayName,
                        ["reactionName"] = r.ReactionName,
                        ["contentUrl"] = r.ContentUrl,
                    })),
                },
                new JsonObject
                {
                    ["chips"] = Array(chips.Select(c => (JsonNode?)new JsonObject
                    {
                        ["key"] = c.Key,
                        ["emoji"] = c.Emoji,
                        ["reactionType"] = c.ReactionType,
                        ["count"] = c.Count,
                        ["isMine"] = c.IsMine,
                        ["isCustom"] = c.IsCustom,
                        ["contentUrl"] = c.ContentUrl,
                        ["names"] = Array(c.Names.Select(n => (JsonNode?)n)),
                        ["tooltip"] = c.Tooltip,
                        ["accessibleName"] = c.AccessibleName,
                    })),
                    ["unresolvedUserIds"] = Array(ReactionSummary.UnresolvedUserIds(reactions, me, dir).Select(i => (JsonNode?)i)),
                }));
        }

        return cases;
    }

    // ---- file preview policy ---------------------------------------------------------------------------------------

    private static JsonArray FilePreview()
    {
        var cases = new JsonArray();
        (string? Name, string? Mime)[] classify =
        [
            ("photo.PNG", null), ("a.jpg", "image/jpeg"), ("doc.pdf", null), ("report.DOCX", null), ("sheet.xlsx", null), ("slides.pptx", null),
            ("notes.txt", null), ("Program.cs", null), ("data.json", "application/json"), ("page.html", "text/html"), ("noext", "text/plain"),
            ("noext", "text/html"), ("noext", "application/pdf"), ("noext", "image/png"), ("vector.svg", "image/svg+xml"), ("noext", "image/svg+xml"),
            ("archive.zip", "application/zip"), ("movie.mp4", "video/mp4"), (null, null), (string.Empty, "application/json; charset=utf-8"),
            ("noext", "TEXT/PLAIN; charset=utf-8"), ("tài liệu.docx", null), ("a.b.c.md", null),
        ];
        foreach (var (name, mime) in classify)
        {
            var kind = FilePreviewPolicy.Classify(name, mime);
            cases.Add(Case(
                "classify:" + Label(name) + "|" + Label(mime),
                new JsonObject { ["function"] = "classify", ["name"] = name, ["mimeType"] = mime },
                new JsonObject
                {
                    ["kind"] = kind.ToString(),
                    ["maxBytes"] = FilePreviewPolicy.MaxBytes(kind),
                    ["needsPdfConversion"] = FilePreviewPolicy.NeedsPdfConversion(kind),
                }));
        }

        (FilePreviewKind Kind, long Size)[] can =
        [
            (FilePreviewKind.Image, 0), (FilePreviewKind.Image, FilePreviewPolicy.MaxImageBytes), (FilePreviewKind.Image, FilePreviewPolicy.MaxImageBytes + 1),
            (FilePreviewKind.Pdf, FilePreviewPolicy.MaxPdfBytes), (FilePreviewKind.Pdf, FilePreviewPolicy.MaxPdfBytes + 1),
            (FilePreviewKind.Office, FilePreviewPolicy.MaxOfficeBytes + 1), (FilePreviewKind.Text, FilePreviewPolicy.MaxTextBytes),
            (FilePreviewKind.Text, FilePreviewPolicy.MaxTextBytes + 1), (FilePreviewKind.Unsupported, 0),
        ];
        foreach (var (kind, size) in can)
        {
            cases.Add(Case(
                string.Create(CultureInfo.InvariantCulture, $"can-preview:{kind}:{size}"),
                new JsonObject { ["function"] = "canPreview", ["kind"] = kind.ToString(), ["size"] = size },
                new JsonObject { ["result"] = FilePreviewPolicy.CanPreview(kind, size) }));
        }

        string?[] urls =
        [
            "https://contoso.sharepoint.com/:w:/s/team/Abc?e=1", "https://contoso-my.sharepoint.com/personal/lan/Documents/tài liệu.docx",
            "http://contoso.com/a", "ftp://x/y", "https://user:pw@contoso.com/a", "not a url", string.Empty, null,
        ];
        foreach (var url in urls)
        {
            cases.Add(Case(
                "encode-sharing-url:" + Label(url),
                new JsonObject { ["function"] = "encodeSharingUrl", ["url"] = url },
                new JsonObject { ["result"] = FilePreviewPolicy.EncodeSharingUrl(url) }));
        }

        long[] sizes = [-1, 0, 1, 1023, 1024, 1536, 1048576, 1572864, 20L * 1024 * 1024, 1024L * 1024 * 1024, 5L * 1024 * 1024 * 1024 * 1024];
        foreach (var size in sizes)
        {
            cases.Add(Case(
                string.Create(CultureInfo.InvariantCulture, $"format-size:{size}"),
                new JsonObject { ["function"] = "formatSize", ["bytes"] = size },
                new JsonObject { ["result"] = FilePreviewPolicy.FormatSize(size) }));
        }

        return cases;
    }
}
