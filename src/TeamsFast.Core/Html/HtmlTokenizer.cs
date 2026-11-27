using System.Net;
using System.Text;

namespace TeamsFast.Core.Html;

/// <summary>Lightweight HTML element tree produced by <see cref="HtmlTreeParser"/>.</summary>
internal sealed class HtmlNode
{
    public HtmlNode(string? tag, string? text = null)
    {
        Tag = tag;
        Text = text;
    }

    /// <summary>Lower-case tag name, or null for text nodes.</summary>
    public string? Tag { get; }

    /// <summary>Decoded text for text nodes.</summary>
    public string? Text { get; }

    public Dictionary<string, string> Attributes { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<HtmlNode> Children { get; } = [];

    public HtmlNode? Parent { get; set; }

    public string? Attr(string name) => Attributes.TryGetValue(name, out var v) ? v : null;

    public string InnerText()
    {
        var sb = new StringBuilder();
        AppendText(this, sb);
        return sb.ToString();

        static void AppendText(HtmlNode n, StringBuilder sb)
        {
            if (n.Tag is null)
            {
                sb.Append(n.Text);
                return;
            }

            if (n.Tag == "br")
            {
                sb.Append('\n');
            }

            foreach (var c in n.Children)
            {
                AppendText(c, sb);
            }
        }
    }
}

/// <summary>
/// Tolerant, bounded HTML parser. It never executes anything; it only builds a tree that the
/// sanitizer converts into a whitelisted document model. Raw-text elements (script, style, ...) are skipped.
/// </summary>
internal static class HtmlTreeParser
{
    public const int MaxInputLength = 256 * 1024;
    public const int MaxDepth = 48;

    private static readonly HashSet<string> VoidElements = new(StringComparer.Ordinal)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr",
    };

    private static readonly HashSet<string> RawTextElements = new(StringComparer.Ordinal)
    {
        "script", "style", "textarea", "title", "xmp", "noscript", "iframe", "noembed", "noframes", "template",
    };

    public static HtmlNode Parse(string html)
    {
        var root = new HtmlNode("#root");
        if (string.IsNullOrEmpty(html))
        {
            return root;
        }

        if (html.Length > MaxInputLength)
        {
            html = html[..MaxInputLength];
        }

        var current = root;
        var depth = 0;
        var i = 0;
        var text = new StringBuilder();

        void FlushText()
        {
            if (text.Length > 0)
            {
                var node = new HtmlNode(null, WebUtility.HtmlDecode(text.ToString())) { Parent = current };
                current.Children.Add(node);
                text.Clear();
            }
        }

        while (i < html.Length)
        {
            var c = html[i];
            if (c != '<' || i + 1 >= html.Length)
            {
                text.Append(c);
                i++;
                continue;
            }

            var next = html[i + 1];
            if (next == '!')
            {
                FlushText();
                if (string.CompareOrdinal(html, i, "<!--", 0, 4) == 0)
                {
                    var end = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
                    i = end < 0 ? html.Length : end + 3;
                }
                else
                {
                    var end = html.IndexOf('>', i + 2);
                    i = end < 0 ? html.Length : end + 1;
                }

                continue;
            }

            if (next == '/')
            {
                var nameStart = i + 2;
                var nameEnd = ScanName(html, nameStart);
                if (nameEnd == nameStart)
                {
                    text.Append(c);
                    i++;
                    continue;
                }

                FlushText();
                var name = html[nameStart..nameEnd].ToLowerInvariant();
                var close = html.IndexOf('>', nameEnd);
                i = close < 0 ? html.Length : close + 1;

                // Pop to the matching open element, if any.
                for (var n = current; n is not null && n.Tag != "#root"; n = n.Parent)
                {
                    if (n.Tag == name)
                    {
                        for (var p = current; p != n; p = p.Parent!)
                        {
                            depth--;
                        }

                        current = n.Parent!;
                        depth--;
                        break;
                    }
                }

                continue;
            }

            if (!char.IsAsciiLetter(next))
            {
                text.Append(c);
                i++;
                continue;
            }

            FlushText();
            var tagStart = i + 1;
            var tagEnd = ScanName(html, tagStart);
            var tag = html[tagStart..tagEnd].ToLowerInvariant();
            var element = new HtmlNode(tag);
            i = ParseAttributes(html, tagEnd, element, out var selfClosing);

            if (RawTextElements.Contains(tag))
            {
                // Skip content entirely (never rendered).
                var endTag = "</" + tag;
                var end = html.IndexOf(endTag, i, StringComparison.OrdinalIgnoreCase);
                if (end < 0)
                {
                    i = html.Length;
                }
                else
                {
                    var gt = html.IndexOf('>', end);
                    i = gt < 0 ? html.Length : gt + 1;
                }

                continue;
            }

            if (depth >= MaxDepth)
            {
                // Too deep: drop the element but keep parsing its text into the current node.
                continue;
            }

            element.Parent = current;
            current.Children.Add(element);
            if (!selfClosing && !VoidElements.Contains(tag))
            {
                current = element;
                depth++;
            }
        }

        FlushText();
        return root;
    }

    private static int ScanName(string s, int start)
    {
        var i = start;
        while (i < s.Length && (char.IsAsciiLetterOrDigit(s[i]) || s[i] == '-' || s[i] == ':' || s[i] == '_'))
        {
            i++;
        }

        return i;
    }

    private static int ParseAttributes(string s, int i, HtmlNode element, out bool selfClosing)
    {
        selfClosing = false;
        while (i < s.Length)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i]))
            {
                i++;
            }

            if (i >= s.Length)
            {
                return i;
            }

            if (s[i] == '>')
            {
                return i + 1;
            }

            if (s[i] == '/')
            {
                selfClosing = true;
                i++;
                continue;
            }

            var nameStart = i;
            while (i < s.Length && !char.IsWhiteSpace(s[i]) && s[i] != '=' && s[i] != '>' && s[i] != '/')
            {
                i++;
            }

            var name = s[nameStart..i];
            while (i < s.Length && char.IsWhiteSpace(s[i]))
            {
                i++;
            }

            var value = string.Empty;
            if (i < s.Length && s[i] == '=')
            {
                i++;
                while (i < s.Length && char.IsWhiteSpace(s[i]))
                {
                    i++;
                }

                if (i < s.Length && (s[i] == '"' || s[i] == '\''))
                {
                    var quote = s[i];
                    var end = s.IndexOf(quote, i + 1);
                    if (end < 0)
                    {
                        end = s.Length;
                    }

                    value = s[(i + 1)..end];
                    i = Math.Min(end + 1, s.Length);
                }
                else
                {
                    var vs = i;
                    while (i < s.Length && !char.IsWhiteSpace(s[i]) && s[i] != '>')
                    {
                        i++;
                    }

                    value = s[vs..i];
                }
            }

            if (name.Length > 0 && element.Attributes.Count < 32)
            {
                element.Attributes[name] = WebUtility.HtmlDecode(value);
            }
            else if (name.Length == 0)
            {
                i++;
            }
        }

        return i;
    }
}
