using TeamsFast.Core.Configuration;
using TeamsFast.Core.Html;
using TeamsFast.Core.Models;

namespace TeamsFast.Tests;

public class ConfigTests
{
    private static Dictionary<string, string> Valid() => new()
    {
        ["AZURE_CLIENT_ID"] = "11111111-2222-3333-4444-555555555555",
        ["AZURE_TENANT_ID"] = "contoso.onmicrosoft.com",
    };

    [Fact]
    public void Valid_config_uses_defaults()
    {
        var c = AppConfigLoader.FromValues(Valid());
        Assert.Equal("http://localhost", c.RedirectUri);
        Assert.Contains("Chat.ReadWrite", c.Scopes);
        Assert.False(c.UseBroker);
        Assert.True(c.OfflineCache);
    }

    [Theory]
    [InlineData("common")]
    [InlineData("organizations")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("")]
    [InlineData("not a domain")]
    public void Rejects_non_single_tenant_authorities(string tenant)
    {
        var v = Valid();
        v["AZURE_TENANT_ID"] = tenant;
        Assert.Throws<ConfigurationException>(() => AppConfigLoader.FromValues(v));
    }

    [Theory]
    [InlineData("https://example.com/callback")]
    [InlineData("http://evil.example.com")]
    [InlineData("ms-appx-web://x")]
    public void Rejects_non_loopback_redirects(string redirect)
    {
        var v = Valid();
        v["AZURE_REDIRECT_URI"] = redirect;
        Assert.Throws<ConfigurationException>(() => AppConfigLoader.FromValues(v));
    }

    [Fact]
    public void Parses_scopes_and_strips_reserved_ones()
    {
        var v = Valid();
        v["GRAPH_SCOPES"] = "User.Read, Chat.Read offline_access openid  Presence.Read.All";
        var c = AppConfigLoader.FromValues(v);
        Assert.Equal(["User.Read", "Chat.Read", "Presence.Read.All"], c.Scopes);
    }

    [Fact]
    public void Rejects_default_scope()
    {
        var v = Valid();
        v["GRAPH_SCOPES"] = "https://graph.microsoft.com/.default";
        Assert.Throws<ConfigurationException>(() => AppConfigLoader.FromValues(v));
    }

    [Fact]
    public void DotEnv_handles_quotes_comments_and_export()
    {
        var parsed = DotEnv.Parse("# comment\nexport A=1\nB=\"two words\"\nC='x#y'\nD=val # trailing\n\nbad line\n").ToDictionary();
        Assert.Equal("1", parsed["A"]);
        Assert.Equal("two words", parsed["B"]);
        Assert.Equal("x#y", parsed["C"]);
        Assert.Equal("val", parsed["D"]);
        Assert.Equal(4, parsed.Count);
    }

    [Fact]
    public void Embedded_content_alone_is_valid()
    {
        var c = AppConfigLoader.Load([], new Dictionary<string, string?>(), "AZURE_CLIENT_ID=11111111-2222-3333-4444-555555555555\nAZURE_TENANT_ID=a.onmicrosoft.com\n");
        Assert.Equal("a.onmicrosoft.com", c.TenantId);
    }

    [Fact]
    public void File_overrides_embedded_and_environment_overrides_both()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(dir.FullName, ".env");
            File.WriteAllText(file, "AZURE_TENANT_ID=file.onmicrosoft.com\n");
            const string embedded = "AZURE_CLIENT_ID=11111111-2222-3333-4444-555555555555\nAZURE_TENANT_ID=embedded.onmicrosoft.com\n";
            var withFile = AppConfigLoader.Load([file], new Dictionary<string, string?>(), embedded);
            Assert.Equal("file.onmicrosoft.com", withFile.TenantId);
            var withEnv = AppConfigLoader.Load([file], new Dictionary<string, string?> { ["AZURE_TENANT_ID"] = "env.onmicrosoft.com" }, embedded);
            Assert.Equal("env.onmicrosoft.com", withEnv.TenantId);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void Environment_overrides_files()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(dir.FullName, ".env");
            File.WriteAllText(file, "AZURE_CLIENT_ID=11111111-2222-3333-4444-555555555555\nAZURE_TENANT_ID=a.onmicrosoft.com\n");
            var c = AppConfigLoader.Load([file], new Dictionary<string, string?> { ["AZURE_TENANT_ID"] = "b.onmicrosoft.com", ["PATH"] = "x" });
            Assert.Equal("b.onmicrosoft.com", c.TenantId);
        }
        finally
        {
            dir.Delete(true);
        }
    }
}

public class SanitizerTests
{
    private static string Plain(string html) => MessageSanitizer.ToPlainText(html, "html");

