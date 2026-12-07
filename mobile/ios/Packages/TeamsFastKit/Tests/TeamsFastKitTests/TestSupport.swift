import Foundation
import XCTest
@testable import TFGraph
import TFCore

/// Scripted transport: responses are consumed in order; every request is recorded.
final class FakeTransport: HTTPTransport, @unchecked Sendable {
    private let lock = NSLock()
    private var script: [Result<HTTPResponse, Error>] = []
    private var recorded: [HTTPRequest] = []

    func enqueue(_ response: HTTPResponse) {
        lock.lock(); defer { lock.unlock() }
        script.append(.success(response))
    }

    func enqueue(error: Error) {
        lock.lock(); defer { lock.unlock() }
        script.append(.failure(error))
    }

    var requests: [HTTPRequest] {
        lock.lock(); defer { lock.unlock() }
        return recorded
    }

    func send(_ request: HTTPRequest) async throws -> HTTPResponse {
        let next: Result<HTTPResponse, Error>? = {
            lock.lock(); defer { lock.unlock() }
            recorded.append(request)
            return script.isEmpty ? nil : script.removeFirst()
        }()
        guard let next else {
            XCTFail("FakeTransport has no response left for \(request.url.host ?? "?")")
            throw URLError(.badServerResponse)
        }
        return try next.get()
    }
}

/// Records token requests; `claimsHandler` decides what to do when claims are passed.
final class FakeTokens: AccessTokenProvider, @unchecked Sendable {
    struct Call: Equatable {
        var claims: String?
        var forceRefresh: Bool
    }

    private let lock = NSLock()
    private var recorded: [Call] = []
    private let throwOnClaims: Bool

    init(throwOnClaims: Bool = false) {
        self.throwOnClaims = throwOnClaims
    }

    var calls: [Call] {
        lock.lock(); defer { lock.unlock() }
        return recorded
    }

    func accessToken(claims: String?, forceRefresh: Bool) async throws -> String {
        let number: Int = {
            lock.lock(); defer { lock.unlock() }
            recorded.append(Call(claims: claims, forceRefresh: forceRefresh))
            return recorded.count
        }()
        if throwOnClaims, claims != nil {
            throw AuthenticationRequiredError(claims: claims)
        }
        return "token-\(number)"
    }
}

/// Records requested sleeps. After `immediateCount` calls it suspends until the task is cancelled.
final class ScriptedSleeper: @unchecked Sendable {
    private let lock = NSLock()
    private var recorded: [TimeInterval] = []
    private let immediateCount: Int

    init(immediateCount: Int = Int.max) {
        self.immediateCount = immediateCount
    }

    var durations: [TimeInterval] {
        lock.lock(); defer { lock.unlock() }
        return recorded
    }

    func sleep(_ seconds: TimeInterval) async throws {
        let count: Int = {
            lock.lock(); defer { lock.unlock() }
            recorded.append(seconds)
            return recorded.count
        }()
        if count > immediateCount {
            try await Task.sleep(nanoseconds: 3_600_000_000_000)
        } else {
            try Task.checkCancellation()
            await Task.yield()
        }
    }
}

func json(_ text: String, status: Int = 200, headers: [String: String] = [:]) -> HTTPResponse {
    var all = headers
    all["Content-Type"] = "application/json"
    return HTTPResponse(status: status, headers: all, body: Data(text.utf8))
}

func makeGraphChat(
    id: String,
    topic: String? = nil,
    type: String = "group",
    previewAt: Date? = nil,
    previewText: String? = nil,
    fromId: String? = nil,
    readAt: Date? = nil,
    hidden: Bool = false
) -> GraphChat {
    var preview: GraphChatMessageInfo?
    if let previewAt {
        preview = GraphChatMessageInfo(
            id: "m-\(id)-\(Int(previewAt.timeIntervalSince1970))",
            createdDateTime: previewAt,
            isDeleted: false,
            messageType: "message",
            body: GraphItemBody(contentType: "text", content: previewText ?? "hello"),
            from: GraphIdentitySet(user: GraphIdentity(id: fromId, displayName: "Sender"), application: nil, device: nil))
    }
    return GraphChat(
        id: id,
        topic: topic,
        chatType: type,
        lastUpdatedDateTime: previewAt,
        viewpoint: GraphChatViewpoint(isHidden: hidden, lastMessageReadDateTime: readAt),
        lastMessagePreview: preview,
        members: nil)
}
