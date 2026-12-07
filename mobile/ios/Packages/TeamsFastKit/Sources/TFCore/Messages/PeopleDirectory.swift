import Foundation

/// Maps user ids to display names for one conversation. Graph returns reaction authors without a display name, so names come from
/// the chat members, the senders of loaded messages and, as a last resort, a directory lookup. Ids compare case-insensitively.
/// Safe to use from several threads.
public final class PeopleDirectory: @unchecked Sendable {
    private let lock = NSLock()
    private var names: [String: String] = [:]

    public init() {}

    public var count: Int {
        lock.lock(); defer { lock.unlock() }
        return names.count
    }

    /// Records a name. Blank ids or names are ignored; an existing name is only replaced when `overwrite` is set.
    /// - Returns: true when the directory changed.
    @discardableResult
    public func add(_ userId: String?, _ displayName: String?, overwrite: Bool = false) -> Bool {
        guard let userId, !HtmlText.isBlank(userId), let displayName, !HtmlText.isBlank(displayName) else { return false }
        let name = HtmlText.trimmed(displayName)
        let key = userId.lowercased()
        lock.lock(); defer { lock.unlock() }
        if let current = names[key], !overwrite || current == name { return false }
        names[key] = name
        return true
    }

    /// Records every member that has an id and a name. Returns true when something new was learned.
    @discardableResult
    public func addRange(_ members: [ChatMember]) -> Bool {
        var changed = false
        for member in members {
            if add(member.userId, member.displayName) { changed = true }
        }
        return changed
    }

    public func name(for userId: String?) -> String? {
        guard let userId, !HtmlText.isBlank(userId) else { return nil }
        lock.lock(); defer { lock.unlock() }
        return names[userId.lowercased()]
    }
}
