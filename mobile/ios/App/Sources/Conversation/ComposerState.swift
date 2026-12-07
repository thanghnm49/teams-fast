import Foundation
import SwiftUI
import TFCore

/// A person that can be mentioned (a member of the chat).
struct MentionCandidate: Identifiable, Equatable {
    let userId: String
    let displayName: String
    var id: String { userId }
}

/// Text and mention state of the composer. Separate from the conversation view model so typing does not re-render the message list.
@MainActor
final class ComposerState: ObservableObject {
    static let maxQueryLength = 24

    @Published var text = "" {
        didSet { updateMentionQuery() }
    }
    /// The text typed after a trailing `@`, or nil when no mention is being typed.
    @Published private(set) var mentionQuery: String?
    @Published private(set) var suggestions: [MentionCandidate] = []

    /// People who can be mentioned in this chat (everybody but me).
    var candidates: [MentionCandidate] = []
    /// People picked from the suggestion list; their `@Name` spans in the text become mentions at send time.
    private(set) var picked: [MentionCandidate] = []

    var isBlank: Bool {
        text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
    }

    func reset() {
        picked = []
        text = ""
    }

    func load(text newText: String, mentions: [MentionCandidate]) {
        picked = mentions
        text = newText
    }

    /// The `@token` being typed: an `@` at the start or after whitespace, followed by at most 24 characters without a line break.
    static func trailingQuery(in text: String) -> String? {
        guard let at = text.lastIndex(of: "@") else { return nil }
        if at != text.startIndex {
            let before = text[text.index(before: at)]
            if !before.isWhitespace { return nil }
        }
        let query = String(text[text.index(after: at)...])
        if query.contains("\n") || query.count > maxQueryLength { return nil }
        return query
    }

    private func updateMentionQuery() {
        guard let query = Self.trailingQuery(in: text) else {
            setQuery(nil, [])
            return
        }
        let matches = candidates.filter { Self.matches($0.displayName, query: query) }
        if matches.isEmpty {
            setQuery(nil, [])
        } else {
            setQuery(query, Array(matches.prefix(6)))
        }
    }

    private func setQuery(_ query: String?, _ list: [MentionCandidate]) {
        if mentionQuery != query { mentionQuery = query }
        if suggestions != list { suggestions = list }
    }

    static func matches(_ name: String, query: String) -> Bool {
        if query.isEmpty { return true }
        return name.range(of: query, options: [.caseInsensitive, .diacriticInsensitive]) != nil
    }

    /// Replaces the `@token` with `@Name ` and remembers the pick.
    func pick(_ candidate: MentionCandidate) {
        guard let at = text.lastIndex(of: "@") else { return }
        let next = String(text[..<at]) + "@" + candidate.displayName + " "
        if !picked.contains(where: { $0.userId.lowercased() == candidate.userId.lowercased() }) {
            picked.append(candidate)
        }
        text = next
    }

    /// The mentions of `trimmed` (already trimmed text): the first free `@Name` span of every picked person, left to right.
    /// UTF-16 offsets, the unit the outgoing HTML builder uses.
    func mentions(in trimmed: String) -> [ComposerMention] {
        let ns = trimmed as NSString
        var result: [ComposerMention] = []
        for person in picked {
            let token = "@" + person.displayName
            var from = 0
            while from < ns.length {
                let range = ns.range(of: token, options: [], range: NSRange(location: from, length: ns.length - from))
                if range.location == NSNotFound { break }
                let taken = result.contains { NSIntersectionRange(NSRange(location: $0.start, length: $0.length), range).length > 0 }
                if !taken {
                    result.append(ComposerMention(start: range.location, length: range.length, userId: person.userId, displayName: person.displayName))
                    break
                }
                from = range.location + range.length
            }
        }
        return result.sorted { $0.start < $1.start }
    }
}
