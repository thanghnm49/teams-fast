import Foundation

#if DEBUG
import TFCore
import TFGraph
import TFStorage

/// DEVELOPMENT PREVIEW ONLY (compiled into Debug builds only). Serves synthetic Graph-shaped JSON through a fake transport so the UI
/// can be inspected without a tenant or MSAL. Enabled with the launch argument `-devPreview`, and by default in Debug builds when no
/// Entra client id is configured. The home screen always shows a "Synthetic data" banner; this is never real Teams data.
enum DevPreview {
    static let flag = "-devPreview"
    static let myId = "00000000-0000-0000-0000-0000000000aa"

    static func isRequested(arguments: [String] = ProcessInfo.processInfo.arguments) -> Bool {
        arguments.contains(flag)
    }

    static let incomingFlag = "-devIncoming"

    /// `-devIncoming 5`: seconds between simulated incoming messages in the first chat. The flag alone means 5; absent means none (0).
    static func incomingInterval(arguments: [String] = ProcessInfo.processInfo.arguments) -> Int {
        guard let index = arguments.firstIndex(of: incomingFlag) else { return 0 }
        if index + 1 < arguments.count, let seconds = Int(arguments[index + 1]), seconds > 0 { return min(seconds, 3600) }
        return 5
    }

    /// The preview runs when asked for explicitly or when there is no usable configuration (so a fresh checkout shows something).
    static func shouldUse(configIsValid: Bool, arguments: [String] = ProcessInfo.processInfo.arguments) -> Bool {
        isRequested(arguments: arguments) || incomingInterval(arguments: arguments) > 0 || !configIsValid
    }

    static let account = Account(
        id: "\(myId).00000000-0000-0000-0000-0000000000bb",
        username: "an.nguyen@contoso.example",
        displayName: SyntheticBackend.myName,
        tenantId: "00000000-0000-0000-0000-0000000000bb",
        userId: myId)

    @MainActor
    static func makeSession() throws -> AccountSession {
        let keys = InMemoryKeyStore()
        let protector = try AESGCMCacheProtector(key: keys.key(for: account.id))
        let cache = try CacheDatabase(path: nil, protector: protector)
        let client = GraphClient(transport: SyntheticTransport(incomingInterval: incomingInterval()), tokens: SyntheticTokens())
        return AccountSession(
            account: account, client: client, cache: cache, isSynthetic: true,
            imageDirectory: nil, imageProtector: nil)
    }
}

struct SyntheticTokens: AccessTokenProvider {
    func accessToken(claims: String?, forceRefresh: Bool) async throws -> String {
        "synthetic-token"
    }
}

/// Answers the Graph calls the app makes with generated, Vietnamese-flavoured data: `GET /me`, `GET /me/chats` (two pages: 20 + 10 chats)
/// and everything about messages (see `SyntheticBackend`). State lives in the backend, so a sent, edited or deleted message and a
/// reaction show up in the next poll like on a real server.
struct SyntheticTransport: HTTPTransport {
    static let chatCount = SyntheticBackend.chatCount
    static let firstPageSize = SyntheticBackend.firstPageSize

    let backend: SyntheticBackend

    /// - Parameter incomingInterval: seconds between simulated incoming messages in the first chat (0 = none).
    init(baseTime: Date = Date(), incomingInterval: Int = 0) {
        backend = SyntheticBackend(baseTime: baseTime, incomingInterval: incomingInterval)
    }

    func send(_ request: HTTPRequest) async throws -> HTTPResponse {
        try await Task.sleep(nanoseconds: 40_000_000)
        guard request.url.host == "graph.microsoft.com" else {
            return SyntheticBackend.error(404, "NotFound")
        }

        if request.url.path == "/v1.0/me" {
            return SyntheticBackend.json([
                "id": DevPreview.myId,
                "displayName": SyntheticBackend.myName,
                "mail": "an.nguyen@contoso.example",
                "userPrincipalName": "an.nguyen@contoso.example",
                "jobTitle": NSNull(),
            ])
        }

        return backend.handle(request) ?? SyntheticBackend.error(404, "NotFound")
    }
}
#endif
