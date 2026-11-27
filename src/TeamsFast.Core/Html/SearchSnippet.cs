using System.Text;

namespace TeamsFast.Core.Html;

/// <summary>
/// Parses the <c>summary</c> of a Microsoft Search hit into plain text runs. Graph marks matched terms with
/// <c>&lt;c0&gt;…&lt;/c0&gt;</c> (c1, c2… for further terms) and truncation with <c>&lt;ddd/&gt;</c>.
/// Highlighted runs are returned with <see cref="TextStyle.Bold"/>; every other tag is dropped and only its text kept,
/// so the snippet is never rendered as HTML. Uses the same bounded parser as <see cref="MessageSanitizer"/>.
/// </summary>
public static class SearchSnippet
{
    public const int MaxLength = 600;

    public static IReadOnlyList<TextInline> Parse(string? summary)
    {
        if (string.IsNullOrWhiteSpace(summary))
        {
            return [];
        }

        var root = HtmlTreeParser.Parse(summary.Length > 8 * 1024 ? summary[..(8 * 1024)] : summary);
        var runs = new List<TextInline>();
        var length = 0;
        var sb = new StringBuilder();
        var current = TextStyle.None;
        Walk(root, highlighted: false);
        Flush();
        Trim(runs);
        return runs;

        void Walk(HtmlNode node, bool highlighted)
        {
            foreach (var child in node.Children)
            {
                if (length >= MaxLength)
                {
                    return;
                }

                if (child.Tag is null)
                {
                    Append(child.Text ?? string.Empty, highlighted ? TextStyle.Bold : TextStyle.None);
                }
                else if (child.Tag == "ddd")
                {
                    Append(" … ", TextStyle.None);
                }
                else if (child.Tag == "br")
                {
                    Append(" ", TextStyle.None);
                }
                else
                {
                    Walk(child, highlighted || IsHighlightTag(child.Tag));
                }
            }
        }

        void Append(string text, TextStyle style)
        {
            if (text.Length == 0)
            {
                return;
            }

            if (style != current)
            {
                Flush();
                current = style;
            }

            foreach (var ch in text)
            {
                if (length >= MaxLength)
                {
                    break;
                }

                // Collapse whitespace runs (snippets often contain newlines from the message body).
                var c = char.IsWhiteSpace(ch) ? ' ' : ch;
                if (c == ' ' && (EndsWithSpace() || length == 0))
                {
                    continue;
                }

                if (char.IsControl(c))
                {
                    continue;
                }

                sb.Append(c);
                length++;
            }
        }

        bool EndsWithSpace() =>
            sb.Length > 0 ? sb[^1] == ' ' : runs.Count > 0 && runs[^1].Text.EndsWith(' ');

        void Flush()
        {
            if (sb.Length > 0)
            {
                runs.Add(new TextInline(sb.ToString(), current));
                sb.Clear();
            }
        }
    }

    /// <summary>The snippet as plain text (no markers), e.g. for accessibility names.</summary>
    public static string ToPlainText(IReadOnlyList<TextInline> runs) => string.Concat(runs.Select(r => r.Text));

    /// <summary>Graph uses c0, c1, … for the matched terms.</summary>
    internal static bool IsHighlightTag(string tag) =>
        tag.Length >= 2 && tag[0] == 'c' && tag.AsSpan(1).IndexOfAnyExceptInRange('0', '9') < 0;

    private static void Trim(List<TextInline> runs)
    {
        if (runs.Count == 0)
        {
            return;
        }

        if (runs[^1].Text.EndsWith(' '))
        {
            var last = runs[^1].Text.TrimEnd();
            if (last.Length == 0)
            {
                runs.RemoveAt(runs.Count - 1);
            }
            else
            {
                runs[^1] = runs[^1] with { Text = last };
            }
        }
    }
}
