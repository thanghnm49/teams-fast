import SwiftUI
import TFCore

#if canImport(UIKit)

/// One row of the message list: a day or system separator, or a message bubble.
struct RowContentView: View {
    let row: ConversationRow
    let model: ConversationViewModel
    let width: CGFloat

    var body: some View {
        switch row.kind {
        case .separator(let text):
            Text(text)
                .font(.caption)
                .foregroundStyle(.secondary)
                .multilineTextAlignment(.center)
                .frame(maxWidth: .infinity)
                .padding(.horizontal, 24)
                .padding(.vertical, 10)
                .accessibilityAddTraits(.isHeader)
        case .message(let item):
            MessageRow(item: item, model: model, width: width)
        }
    }
}

struct MessageRow: View {
    let item: MessageItem
    let model: ConversationViewModel
    let width: CGFloat

    private var message: ChatMessage { item.message }
    private var bubbleMaxWidth: CGFloat { max(180, width * 0.78) }
    private var canInteract: Bool { !message.isLocal && !message.isDeleted }

    var body: some View {
        HStack(alignment: .bottom, spacing: 6) {
            if item.isMine {
                Spacer(minLength: 40)
            } else if item.isGroup {
                if item.showAvatar {
                    AvatarCircle(name: item.senderName, size: 28)
                        .accessibilityHidden(true)
                } else {
                    Color.clear.frame(width: 28, height: 28)
                }
            }

            VStack(alignment: item.isMine ? .trailing : .leading, spacing: 3) {
                bubbleGroup
                if !item.chips.isEmpty {
                    FlowLayout(spacing: 4) {
                        ForEach(item.chips) { chip in
                            ReactionPill(chip: chip) { model.toggle(chip, on: message) }
                        }
                    }
                    .frame(maxWidth: bubbleMaxWidth, alignment: item.isMine ? .trailing : .leading)
                }
                statusRow
            }

            if !item.isMine {
                Spacer(minLength: 40)
            }
        }
        .padding(.horizontal, 8)
        .padding(.top, item.showSender ? 8 : 1)
        .padding(.bottom, 1)
    }

    // MARK: Bubble

    private var bubbleGroup: some View {
        VStack(alignment: .leading, spacing: 3) {
            if item.showSender {
                Text(item.senderName)
                    .font(.caption.weight(.semibold))
                    .foregroundStyle(.secondary)
            }
            bubbleBody
            HStack(spacing: 4) {
                Text(item.timeText)
                if item.isEdited { Text("edited") }
            }
            .font(.caption2)
            .foregroundStyle(.secondary)
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 8)
        .frame(maxWidth: bubbleMaxWidth, alignment: .leading)
        .fixedSize(horizontal: false, vertical: true)
        .background(
            item.isMine ? Color.accentColor.opacity(0.22) : Color.secondary.opacity(0.14),
            in: RoundedRectangle(cornerRadius: 16, style: .continuous))
        .contextMenu { menuItems }
        .accessibilityElement(children: .combine)
        .accessibilityActions { accessibilityMenu }
    }

    @ViewBuilder
    private var bubbleBody: some View {
        if message.isDeleted {
            Text("This message has been deleted.")
                .italic()
                .foregroundStyle(.secondary)
        } else if let blocks = item.document?.blocks, !blocks.isEmpty {
            MessageBodyView(blocks: blocks, context: BodyContext(
                images: model.session.images,
                attachments: message.attachments,
                maxWidth: max(120, bubbleMaxWidth - 24),
                open: { model.open($0) }))
        } else {
            Text("Message has no text.")
                .italic()
                .foregroundStyle(.secondary)
        }
    }

    @ViewBuilder
    private var statusRow: some View {
        switch message.state {
        case .pending:
            HStack(spacing: 4) {
                ProgressView().controlSize(.mini)
                Text("Sending").font(.caption2).foregroundStyle(.secondary)
            }
            .accessibilityElement(children: .combine)
        case .failed:
            VStack(alignment: .trailing, spacing: 2) {
                Text(message.errorMessage ?? "The message was not sent.")
                    .font(.caption2)
                    .foregroundStyle(.red)
                HStack(spacing: 12) {
                    Button("Retry") { model.retry(message) }
                    Button("Discard", role: .destructive) { model.discard(message) }
                }
                .font(.caption.weight(.semibold))
                .buttonStyle(.borderless)
            }
        case .sent:
            EmptyView()
        }
    }

    // MARK: Menus

