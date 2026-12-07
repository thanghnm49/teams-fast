import Foundation
import TFCore

/// What the message list shows for one chat message. Plain values, so rows compare cheaply and the list reconfigures only
/// the cells whose row really changed.
struct MessageItem: Equatable {
    var message: ChatMessage
    /// Sanitized body; nil for a deleted message.
    var document: MessageDocument?
    var chips: [ReactionChip]
    var senderName: String
    /// The sender's name is shown above the bubble (others in a group, first message of a run).
    var showSender: Bool
    var showAvatar: Bool
    var isMine: Bool
    var isGroup: Bool
    var timeText: String
    var isEdited: Bool
}

struct ConversationRow: Identifiable, Equatable {
    enum Kind: Equatable {
        /// A day separator or a system event line.
        case separator(String)
        case message(MessageItem)
    }

    let id: String
    let kind: Kind
}

enum ConversationRowBuilder {
    /// Messages of one sender closer together than this form a run (no repeated name or avatar).
    static let runGap: TimeInterval = 7 * 60

    /// `messages` must be sorted oldest first. Messages of unknown type are skipped.
    static func build(
        messages: [ChatMessage],
        myUserId: String,
        isGroup: Bool,
        people: PeopleDirectory,
        calendar: Calendar = .current,
        now: Date = Date(),
        document: (ChatMessage) -> MessageDocument
    ) -> [ConversationRow] {
        var rows: [ConversationRow] = []
        var previous: ChatMessage?
        var previousDay: DateComponents?

        for message in messages {
            if message.kind == .unknown { continue }

            let day = calendar.dateComponents([.year, .month, .day], from: message.createdAt)
            if day != previousDay {
                rows.append(ConversationRow(id: "day:\(day.year ?? 0)-\(day.month ?? 0)-\(day.day ?? 0)", kind: .separator(dayTitle(message.createdAt, now: now, calendar: calendar))))
                previousDay = day
                previous = nil
            }

            if message.kind == .systemEvent {
                let text = MessageSanitizer.toPlainText(message.bodyContent, contentType: message.bodyContentType)
                rows.append(ConversationRow(id: "sys:" + message.id, kind: .separator(text.isEmpty ? "Chat updated" : text)))
                previous = nil
                continue
            }

            let isMine = message.isFrom(myUserId)
            let continuesRun = previous.map { prev in
                sameSender(prev, message) && message.createdAt.timeIntervalSince(prev.createdAt) < runGap
            } ?? false
            let showSender = isGroup && !isMine && !continuesRun
            let name = senderName(message, people: people)
            let deleted = message.isDeleted

            let item = MessageItem(
                message: message,
                document: deleted ? nil : document(message),
                chips: deleted ? [] : ReactionSummary.build(message.reactions, myUserId: myUserId, people: people),
                senderName: name,
                showSender: showSender,
                showAvatar: showSender,
                isMine: isMine,
                isGroup: isGroup,
                timeText: message.createdAt.formatted(date: .omitted, time: .shortened),
                isEdited: message.lastEditedAt != nil && !deleted)
            rows.append(ConversationRow(id: message.rowId, kind: .message(item)))
            previous = message
        }
        return rows
    }

    static func senderName(_ message: ChatMessage, people: PeopleDirectory) -> String {
        if let name = message.fromDisplayName?.trimmingCharacters(in: .whitespacesAndNewlines), !name.isEmpty { return name }
        if let name = people.name(for: message.fromUserId) { return name }
        return "Unknown user"
    }

    private static func sameSender(_ a: ChatMessage, _ b: ChatMessage) -> Bool {
        if let x = a.fromUserId?.lowercased(), let y = b.fromUserId?.lowercased(), !x.isEmpty, !y.isEmpty { return x == y }
        return a.fromDisplayName == b.fromDisplayName
    }

    static func dayTitle(_ date: Date, now: Date, calendar: Calendar) -> String {
        if calendar.isDate(date, inSameDayAs: now) { return "Today" }
        if let yesterday = calendar.date(byAdding: .day, value: -1, to: now), calendar.isDate(date, inSameDayAs: yesterday) { return "Yesterday" }
        if calendar.isDate(date, equalTo: now, toGranularity: .year) {
            return date.formatted(.dateTime.weekday(.abbreviated).day().month(.abbreviated))
        }
        return date.formatted(.dateTime.day().month(.abbreviated).year())
    }
}