    [Fact]
    public void Removes_scripts_styles_and_iframes_with_content()
    {
        var doc = MessageSanitizer.Sanitize("<p>Hi<script>alert(1)</script><style>p{}</style><iframe src='https://x'>frame</iframe></p>", "html");
        Assert.Equal("Hi", doc.ToPlainText());
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("JaVaScRiPt:alert(1)")]
    [InlineData("data:text/html,<script>")]
    [InlineData("vbscript:x")]
    [InlineData("file:///c:/windows")]
    [InlineData("/relative")]
    [InlineData("https://user:pass@example.com")]
    public void Unsafe_links_become_plain_text(string href)
    {
        var doc = MessageSanitizer.Sanitize($"<a href=\"{href}\">click</a>", "html");
        var p = Assert.IsType<ParagraphBlock>(Assert.Single(doc.Blocks));
        Assert.DoesNotContain(p.Inlines, i => i is LinkInline);
        Assert.Equal("click", doc.ToPlainText());
    }

    [Fact]
    public void Safe_links_are_kept()
    {
        var doc = MessageSanitizer.Sanitize("<a href=\"https://contoso.com/a?b=1&amp;c=2\" onclick=\"evil()\">site</a>", "html");
        var link = Assert.IsType<LinkInline>(Assert.Single(Assert.IsType<ParagraphBlock>(Assert.Single(doc.Blocks)).Inlines));
        Assert.Equal("https://contoso.com/a?b=1&c=2", link.Target.AbsoluteUri);
        Assert.Equal("site", link.Text);
    }

    [Fact]
    public void Images_only_https_and_graph_marked_for_auth()
    {
        var doc = MessageSanitizer.Sanitize(
            "<img src=\"https://graph.microsoft.com/v1.0/chats/1/messages/2/hostedContents/3/$value\" alt=\"pic\"><img src=\"http://insecure/x.png\" alt=\"insecure\"><img src=\"data:image/png;base64,AAA\">", "html");
        var inlines = Assert.IsType<ParagraphBlock>(Assert.Single(doc.Blocks)).Inlines;
        var img = Assert.IsType<ImageInline>(inlines[0]);
        Assert.True(img.RequiresAuthentication);
        Assert.Equal("insecure", Assert.IsType<TextInline>(inlines[1]).Text);
        Assert.Equal(2, inlines.Count);
    }

    [Fact]
    public void Parses_teams_mentions_and_emoji()
    {
        var doc = MessageSanitizer.Sanitize("<p>Hello <at id=\"0\">Nguyễn Văn A</at> <emoji id=\"smile\" alt=\"🙂\" title=\"Smile\"></emoji></p>", "html");
        var inlines = Assert.IsType<ParagraphBlock>(Assert.Single(doc.Blocks)).Inlines;
        var mention = Assert.Single(inlines.OfType<MentionInline>());
        Assert.Equal("Nguyễn Văn A", mention.Text);
        Assert.Contains(inlines.OfType<TextInline>(), t => t.Text == "🙂");
    }

    [Fact]
    public void Preserves_vietnamese_and_decodes_entities()
    {
        Assert.Equal("Tiếng Việt có dấu & <ok> \"quoted\"", Plain("<div>Tiếng Việt có dấu &amp; &lt;ok&gt; &quot;quoted&quot;</div>"));
    }

    [Fact]
    public void Handles_formatting_lists_quotes_code_and_tables()
    {
        var doc = MessageSanitizer.Sanitize(
            "<p><b>bold</b> <i>it</i> <s>gone</s> <code>x</code></p><ul><li>one</li><li>two</li></ul><blockquote><p>quoted</p></blockquote><pre>a\n  b</pre><table><tr><th>H</th></tr><tr><td>C</td></tr></table><attachment id=\"abc\"></attachment>", "html");
        Assert.IsType<ParagraphBlock>(doc.Blocks[0]);
        var list = Assert.IsType<ListBlock>(doc.Blocks[1]);
        Assert.Equal(2, list.Items.Count);
        Assert.IsType<QuoteBlock>(doc.Blocks[2]);
        Assert.Equal("a\n  b", Assert.IsType<CodeBlock>(doc.Blocks[3]).Text);
        Assert.Equal(2, Assert.IsType<TableBlock>(doc.Blocks[4]).Rows.Count);
        Assert.Equal("abc", Assert.IsType<AttachmentRefBlock>(doc.Blocks[5]).AttachmentId);
        var bold = Assert.IsType<TextInline>(((ParagraphBlock)doc.Blocks[0]).Inlines[0]);
        Assert.True(bold.Style.HasFlag(TextStyle.Bold));
    }

