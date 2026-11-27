using System.Text;

namespace TeamsFast.Core.Html;

/// <summary>
/// Converts Teams message HTML into a <see cref="MessageDocument"/> using a strict whitelist.
/// Scripts, styles, frames, forms, embedded objects, event handlers and unsafe URLs are discarded.
/// </summary>
public static class MessageSanitizer
{
    private static readonly HashSet<string> DroppedElements = new(StringComparer.Ordinal)
    {
        "script", "style", "iframe", "frame", "frameset", "object", "embed", "applet", "form", "input", "button",
        "select", "option", "textarea", "svg", "math", "template", "noscript", "head", "title", "meta", "link", "base",
        "video", "audio", "source", "track", "canvas", "map", "area", "dialog", "portal", "systemeventmessage",
    };

    private static readonly HashSet<string> BlockElements = new(StringComparer.Ordinal)
    {
        "p", "div", "section", "article", "header", "footer", "main", "aside", "nav", "figure", "figcaption",
        "address", "center", "dl", "dt", "dd", "details", "summary", "body", "html",
    };

    public static MessageDocument Sanitize(string? content, string? contentType)
    {
        if (string.IsNullOrEmpty(content))
        {
            return MessageDocument.Empty;
        }

        if (!string.Equals(contentType, "html", StringComparison.OrdinalIgnoreCase))
        {
            return FromPlainText(content);
        }

        var root = HtmlTreeParser.Parse(content);
        var builder = new BlockBuilder();
        Walk(root.Children, TextStyle.None, builder, preformatted: false);
        builder.Flush();
        return new MessageDocument(builder.Blocks);
    }

    public static string ToPlainText(string? content, string? contentType) =>
        Sanitize(content, contentType).ToPlainText();

    public static MessageDocument FromPlainText(string text)
    {
        var blocks = new List<MessageBlock>();
        foreach (var para in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split("\n\n"))
        {
            var inlines = new List<MessageInline>();
            var lines = para.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (i > 0)
                {
                    inlines.Add(LineBreakInline.Instance);
                }

                AddAutoLinkedText(inlines, lines[i], TextStyle.None);
            }

            if (inlines.Count > 0)
            {
                blocks.Add(new ParagraphBlock(inlines));
            }
        }

