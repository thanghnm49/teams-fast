import SwiftUI
import TFCore

/// The message box: multiline field, send button, reply chip, edit banner and the @mention picker.
struct ComposerView: View {
    @ObservedObject var model: ConversationViewModel
    @ObservedObject var composer: ComposerState

    var body: some View {
        VStack(spacing: 0) {
            Divider()
            if !composer.suggestions.isEmpty {
                mentionList
            }
            if let target = model.editTarget {
                banner(
                    icon: "pencil", title: "Editing message",
                    detail: preview(of: target), cancel: { model.cancelEdit() }, cancelLabel: "Cancel edit")
            } else if let target = model.replyTarget {
                banner(
                    icon: "arrowshape.turn.up.left",
                    title: "Replying to \(ConversationRowBuilder.senderName(target, people: model.session.people))",
                    detail: preview(of: target), cancel: { model.cancelReply() }, cancelLabel: "Cancel reply")
            }
            HStack(alignment: .bottom, spacing: 8) {
                TextField("Message", text: $composer.text, axis: .vertical)
                    .lineLimit(1...6)
                    .padding(.horizontal, 12)
                    .padding(.vertical, 8)
                    .background(Color.secondary.opacity(0.12), in: RoundedRectangle(cornerRadius: 18, style: .continuous))
                    .accessibilityLabel("Message")

                Button {
                    model.send()
                } label: {
                    Image(systemName: model.editTarget == nil ? "arrow.up.circle.fill" : "checkmark.circle.fill")
                        .font(.system(size: 32))
                }
                .disabled(composer.isBlank)
                .accessibilityLabel(model.editTarget == nil ? "Send" : "Save edit")
            }
            .padding(.horizontal, 8)
            .padding(.vertical, 6)
        }
        .background(.bar)
    }

    private func preview(of message: ChatMessage) -> String {
        MessageSanitizer.toPreviewText(message.bodyContent, contentType: message.bodyContentType, maxLength: 80)
    }

    private func banner(icon: String, title: String, detail: String, cancel: @escaping () -> Void, cancelLabel: String) -> some View {
        HStack(spacing: 8) {
            Image(systemName: icon)
                .foregroundStyle(Color.accentColor)
                .accessibilityHidden(true)
            VStack(alignment: .leading, spacing: 0) {
                Text(title).font(.caption.weight(.semibold))
                Text(detail).font(.caption).foregroundStyle(.secondary).lineLimit(1)
            }
            .accessibilityElement(children: .combine)
            Spacer()
            Button(action: cancel) {
                Image(systemName: "xmark.circle.fill").foregroundStyle(.secondary)
            }
            .accessibilityLabel(cancelLabel)
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 6)
        .background(Color.accentColor.opacity(0.08))
    }

    private var mentionList: some View {
        VStack(spacing: 0) {
            ForEach(composer.suggestions) { person in
                Button {
                    composer.pick(person)
                } label: {
                    HStack(spacing: 8) {
                        AvatarCircle(name: person.displayName, size: 28)
                            .accessibilityHidden(true)
                        Text(person.displayName).foregroundStyle(.primary)
                        Spacer()
                    }
                    .padding(.horizontal, 12)
                    .padding(.vertical, 6)
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .accessibilityLabel("Mention \(person.displayName)")
            }
        }
        .background(Color.secondary.opacity(0.08))
    }
}