    [Fact]
    public void Malformed_and_deeply_nested_html_is_bounded()
    {
        var deep = string.Concat(Enumerable.Repeat("<div><span>", 500)) + "x";
        var doc = MessageSanitizer.Sanitize(deep + "<p unclosed <b>bold", "html");
        Assert.Contains("x", doc.ToPlainText(), StringComparison.Ordinal);
        Assert.Equal("<", Plain("<"));
        Assert.Equal("a < b", Plain("a < b"));
    }

    [Fact]
    public void Plain_text_bodies_are_not_parsed_as_html()
    {
        var doc = MessageSanitizer.Sanitize("<b>not bold</b>\nline2 https://contoso.com", "text");
        Assert.Contains("<b>not bold</b>", doc.ToPlainText(), StringComparison.Ordinal);
        Assert.Contains(((ParagraphBlock)doc.Blocks[0]).Inlines, i => i is LinkInline);
    }

    [Fact]
    public void Filename_sanitization_blocks_traversal_and_reserved_names()
    {
        Assert.Equal("evil.exe", UrlPolicy.SanitizeFileName("..\\..\\Windows\\evil.exe"));
        Assert.Equal("_CON.txt", UrlPolicy.SanitizeFileName("CON.txt"));
        Assert.Equal("a_b.txt", UrlPolicy.SanitizeFileName("a:b.txt"));
    }
}

public class OutgoingMessageTests
{
    [Fact]
    public void Encodes_html_and_converts_newlines()
    {
        var m = OutgoingMessageBuilder.Build("<script>x</script>\nline & more");
        Assert.Equal("<p>&lt;script&gt;x&lt;/script&gt;<br>line &amp; more</p>", m.Html);
        Assert.Empty(m.Mentions);
    }

    [Fact]
    public void Builds_mentions_with_sequential_ids()
    {
        var text = "Hi @Lan Anh and @Bob!";
        var m = OutgoingMessageBuilder.Build(text,
        [
            new ComposerMention(text.IndexOf("@Bob", StringComparison.Ordinal), 4, "u2", "Bob"),
            new ComposerMention(3, 8, "u1", "Lan Anh"),
        ]);
        Assert.Equal("<p>Hi <at id=\"0\">Lan Anh</at> and <at id=\"1\">Bob</at>!</p>", m.Html);
        Assert.Equal("u1", m.Mentions[0].UserId);
        Assert.Equal(1, m.Mentions[1].Id);
    }

    [Fact]
    public void Autolinks_urls_and_adds_reply_quote()
    {
        var m = OutgoingMessageBuilder.Build("see https://contoso.com/x?a=1&b=2.", reply: new ReplyQuote("m1", "Ana", "orig <text>"));
        Assert.StartsWith("<blockquote><strong>Ana</strong><br>orig &lt;text&gt;</blockquote>", m.Html, StringComparison.Ordinal);
        Assert.Contains("<a href=\"https://contoso.com/x?a=1&amp;b=2\">https://contoso.com/x?a=1&amp;b=2</a>.", m.Html, StringComparison.Ordinal);
    }

    [Fact]
    public void Round_trips_through_sanitizer()
    {
        var text = "Xin chào 👋 <b>";
        var m = OutgoingMessageBuilder.Build(text);
        Assert.Equal(text, MessageSanitizer.ToPlainText(m.Html, "html"));
    }
}

public class ModelTests
{
    [Fact]
    public void Unread_requires_newer_message_from_someone_else()
    {
        var t = DateTimeOffset.UtcNow;
        var chat = new ChatSummary { Id = "c", LastMessageAt = t, LastReadAt = t.AddMinutes(-1), LastMessageFromId = "other" };
        Assert.True(chat.IsUnread("me"));
        Assert.False((chat with { LastMessageFromId = "ME" }).IsUnread("me"));
        Assert.False((chat with { LastReadAt = t }).IsUnread("me"));
    }

    [Fact]
    public void Display_title_falls_back_to_members()
    {
        var chat = new ChatSummary
        {
            Id = "c",
            Kind = ChatKind.Group,
            Members = [new("me", "Me", null), new("a", "An", null), new("b", "Bình", null)],
        };
        Assert.Equal("An, Bình", chat.DisplayTitle("me"));
        Assert.Equal("Topic", (chat with { Topic = "Topic" }).DisplayTitle("me"));
    }

    [Fact]
    public void Account_key_is_stable_and_opaque()
    {
        var a = new AccountInfo("oid.tid", "tid", "oid", "user@contoso.com", null);
        Assert.Equal(32, a.AccountKey.Length);
        Assert.DoesNotContain("oid", a.AccountKey, StringComparison.Ordinal);
        Assert.Equal(a.AccountKey, new AccountInfo("oid.tid", "x", "y", "z", null).AccountKey);
    }
}