    @ViewBuilder
    private var menuItems: some View {
        if canInteract {
            Menu("React") {
                ForEach(ConversationViewModel.reactionChoices, id: \.self) { emoji in
                    Button(emoji) { model.react(message, emoji) }
                }
            }
            Button { model.beginReply(message) } label: { Label("Reply", systemImage: "arrowshape.turn.up.left") }
        }
        if !message.isDeleted {
            Button { model.copy(message) } label: { Label("Copy", systemImage: "doc.on.doc") }
        }
        if model.canEdit(message) {
            Button { model.beginEdit(message) } label: { Label("Edit", systemImage: "pencil") }
            Button(role: .destructive) { model.confirmDelete(message) } label: { Label("Delete", systemImage: "trash") }
        }
    }

    /// The same commands as VoiceOver actions (a context menu is hard to reach with a screen reader).
    @ViewBuilder
    private var accessibilityMenu: some View {
        if canInteract {
            Button("React with thumbs up") { model.react(message, ConversationViewModel.reactionChoices[0]) }
            Button("Reply") { model.beginReply(message) }
        }
        if !message.isDeleted {
            Button("Copy") { model.copy(message) }
        }
        if model.canEdit(message) {
            Button("Edit") { model.beginEdit(message) }
            Button("Delete") { model.confirmDelete(message) }
        }
    }
}

struct ReactionPill: View {
    let chip: ReactionChip
    let action: () -> Void

    var body: some View {
        Button(action: action) {
            HStack(spacing: 3) {
                Text(chip.emoji).lineLimit(1)
                Text("\(chip.count)").font(.caption.weight(.semibold))
            }
            .font(.footnote)
            .padding(.horizontal, 8)
            .padding(.vertical, 3)
            .background(chip.isMine ? Color.accentColor.opacity(0.25) : Color.secondary.opacity(0.15), in: Capsule())
            .overlay(Capsule().strokeBorder(chip.isMine ? Color.accentColor : Color.clear, lineWidth: 1))
        }
        .buttonStyle(.plain)
        .contextMenu {
            // Who reacted ("You" for the signed-in user).
            ForEach(Array(chip.names.enumerated()), id: \.offset) { _, name in
                Text(chip.emoji + " " + name)
            }
        }
        .accessibilityLabel(chip.accessibleName)
        .accessibilityHint(chip.isCustom ? "" : (chip.isMine ? "Removes your reaction" : "Adds your reaction"))
    }
}

/// Wraps its children onto several lines (reaction pills).
struct FlowLayout: Layout {
    var spacing: CGFloat = 4

    func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize {
        let maxWidth = proposal.width ?? .infinity
        var x: CGFloat = 0
        var y: CGFloat = 0
        var rowHeight: CGFloat = 0
        var width: CGFloat = 0
        for subview in subviews {
            let size = subview.sizeThatFits(.unspecified)
            if x > 0, x + size.width > maxWidth {
                x = 0
                y += rowHeight + spacing
                rowHeight = 0
            }
            x += size.width + spacing
            rowHeight = max(rowHeight, size.height)
            width = max(width, x - spacing)
        }
        return CGSize(width: width, height: y + rowHeight)
    }

    func placeSubviews(in bounds: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) {
        var x = bounds.minX
        var y = bounds.minY
        var rowHeight: CGFloat = 0
        for subview in subviews {
            let size = subview.sizeThatFits(.unspecified)
            if x > bounds.minX, x + size.width > bounds.maxX {
                x = bounds.minX
                y += rowHeight + spacing
                rowHeight = 0
            }
            subview.place(at: CGPoint(x: x, y: y), anchor: .topLeading, proposal: ProposedViewSize(size))
            x += size.width + spacing
            rowHeight = max(rowHeight, size.height)
        }
    }
}

#endif

/// Initials in a circle (no profile pictures are fetched).
struct AvatarCircle: View {
    let name: String
    var size: CGFloat = 36
    var presence: PresenceInfo?

    var body: some View {
        ZStack(alignment: .bottomTrailing) {
            ZStack {
                Circle().fill(Color.accentColor.opacity(0.2))
                Text(initials)
                    .font(.system(size: size * 0.4, weight: .semibold))
                    .foregroundStyle(Color.accentColor)
            }
            .frame(width: size, height: size)
            if let presence, presence.dot != .unknown {
                PresenceDot(info: presence)
                    .offset(x: 2, y: 2)
            }
        }
    }

    private var initials: String {
        let letters = name.split(separator: " ").prefix(2).compactMap { $0.first }
        return String(letters).uppercased()
    }
}

/// The colored presence dot. Color is never the only signal: the accessibility label names the state.
struct PresenceDot: View {
    let info: PresenceInfo
    var size: CGFloat = 11

    var body: some View {
        Circle()
            .fill(color)
            .frame(width: size, height: size)
            .overlay(Circle().strokeBorder(Color(.systemBackground), lineWidth: 2))
            .accessibilityLabel(info.accessibleName)
    }

    private var color: Color {
        switch info.dot {
        case .available: return .green
        case .busy: return .red
        case .away: return .orange
        case .offline, .unknown: return .gray
        }
    }
}
