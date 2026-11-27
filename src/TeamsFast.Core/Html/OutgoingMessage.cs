using System.Net;
using System.Text;

namespace TeamsFast.Core.Html;

/// <summary>A user mention inside composer text: the exact text span <c>@{DisplayName}</c> starting at <see cref="Start"/>.</summary>
public sealed record ComposerMention(int Start, int Length, string UserId, string DisplayName);

/// <summary>Reference to a message being replied to (rendered as a quote; see GRAPH_API_MATRIX.md for the limitation).</summary>
public sealed record ReplyQuote(string MessageId, string SenderName, string PreviewText);

public sealed record OutgoingMention(int Id, string MentionText, string UserId, string DisplayName);

public sealed record OutgoingMessage(string Html, IReadOnlyList<OutgoingMention> Mentions)
{
    /// <summary>Inline images; image n (1-based) is referenced in <see cref="Html"/> as <c>../hostedContents/n/$value</c>.</summary>
    public IReadOnlyList<OutgoingImage> Images { get; init; } = [];

    /// <summary>Reference attachments; each is referenced in <see cref="Html"/> as <c>&lt;attachment id="…"&gt;</c>.</summary>
    public IReadOnlyList<OutgoingFileReference> Files { get; init; } = [];

    public bool HasAttachments => Images.Count > 0 || Files.Count > 0;
}

/// <summary>Builds Graph chatMessage HTML from composer plain text. All user text is HTML-encoded.</summary>
public static class OutgoingMessageBuilder
{
    public static OutgoingMessage Build(string text, IReadOnlyList<ComposerMention>? mentions = null, ReplyQuote? reply = null) =>
        Build(text, mentions, reply, [], []);

    /// <summary>
    /// Builds the body with inline images (<c>&lt;img src="../hostedContents/n/$value"&gt;</c>, n from 1) and reference attachments
    /// (<c>&lt;attachment id="…"&gt;&lt;/attachment&gt;</c>) after the text. Text may be empty when there are attachments.
    /// </summary>
    public static OutgoingMessage Build(string text, IReadOnlyList<ComposerMention>? mentions, ReplyQuote? reply, IReadOnlyList<OutgoingImage> images, IReadOnlyList<OutgoingFileReference> files)
    {
        var message = BuildText(text, mentions, reply, images.Count > 0 || files.Count > 0);
        if (images.Count == 0 && files.Count == 0)
        {
            return message;
        }

        var sb = new StringBuilder(message.Html);
        for (var i = 0; i < images.Count; i++)
        {
            sb.Append("<p><img src=\"../hostedContents/").Append(i + 1).Append("/$value\" alt=\"image\"></p>");
        }

        foreach (var f in files)
        {
            sb.Append("<attachment id=\"").Append(Encode(f.Id)).Append("\"></attachment>");
        }

        return message with { Html = sb.ToString(), Images = images, Files = files };
    }

    private static OutgoingMessage BuildText(string text, IReadOnlyList<ComposerMention>? mentions, ReplyQuote? reply, bool hasAttachments)
    {
        ArgumentNullException.ThrowIfNull(text);
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        var sb = new StringBuilder();
        var outMentions = new List<OutgoingMention>();

        if (reply is not null)
        {
            var preview = reply.PreviewText.Length > 200 ? reply.PreviewText[..200] + "…" : reply.PreviewText;
            sb.Append("<blockquote><strong>")
              .Append(Encode(reply.SenderName))
              .Append("</strong><br>")
              .Append(Encode(preview).Replace("\n", "<br>", StringComparison.Ordinal))
              .Append("</blockquote>");
        }

        var ordered = (mentions ?? [])
            .Where(m => m.Start >= 0 && m.Length > 0 && m.Start + m.Length <= text.Length)
            .OrderBy(m => m.Start)
            .ToList();

        sb.Append("<p>");
        var pos = 0;
        foreach (var m in ordered)
        {
            if (m.Start < pos)
            {
                continue; // overlapping, ignore
            }

            AppendText(sb, text[pos..m.Start]);
            var id = outMentions.Count;
            var mentionText = m.DisplayName;
            sb.Append("<at id=\"").Append(id).Append("\">").Append(Encode(mentionText)).Append("</at>");
            outMentions.Add(new OutgoingMention(id, mentionText, m.UserId, m.DisplayName));
            pos = m.Start + m.Length;
        }

        AppendText(sb, text[pos..]);
        sb.Append("</p>");
        if (hasAttachments && text.Length == 0)
        {
            sb.Length -= "<p></p>".Length;
        }

        return new OutgoingMessage(sb.ToString(), outMentions);
    }

    private static void AppendText(StringBuilder sb, string segment)
    {
        var pos = 0;
        foreach (var url in UrlPolicy.FindUrls(segment))
        {
            AppendEncoded(sb, segment[pos..url.Index]);
            sb.Append("<a href=\"").Append(Encode(url.Uri.AbsoluteUri)).Append("\">").Append(Encode(url.Text)).Append("</a>");
            pos = url.Index + url.Text.Length;
        }

        AppendEncoded(sb, segment[pos..]);
    }

    private static void AppendEncoded(StringBuilder sb, string s) =>
        sb.Append(Encode(s).Replace("\n", "<br>", StringComparison.Ordinal));

    private static string Encode(string s) => WebUtility.HtmlEncode(s);
}
