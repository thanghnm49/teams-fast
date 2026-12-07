import SwiftUI
import TFCore

#if canImport(UIKit)
import UIKit

/// What a body view needs from its surroundings. Passed explicitly (hosting cells do not inherit the environment reliably).
struct BodyContext {
    let images: ImageStore
    let attachments: [MessageAttachment]
    let maxWidth: CGFloat
    let open: (URL) -> Void
}

/// Renders a sanitized `MessageDocument` natively: paragraphs and inline styles as one `Text`, lists, quotes, code blocks, tables,
/// highlighted mentions, links (opened through the URL policy) and inline images (cached, with a stable placeholder size).
struct MessageBodyView: View {
    let blocks: [MessageBlock]
    let context: BodyContext

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            ForEach(Array(blocks.enumerated()), id: \.offset) { _, block in
                BlockView(block: block, context: context)
            }
        }
        .environment(\.openURL, OpenURLAction { url in
            context.open(url)
            return .handled
        })
    }
}

struct BlockView: View {
    let block: MessageBlock
    let context: BodyContext

    var body: some View {
        switch block {
        case .paragraph(let inlines):
            InlineFlow(inlines: inlines, context: context, font: .body)
        case .heading(let level, let inlines):
            InlineFlow(inlines: inlines, context: context, font: level <= 1 ? .title3.bold() : .headline)
        case .quote(let inner):
            HStack(alignment: .top, spacing: 8) {
                RoundedRectangle(cornerRadius: 1.5).fill(Color.secondary.opacity(0.6)).frame(width: 3)
                AnyView(MessageBodyView(blocks: inner, context: context))
                    .foregroundStyle(.secondary)
                    .font(.callout)
            }
            .fixedSize(horizontal: false, vertical: true)
            .accessibilityElement(children: .combine)
            .accessibilityLabel("Quoted message")
        case .code(let text):
            ScrollView(.horizontal, showsIndicators: false) {
                Text(text)
                    .font(.system(.footnote, design: .monospaced))
                    .padding(8)
                    .textSelection(.disabled)
            }
            .background(Color.primary.opacity(0.08), in: RoundedRectangle(cornerRadius: 8))
            .accessibilityLabel("Code block")
        case .list(let ordered, let items):
            VStack(alignment: .leading, spacing: 3) {
                ForEach(Array(items.enumerated()), id: \.offset) { index, item in
                    HStack(alignment: .firstTextBaseline, spacing: 6) {
                        Text(ordered ? "\(index + 1)." : "\u{2022}")
                            .font(.body)
                            .frame(minWidth: 16, alignment: .trailing)
                            .accessibilityHidden(true)
                        AnyView(MessageBodyView(blocks: item, context: context))
                    }
                }
            }
        case .table(let rows):
            VStack(alignment: .leading, spacing: 2) {
                ForEach(Array(rows.enumerated()), id: \.offset) { _, row in
                    HStack(alignment: .top, spacing: 10) {
                        ForEach(Array(row.enumerated()), id: \.offset) { _, cell in
                            InlineFlow(inlines: cell, context: context, font: .callout)
                        }
                    }
                }
            }
        case .rule:
            Divider()
        case .attachment(let id):
            AttachmentChip(attachment: context.attachments.first { $0.id == id }, open: context.open)
        }
    }
}

struct AttachmentChip: View {
    let attachment: MessageAttachment?
    let open: (URL) -> Void

    var body: some View {
        let name = attachment?.name?.trimmingCharacters(in: .whitespacesAndNewlines)
        let label = (name?.isEmpty == false ? name : nil) ?? "Attachment"
        let link = attachment?.contentUrl.flatMap { UrlPolicy.safeLink($0) }.flatMap { URL(string: $0.absoluteString) }
        Button {
            if let link { open(link) }
        } label: {
            Label(label, systemImage: "paperclip")
                .font(.callout)
                .lineLimit(1)
        }
        .buttonStyle(.bordered)
        .controlSize(.small)
        .disabled(link == nil)
        .accessibilityLabel("Attachment, \(label)")
    }
}

/// The inlines of one paragraph. Text runs are joined into one AttributedString (so wrapping, links and styles work); an inline image
/// ends the run and is shown as its own view.
struct InlineFlow: View {
    let inlines: [MessageInline]
    let context: BodyContext
    let font: Font

    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            ForEach(Array(BodyRenderer.segments(inlines).enumerated()), id: \.offset) { _, segment in
                switch segment {
                case .text(let text):
                    Text(text)
                        .font(font)
                        .fixedSize(horizontal: false, vertical: true)
                case .image(let ref):
                    InlineImageView(ref: ref, store: context.images, maxWidth: context.maxWidth)
                }
            }
        }
    }
}

