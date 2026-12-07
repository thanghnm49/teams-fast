import Foundation

/// One reaction chip under a message: everyone who used the same emoji (or the same custom reaction).
public struct ReactionChip: Equatable, Hashable, Identifiable, Sendable {
    /// Normalized grouping key (see `ReactionKeys.groupKey`).
    public let key: String
    /// What the chip shows: the emoji, or a custom reaction's name.
    public let emoji: String
    /// The value to send to Graph when the chip is toggled (empty for custom reactions, which cannot be toggled).
    public let reactionType: String
    public let count: Int
    public let isMine: Bool
    public let isCustom: Bool
    public let contentUrl: String?
    /// One display name per reaction, "You" for the signed-in user.
    public let names: [String]

    public var id: String { key }

    public init(key: String, emoji: String, reactionType: String, count: Int, isMine: Bool, isCustom: Bool, contentUrl: String?, names: [String]) {
        self.key = key
        self.emoji = emoji
        self.reactionType = reactionType
        self.count = count
        self.isMine = isMine
        self.isCustom = isCustom
        self.contentUrl = contentUrl
        self.names = names
    }

    /// One line per person, each starting with the emoji.
    public var tooltip: String {
        names.map { emoji + " " + $0 }.joined(separator: "\n")
    }

    /// What a screen reader says for the chip.
    public var accessibleName: String {
        "\(emoji) \(count), reacted by \(names.joined(separator: ", "))"
    }
}

/// Comparing and toggling reactions. Graph returns the same emoji with and without the U+FE0F variation selector.
public enum ReactionKeys {
    public static let customType = "custom"
    public static let meLabel = "You"
    public static let unknownUserLabel = "Unknown user"

    /// The reaction without variation selectors, so "\u{2764}\u{FE0F}" and "\u{2764}" are one reaction.
    public static func normalize(_ reaction: String?) -> String {
        guard let reaction, !reaction.isEmpty else { return "" }
        var view = String.UnicodeScalarView()
        for scalar in reaction.unicodeScalars where scalar.value != 0xFE0F && scalar.value != 0xFE0E {
            view.append(scalar)
        }
        return HtmlText.trimmed(String(view))
    }

    public static func same(_ a: String?, _ b: String?) -> Bool {
        normalize(a) == normalize(b)
    }

    public static func isCustom(_ r: MessageReaction) -> Bool {
        r.reactionType.lowercased() == customType || !(r.contentUrl ?? "").isEmpty
    }

    /// The key reactions are grouped by: the normalized emoji, or the custom reaction's name (or url).
    public static func groupKey(_ r: MessageReaction) -> String {
        isCustom(r) ? customType + ":" + (r.reactionName ?? r.contentUrl ?? "") : normalize(r.reactionType)
    }

    public static func isSameUser(_ a: String?, _ b: String?) -> Bool {
        guard let a, !a.isEmpty, let b else { return false }
        return a.lowercased() == b.lowercased()
    }

    /// True when `myUserId` already reacted with `reaction`.
    public static func isMine(_ reactions: [MessageReaction], _ reaction: String, myUserId: String?) -> Bool {
        reactions.contains { !isCustom($0) && same($0.reactionType, reaction) && isSameUser($0.userId, myUserId) }
    }

    /// The reaction list after the user toggled `reaction`: their reaction is removed when present, else added.
    /// Never leaves two of the same reaction for one user (a double tap would otherwise show "You, You").
    public static func toggle(
        _ reactions: [MessageReaction], reaction: String, myUserId: String, myName: String?, now: Date
    ) -> (reactions: [MessageReaction], nowMine: Bool) {
        var without = reactions.filter { isCustom($0) || !same($0.reactionType, reaction) || !isSameUser($0.userId, myUserId) }
        let nowMine = without.count == reactions.count
        if nowMine {
            without.append(MessageReaction(reactionType: reaction, userId: myUserId, displayName: myName, createdAt: now))
        }
        return (without, nowMine)
    }
}

/// Builds the chips of a message from its reactions and the people known so far.
public enum ReactionSummary {
    public static func build(_ reactions: [MessageReaction], myUserId: String?, people: PeopleDirectory?) -> [ReactionChip] {
        if reactions.isEmpty { return [] }

        var order: [String] = []
        var groups: [String: [MessageReaction]] = [:]
        for reaction in reactions {
            let key = ReactionKeys.groupKey(reaction)
            if groups[key] == nil {
                order.append(key)
                groups[key] = []
            }
            groups[key]?.append(reaction)
        }

        var chips: [ReactionChip] = []
        for key in order {
            let group = groups[key] ?? []
            // One reaction per person: a repeated (user, emoji) pair is a duplicate, not a second vote.
            var seen = Set<String>()
            var distinct: [MessageReaction] = []
            for reaction in group {
                if let id = reaction.userId, !id.isEmpty {
                    if seen.insert(id.uppercased()).inserted { distinct.append(reaction) }
                } else {
                    distinct.append(reaction)
                }
            }
            guard let first = distinct.first else { continue }
            let custom = ReactionKeys.isCustom(first)
            chips.append(ReactionChip(
                key: key,
                emoji: custom ? (first.reactionName ?? "Custom reaction") : first.reactionType,
                reactionType: custom ? "" : first.reactionType,
                count: distinct.count,
                isMine: distinct.contains { ReactionKeys.isSameUser($0.userId, myUserId) },
                isCustom: custom,
                contentUrl: first.contentUrl,
                names: distinct.map { nameOf($0, myUserId: myUserId, people: people) }))
        }
        return chips
    }

    /// The name shown for one reaction: "You", the directory's name, the name Graph sent, else "Unknown user".
    public static func nameOf(_ r: MessageReaction, myUserId: String?, people: PeopleDirectory?) -> String {
        if ReactionKeys.isSameUser(r.userId, myUserId) { return ReactionKeys.meLabel }
        if let people, let known = people.name(for: r.userId) { return known }
        if let name = r.displayName, !HtmlText.isBlank(name) { return HtmlText.trimmed(name) }
        return ReactionKeys.unknownUserLabel
    }

    /// User ids of reactions that have no name anywhere yet (candidates for a directory lookup). Never includes the signed-in user.
    public static func unresolvedUserIds(_ reactions: [MessageReaction], myUserId: String?, people: PeopleDirectory?) -> [String] {
        var seen = Set<String>()
        var result: [String] = []
        for r in reactions {
            guard let id = r.userId, !id.isEmpty,
                  r.displayName.map(HtmlText.isBlank) ?? true,
                  !ReactionKeys.isSameUser(id, myUserId),
                  people?.name(for: id) == nil else { continue }
            if seen.insert(id.lowercased()).inserted { result.append(id) }
        }
        return result
    }

    /// Legacy Teams reaction names mapped to the Unicode emoji used by setReaction.
    public static func normalizeReaction(_ reaction: String) -> String {
        switch reaction {
        case "like": return "\u{1F44D}"
        case "heart": return "\u{2764}\u{FE0F}"
        case "laugh": return "\u{1F606}"
        case "surprised": return "\u{1F62E}"
        case "sad": return "\u{1F622}"
        case "angry": return "\u{1F621}"
        default: return reaction
        }
    }
}
