import Foundation
import TFCore
import TFGraph

/// Looks up display names for user ids that no chat or message told us about (the people who reacted to a message: Graph sends them
/// without a name). One request per id, remembered for the session, including misses; User.ReadBasic.All. A 403/404 or a failed
/// request leaves the id as "Unknown user".
public actor UserNameResolver {
    public static let maxLookupsPerCall = 20

    private let source: DirectorySource
    private var attempted = Set<String>()

    public init(source: DirectorySource) {
        self.source = source
    }

    /// Fetches the names of ids not looked up before and adds them to `directory`. Returns true when it learned a name.
    @discardableResult
    public func resolve(_ userIds: [String], into directory: PeopleDirectory) async -> Bool {
        var todo: [String] = []
        for id in userIds {
            guard !HtmlTextBlank.isBlank(id), directory.name(for: id) == nil else { continue }
            if attempted.insert(id.lowercased()).inserted {
                todo.append(id)
            }
            if todo.count >= Self.maxLookupsPerCall { break }
        }

        var learned = false
        for id in todo {
            do {
                if let name = try await source.userDisplayName(userId: id), directory.add(id, name) {
                    learned = true
                }
            } catch {
                // Not found, no consent, offline or sign-in needed: the id stays "Unknown user".
            }
        }
        return learned
    }
}

enum HtmlTextBlank {
    static func isBlank(_ text: String) -> Bool {
        text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
    }
}