enum InlineSegment {
    case text(AttributedString)
    case image(ImageRef)
}

enum BodyRenderer {
    static func segments(_ inlines: [MessageInline]) -> [InlineSegment] {
        var result: [InlineSegment] = []
        var current = AttributedString()
        var hasText = false

        func flush() {
            if hasText { result.append(.text(current)) }
            current = AttributedString()
            hasText = false
        }

        for inline in inlines {
            switch inline {
            case .text(let text, let style):
                var piece = AttributedString(text)
                apply(style, to: &piece)
                current.append(piece)
                hasText = true
            case .link(let text, let url, let style):
                var piece = AttributedString(text)
                apply(style, to: &piece)
                if let safe = UrlPolicy.safeLink(url), let target = URL(string: safe.absoluteString) {
                    piece.link = target
                    piece.foregroundColor = Color.accentColor
                    piece.underlineStyle = Text.LineStyle.single
                }
                current.append(piece)
                hasText = true
            case .mention(_, let text):
                var piece = AttributedString("@" + text)
                piece.foregroundColor = Color.accentColor
                piece.backgroundColor = Color.accentColor.opacity(0.15)
                piece.inlinePresentationIntent = .stronglyEmphasized
                current.append(piece)
                hasText = true
            case .lineBreak:
                current.append(AttributedString("\n"))
                hasText = true
            case .image(let ref):
                flush()
                result.append(.image(ref))
            }
        }
        flush()
        return result
    }

    static func apply(_ style: TextStyle, to text: inout AttributedString) {
        var intent: InlinePresentationIntent = []
        if style.contains(.bold) { intent.insert(.stronglyEmphasized) }
        if style.contains(.italic) { intent.insert(.emphasized) }
        if style.contains(.code) {
            intent.insert(.code)
            text.font = Font.system(.callout, design: .monospaced)
        }
        if !intent.isEmpty { text.inlinePresentationIntent = intent }
        if style.contains(.underline) { text.underlineStyle = Text.LineStyle.single }
        if style.contains(.strike) { text.strikethroughStyle = Text.LineStyle.single }
    }
}

/// An inline picture. The frame is computed the same way before and after the download (the markup's size, else the remembered
/// decoded size, else a default), so the row does not jump when the picture arrives.
struct InlineImageView: View {
    static let maxHeight: CGFloat = 320

    let ref: ImageRef
    let store: ImageStore
    let maxWidth: CGFloat

    @State private var image: UIImage?
    @State private var failed = false

    init(ref: ImageRef, store: ImageStore, maxWidth: CGFloat) {
        self.ref = ref
        self.store = store
        self.maxWidth = maxWidth
        _image = State(initialValue: store.cachedImage(ref.src))
    }

    private var size: CGSize {
        let value = InlineImageSizing.placeholder(
            markupWidth: ref.width, markupHeight: ref.height, remembered: store.pixelSize(ref.src),
            maxWidth: Double(maxWidth), maxHeight: Double(Self.maxHeight))
        return CGSize(width: value.width, height: value.height)
    }

    var body: some View {
        ZStack {
            Color.primary.opacity(0.06)
            if let image {
                Image(uiImage: image)
                    .resizable()
                    .scaledToFit()
            } else if failed {
                Image(systemName: "photo")
                    .foregroundStyle(.secondary)
            } else {
                ProgressView()
            }
        }
        .frame(width: size.width, height: size.height)
        .clipShape(RoundedRectangle(cornerRadius: 8))
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(accessibilityText)
        .accessibilityAddTraits(.isImage)
        .task(id: ref.src) { await load() }
    }

    private var accessibilityText: String {
        if let alt = ref.alt?.trimmingCharacters(in: .whitespacesAndNewlines), !alt.isEmpty { return "Image, \(alt)" }
        return failed ? "Image, could not load" : "Image"
    }

    private func load() async {
        if image != nil { return }
        guard let url = URL(string: ref.src) else {
            failed = true
            return
        }
        if let loaded = await store.image(for: ref.src, url: url) {
            image = loaded
            failed = false
        } else {
            failed = true
        }
    }
}
#endif