        return new MessageDocument(blocks);
    }

    private sealed class BlockBuilder
    {
        public List<MessageBlock> Blocks { get; } = [];

        public List<MessageInline> Inlines { get; private set; } = [];

        public void Flush()
        {
            var trimmed = TrimInlines(Inlines);
            if (trimmed.Count > 0)
            {
                Blocks.Add(new ParagraphBlock(trimmed));
            }

            Inlines = [];
        }

        public List<MessageInline> TakeInlines()
        {
            var r = TrimInlines(Inlines);
            Inlines = [];
            return r;
        }

        public void AddText(string text, TextStyle style, bool preformatted)
        {
            if (!preformatted)
            {
                text = CollapseWhitespace(text);
                if (text.Length == 0)
                {
                    return;
                }

                // Avoid leading spaces at the start of a paragraph or after a line break.
                if (text[0] == ' ' && (Inlines.Count == 0 || Inlines[^1] is LineBreakInline
                    || (Inlines[^1] is TextInline prev && prev.Text.EndsWith(' '))))
                {
                    text = text.TrimStart();
                    if (text.Length == 0)
                    {
                        return;
                    }
                }
            }

            AddAutoLinkedText(Inlines, text, style);
        }
    }

    private static void Walk(List<HtmlNode> nodes, TextStyle style, BlockBuilder b, bool preformatted)
    {
        foreach (var node in nodes)
        {
            if (node.Tag is null)
            {
                b.AddText(node.Text ?? string.Empty, style, preformatted);
                continue;
            }

            var tag = node.Tag;
            if (DroppedElements.Contains(tag))
            {
                continue;
            }

            switch (tag)
            {
                case "br":
                    b.Inlines.Add(LineBreakInline.Instance);
                    break;
                case "b" or "strong":
                    Walk(node.Children, style | TextStyle.Bold, b, preformatted);
                    break;
                case "i" or "em" or "cite" or "dfn":
                    Walk(node.Children, style | TextStyle.Italic, b, preformatted);
                    break;
                case "u" or "ins":
                    Walk(node.Children, style | TextStyle.Underline, b, preformatted);
                    break;
                case "s" or "strike" or "del":
                    Walk(node.Children, style | TextStyle.Strike, b, preformatted);
                    break;
                case "code" or "kbd" or "samp" or "tt":
                    Walk(node.Children, style | TextStyle.Code, b, preformatted);
                    break;
                case "a":
                    {
                        var text = CollapseWhitespace(node.InnerText()).Trim();
                        if (UrlPolicy.TryGetSafeLink(node.Attr("href"), out var uri))
                        {
                            b.Inlines.Add(new LinkInline(text.Length > 0 ? text : uri.ToString(), uri, style));
                        }
                        else
                        {
                            Walk(node.Children, style, b, preformatted);
                        }

                        break;
                    }

                case "at":
                    {
                        _ = int.TryParse(node.Attr("id"), out var id);
                        var text = CollapseWhitespace(node.InnerText()).Trim();
                        if (text.Length > 0)
                        {
                            b.Inlines.Add(new MentionInline(id, text));
                        }

                        break;
                    }

                case "emoji":
                    {
                        var alt = node.Attr("alt");
                        if (!string.IsNullOrEmpty(alt))
                        {
                            b.Inlines.Add(new TextInline(alt, style));
                        }
                        else
                        {
                            Walk(node.Children, style, b, preformatted);
                        }

                        break;
                    }

                case "img":
                    {
                        var alt = node.Attr("alt");
                        if (UrlPolicy.TryGetImageSource(node.Attr("src"), out var src, out var needsAuth))
                        {
                            b.Inlines.Add(new ImageInline(src, alt, ParseDim(node.Attr("width")), ParseDim(node.Attr("height")), needsAuth));
                        }
                        else if (!string.IsNullOrWhiteSpace(alt))
                        {
                            b.Inlines.Add(new TextInline(alt, style));
                        }

                        break;
                    }

                case "h1" or "h2" or "h3" or "h4" or "h5" or "h6":
                    {
                        b.Flush();
                        Walk(node.Children, style, b, preformatted);
                        var inl = b.TakeInlines();
                        if (inl.Count > 0)
                        {
                            b.Blocks.Add(new HeadingBlock(tag[1] - '0', inl));
                        }

                        break;
                    }

                case "blockquote":
                    {
                        b.Flush();
                        var inner = new BlockBuilder();
                        Walk(node.Children, style, inner, preformatted);
                        inner.Flush();
                        if (inner.Blocks.Count > 0)
                        {
                            b.Blocks.Add(new QuoteBlock(inner.Blocks));
                        }

                        break;
                    }

                case "pre":
                    {
                        b.Flush();
                        var code = node.InnerText().Replace("\r\n", "\n", StringComparison.Ordinal).Trim('\n');
                        if (code.Length > 0)
                        {
                            b.Blocks.Add(new CodeBlock(code));
                        }

                        break;
                    }

                case "ul" or "ol":
                    {
                        b.Flush();
                        var items = new List<IReadOnlyList<MessageBlock>>();
                        foreach (var li in node.Children)
                        {
                            var inner = new BlockBuilder();
                            Walk(li.Tag == "li" ? li.Children : [li], style, inner, preformatted);
                            inner.Flush();
                            if (inner.Blocks.Count > 0)
                            {
                                items.Add(inner.Blocks);
                            }
                        }

                        if (items.Count > 0)
                        {
                            b.Blocks.Add(new ListBlock(tag == "ol", items));
                        }

                        break;
                    }

                case "table":
                    {
                        b.Flush();
                        var rows = new List<IReadOnlyList<IReadOnlyList<MessageInline>>>();
                        CollectRows(node, style, rows);
                        if (rows.Count > 0)
                        {
                            b.Blocks.Add(new TableBlock(rows));
                        }

                        break;
                    }

                case "hr":
                    b.Flush();
                    b.Blocks.Add(new RuleBlock());
                    break;
                case "attachment":
                    {
                        b.Flush();
                        var id = node.Attr("id");
                        if (!string.IsNullOrWhiteSpace(id))
                        {
                            b.Blocks.Add(new AttachmentRefBlock(id));
                        }

                        break;
                    }

                case "li":
                    b.Flush();
                    Walk(node.Children, style, b, preformatted);
                    b.Flush();
                    break;
                default:
                    if (BlockElements.Contains(tag))
                    {
                        b.Flush();
                        Walk(node.Children, style, b, preformatted);
                        b.Flush();
                    }
                    else
                    {
                        // span, font, unknown inline tags: unwrap, keep text.
                        Walk(node.Children, style, b, preformatted);
                    }

                    break;
            }
        }
    }

    private static void CollectRows(HtmlNode node, TextStyle style, List<IReadOnlyList<IReadOnlyList<MessageInline>>> rows)
    {
        foreach (var child in node.Children)
        {
            if (child.Tag == "tr")
            {
                var cells = new List<IReadOnlyList<MessageInline>>();
                foreach (var cell in child.Children.Where(c => c.Tag is "td" or "th"))
                {
                    var inner = new BlockBuilder();
                    Walk(cell.Children, cell.Tag == "th" ? style | TextStyle.Bold : style, inner, false);
                    inner.Flush();
                    var inl = new List<MessageInline>();
                    foreach (var blk in inner.Blocks.OfType<ParagraphBlock>())
                    {
                        if (inl.Count > 0)
                        {
                            inl.Add(LineBreakInline.Instance);
                        }

                        inl.AddRange(blk.Inlines);
                    }

                    cells.Add(inl);
                }

                if (cells.Count > 0 && rows.Count < 200)
                {
                    rows.Add(cells);
                }
            }
            else if (child.Tag is "thead" or "tbody" or "tfoot")
            {
                CollectRows(child, style, rows);
            }
        }
    }

    private static int? ParseDim(string? v) =>
        int.TryParse(v?.Replace("px", string.Empty, StringComparison.OrdinalIgnoreCase), out var n) && n > 0 && n < 10000 ? n : null;

    private static string CollapseWhitespace(string s)
    {
        var sb = new StringBuilder(s.Length);
        var ws = false;
        foreach (var ch in s)
        {
            if (char.IsWhiteSpace(ch) && ch != ' ')
            {
                if (!ws)
                {
                    sb.Append(' ');
                }

                ws = true;
            }
            else
            {
                sb.Append(ch);
                ws = false;
            }
        }

        return sb.ToString();
    }

    private static List<MessageInline> TrimInlines(List<MessageInline> inlines)
    {
        var start = 0;
        var end = inlines.Count;
        while (start < end && IsBlank(inlines[start]))
        {
            start++;
        }

        while (end > start && IsBlank(inlines[end - 1]))
        {
            end--;
        }

        var result = inlines.GetRange(start, end - start);
        if (result.Count > 0 && result[^1] is TextInline last)
        {
            result[^1] = last with { Text = last.Text.TrimEnd() };
        }

        return result;

        static bool IsBlank(MessageInline i) =>
            i is LineBreakInline || (i is TextInline t && string.IsNullOrWhiteSpace(t.Text));
    }

    private static void AddAutoLinkedText(List<MessageInline> inlines, string text, TextStyle style)
    {
        var pos = 0;
        foreach (var match in UrlPolicy.FindUrls(text))
        {
            if (match.Index > pos)
            {
                inlines.Add(new TextInline(text[pos..match.Index], style));
            }

            inlines.Add(new LinkInline(match.Text, match.Uri, style));
            pos = match.Index + match.Text.Length;
        }

        if (pos < text.Length)
        {
            inlines.Add(new TextInline(text[pos..], style));
        }
    }
}
