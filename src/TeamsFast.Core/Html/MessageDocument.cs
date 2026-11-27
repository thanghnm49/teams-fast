using System.Text;
using System.Text.RegularExpressions;

namespace TeamsFast.Core.Html;

[Flags]
public enum TextStyle
{
    None = 0,
    Bold = 1,
    Italic = 2,
    Underline = 4,
    Strike = 8,
    Code = 16,
}

public abstract record MessageInline;

public sealed record TextInline(string Text, TextStyle Style) : MessageInline;

public sealed record LinkInline(string Text, Uri Target, TextStyle Style) : MessageInline;

public sealed record MentionInline(int Id, string Text) : MessageInline;

public sealed record LineBreakInline : MessageInline
{
    public static readonly LineBreakInline Instance = new();
}

/// <summary>Image reference. <see cref="RequiresAuthentication"/> is true for Graph hosted content.</summary>
public sealed record ImageInline(Uri Source, string? Alt, int? Width, int? Height, bool RequiresAuthentication) : MessageInline;

public abstract record MessageBlock;

public sealed record ParagraphBlock(IReadOnlyList<MessageInline> Inlines) : MessageBlock;

public sealed record HeadingBlock(int Level, IReadOnlyList<MessageInline> Inlines) : MessageBlock;

public sealed record QuoteBlock(IReadOnlyList<MessageBlock> Blocks) : MessageBlock;

public sealed record CodeBlock(string Text) : MessageBlock;

public sealed record ListBlock(bool Ordered, IReadOnlyList<IReadOnlyList<MessageBlock>> Items) : MessageBlock;

public sealed record TableBlock(IReadOnlyList<IReadOnlyList<IReadOnlyList<MessageInline>>> Rows) : MessageBlock;

public sealed record RuleBlock : MessageBlock;

/// <summary>Placeholder for <c>&lt;attachment id="..."&gt;</c>; resolved against chatMessage.attachments by the renderer.</summary>
public sealed record AttachmentRefBlock(string AttachmentId) : MessageBlock;

/// <summary>Sanitized, renderer-agnostic message body. Contains only whitelisted constructs.</summary>
public sealed record MessageDocument(IReadOnlyList<MessageBlock> Blocks)
{
    public static readonly MessageDocument Empty = new([]);

    public string ToPlainText()
    {
        var sb = new StringBuilder();
        foreach (var b in Blocks)
        {
            AppendBlock(sb, b);
        }

        return CollapseBlankLines(sb.ToString()).Trim();
    }

    private static void AppendBlock(StringBuilder sb, MessageBlock block)
    {
        switch (block)
        {
            case ParagraphBlock p:
                AppendInlines(sb, p.Inlines);
                sb.Append('\n');
                break;
            case HeadingBlock h:
                AppendInlines(sb, h.Inlines);
                sb.Append('\n');
                break;
            case QuoteBlock q:
                foreach (var inner in q.Blocks)
                {
                    sb.Append("> ");
                    AppendBlock(sb, inner);
                }

                break;
            case CodeBlock c:
                sb.Append(c.Text).Append('\n');
                break;
            case ListBlock l:
                var n = 1;
                foreach (var item in l.Items)
                {
                    sb.Append(l.Ordered ? $"{n++}. " : "• ");
                    foreach (var inner in item)
                    {
                        AppendBlock(sb, inner);
                    }
                }

                break;
            case TableBlock t:
                foreach (var row in t.Rows)
                {
                    sb.AppendJoin(" | ", row.Select(cell =>
                    {
                        var cs = new StringBuilder();
                        AppendInlines(cs, cell);
                        return cs.ToString();
                    }));
                    sb.Append('\n');
                }

                break;
            case RuleBlock:
                sb.Append("—\n");
                break;
            case AttachmentRefBlock:
                break;
        }
    }

    private static void AppendInlines(StringBuilder sb, IReadOnlyList<MessageInline> inlines)
    {
        foreach (var i in inlines)
        {
            switch (i)
            {
                case TextInline t: sb.Append(t.Text); break;
                case LinkInline l: sb.Append(l.Text); break;
                case MentionInline m: sb.Append('@').Append(m.Text); break;
                case LineBreakInline: sb.Append('\n'); break;
                case ImageInline img: sb.Append(string.IsNullOrWhiteSpace(img.Alt) ? "[image]" : $"[{img.Alt}]"); break;
            }
        }
    }

    private static string CollapseBlankLines(string s) => Regex.Replace(s, "\n{3,}", "\n\n");
}
