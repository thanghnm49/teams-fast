using TeamsFast.Core.Html;
using TeamsFast.Core.Models;

namespace TeamsFast.App.ViewModels;

/// <summary>
/// Everything a message row shows that is expensive to compute: the sanitized document, its plain text, the attachments and the reaction
/// chips. Immutable and free of WPF types, so it is built on a thread-pool thread and the view model only assigns it.
/// <see cref="Source"/> is the message it was built from; a view model uses a render only if it belongs to the message it is given.
/// </summary>
public sealed record MessageRender(
    ChatMessageItem Source,
    MessageDocument Document,
    string PlainText,
    IReadOnlyList<MessageAttachment> Attachments,
    IReadOnlyList<ReactionGroup> Reactions)
{
    public static MessageRender Build(ChatMessageItem m, string? myUserId, PeopleDirectory? people)
    {
        MessageDocument document;
        string plain;
        IReadOnlyList<MessageAttachment> attachments = [];
        if (m.IsDeleted)
        {
            document = MessageSanitizer.FromPlainText("This message has been deleted.");
            plain = string.Empty;
        }
        else if (m.Kind == MessageKind.SystemEvent)
        {
            document = MessageSanitizer.FromPlainText(SystemText(m));
            plain = document.ToPlainText();
        }
        else
        {
            document = MessageSanitizer.Sanitize(m.BodyContent, m.BodyContentType);
            attachments = m.Attachments;
            plain = document.ToPlainText();
        }

        return new MessageRender(m, document, plain, attachments, BuildReactions(m, myUserId, people));
    }

    public static IReadOnlyList<ReactionGroup> BuildReactions(ChatMessageItem m, string? myUserId, PeopleDirectory? people) =>
        [.. ReactionSummary.Build(m.Reactions, myUserId, people)
            .Select(c => new ReactionGroup(c.Emoji, c.Count, c.IsMine, c.Tooltip, c.ReactionType, !c.IsCustom, c.AccessibleName))];

    private static string SystemText(ChatMessageItem m)
    {
        // systemEventMessage bodies are usually empty in Graph; eventDetail is not modelled yet.
        var text = MessageSanitizer.ToPlainText(m.BodyContent, m.BodyContentType);
        return string.IsNullOrWhiteSpace(text) ? "Chat event (members or settings changed)" : text;
    }
}

/// <summary>A message batch with its renders, built off the UI thread. <see cref="Owner"/> is the stream the renders were built for (its people and user id).</summary>
public sealed class PreparedMessages(object owner, IReadOnlyDictionary<string, MessageRender> renders)
{
    public static PreparedMessages None { get; } = new(new object(), new Dictionary<string, MessageRender>());

    public object Owner { get; } = owner;

    /// <summary>The render of <paramref name="m"/>, or null when none was prepared for exactly this message (it is then built on the spot).</summary>
    public MessageRender? For(object owner, ChatMessageItem m) =>
        ReferenceEquals(owner, Owner) && renders.TryGetValue(m.Id, out var r) && ReferenceEquals(r.Source, m) ? r : null;
}
