import Foundation
import XCTest
import TFCore
@testable import TFGraph
import TFStorage
@testable import TFSync

/// Fake Graph: scripted results per call; the last one repeats once the script is exhausted.
final class FakeChatSource: ChatListSource, @unchecked Sendable {
    typealias Step = @Sendable (String?) throws -> GraphPage<GraphChat>

    private let lock = NSLock()
    private var steps: [Step]
    private var recordedLinks: [String?] = []

    init(_ steps: [Step]) {
        self.steps = steps
    }

    static func pages(_ chats: [GraphChat]) -> Step {
        { _ in GraphPage(items: chats, nextLink: nil) }
    }

    var callCount: Int {
        lock.lock(); defer { lock.unlock() }
        return recordedLinks.count
    }

    var links: [String?] {
        lock.lock(); defer { lock.unlock() }
        return recordedLinks
    }

    func listChats(nextLink: String?, top: Int) async throws -> GraphPage<GraphChat> {
        let step: Step = {
            lock.lock(); defer { lock.unlock() }
            let index = min(recordedLinks.count, steps.count - 1)
            recordedLinks.append(nextLink)
            return steps[index]
        }()
        return try step(nextLink)
    }
}

final class SyncEngineTests: XCTestCase {
    private let t0 = Date(timeIntervalSince1970: 1_700_000_000)
    private let me = "me-user"

    private func makeCache() throws -> CacheDatabase {
        try CacheDatabase(path: nil, protector: try AESGCMCacheProtector(key: AESGCMCacheProtector.generateKey()))
    }

    private func makeEngine(
        source: ChatListSource,
        cache: ChatCache,
        sleeper: ScriptedSleeper = ScriptedSleeper(immediateCount: 3),
        options: SyncOptions = SyncOptions()
    ) -> SyncEngine {
        SyncEngine(
            source: source, cache: cache, myUserId: me, options: options,
            sleep: { seconds in try await sleeper.sleep(seconds) },
            random: { 0 })
    }

    /// Subscribes with an unbounded buffer so no state is missed.
    private func record(_ engine: SyncEngine) async -> UpdateRecorder {
        UpdateRecorder(await engine.updates(buffering: .unbounded))
    }

    // MARK: Local first

    func testEmitsCacheFirstThenFetchedChatsAndPersistsThem() async throws {
        let cache = try makeCache()
        try cache.upsertChats([Chat(id: "cached", topic: "Từ bộ nhớ đệm", lastMessageAt: t0)])
        let source = FakeChatSource([
            FakeChatSource.pages([
                makeGraphChat(id: "cached", topic: "Từ bộ nhớ đệm", previewAt: t0),
                makeGraphChat(id: "fresh", topic: "Mới", previewAt: t0.addingTimeInterval(60)),
            ]),
        ])
        let engine = makeEngine(source: source, cache: cache)
        let recorder = await record(engine)

        await engine.start()

        let first = await recorder.wait { !$0.chats.isEmpty }
        XCTAssertEqual(first?.chats.map(\.id), ["cached"], "the cache is emitted before the network answers")
        XCTAssertEqual(first?.connection, .connecting)

        let online = await recorder.wait { $0.connection == .online && $0.chats.count == 2 }
        XCTAssertEqual(online?.chats.map(\.id), ["fresh", "cached"], "newest message first")

        await engine.stop()
        XCTAssertEqual(Set(try cache.loadChats().map(\.id)), ["cached", "fresh"], "fetched chats were persisted")
    }

    func testEmptyCacheStillSyncs() async throws {
        let source = FakeChatSource([FakeChatSource.pages([makeGraphChat(id: "a", previewAt: t0)])])
        let engine = makeEngine(source: source, cache: try makeCache())
        let recorder = await record(engine)
        await engine.start()
        let update = await recorder.wait { $0.connection == .online && $0.chats.count == 1 }
        XCTAssertNotNil(update)
        await engine.stop()
    }

    // MARK: Merge rules

    func testSyncNeverMovesLastMessageOrReadMarkerBackwards() async throws {
        let cache = try makeCache()
        let newest = t0.addingTimeInterval(600)
        try cache.upsertChats([Chat(id: "c", lastMessageId: "newest", lastMessageAt: newest, lastMessagePreview: "newest", lastReadAt: newest)])
        let lagging = makeGraphChat(id: "c", previewAt: t0, previewText: "old", readAt: t0)
        let engine = makeEngine(source: FakeChatSource([FakeChatSource.pages([lagging])]), cache: cache)

        try await engine.syncOnce()

        let chats = await engine.currentChats()
        XCTAssertEqual(chats.first?.lastMessageAt, newest)
        XCTAssertEqual(chats.first?.lastMessagePreview, "newest")
        XCTAssertEqual(chats.first?.lastReadAt, newest)
    }

    func testHiddenChatsAreNotListed() async throws {
        let source = FakeChatSource([FakeChatSource.pages([
            makeGraphChat(id: "visible", previewAt: t0),
            makeGraphChat(id: "hidden", previewAt: t0.addingTimeInterval(10), hidden: true),
        ])])
        let engine = makeEngine(source: source, cache: try makeCache())
        try await engine.syncOnce()
        let ids = await engine.currentChats().map(\.id)
        XCTAssertEqual(ids, ["visible"])
    }

    func testUnchangedChatsAreNotWrittenOrEmittedAgain() async throws {
        let cache = CountingCache(try makeCache())
        let source = FakeChatSource([FakeChatSource.pages([makeGraphChat(id: "c", previewAt: t0)])])
        let engine = makeEngine(source: source, cache: cache)
        try await engine.syncOnce()
        try await engine.syncOnce()
        XCTAssertEqual(cache.upsertCalls, 1)
    }

    // MARK: Paging

    func testFirstSyncFollowsNextLinksLaterSyncsReadOnePage() async throws {
        let t0 = self.t0
        let source = FakeChatSource([
            { link in
                XCTAssertNil(link)
                return GraphPage(items: [makeGraphChat(id: "a", previewAt: t0)], nextLink: "https://graph.microsoft.com/v1.0/me/chats?$skiptoken=p2")
            },
            { link in
                XCTAssertEqual(link, "https://graph.microsoft.com/v1.0/me/chats?$skiptoken=p2")
                return GraphPage(items: [makeGraphChat(id: "b", previewAt: t0.addingTimeInterval(-5))], nextLink: nil)
            },
            { _ in GraphPage(items: [makeGraphChat(id: "a", previewAt: t0)], nextLink: "https://graph.microsoft.com/v1.0/me/chats?$skiptoken=p2") },
        ])
        let engine = makeEngine(source: source, cache: try makeCache())

        try await engine.syncOnce()
        XCTAssertEqual(source.callCount, 2)
        let afterFirst = await engine.currentChats()
        XCTAssertEqual(afterFirst.map(\.id), ["a", "b"])

        try await engine.syncOnce()
        XCTAssertEqual(source.callCount, 3, "an account with chats only reads the first page")
    }

    // MARK: Polling, errors, lifecycle

    func testForegroundPollingUsesTheForegroundInterval() async throws {
        let sleeper = ScriptedSleeper(immediateCount: 2)
        let source = FakeChatSource([FakeChatSource.pages([makeGraphChat(id: "a", previewAt: t0)])])
        let engine = makeEngine(source: source, cache: try makeCache(), sleeper: sleeper)

        await engine.start()
        try await waitUntil { sleeper.durations.count >= 3 }
        await engine.stop()

        XCTAssertEqual(Array(sleeper.durations.prefix(3)), [15, 15, 15])
        let foreground = await engine.interval(foreground: true)
        let background = await engine.interval(foreground: false)
        XCTAssertEqual(foreground, 15)
        XCTAssertEqual(background, 60)
    }

    func testTransientFailuresBackOffThenRecover() async throws {
        let sleeper = ScriptedSleeper(immediateCount: 3)
        let source = FakeChatSource([
            { _ in throw GraphServiceError(statusCode: 503, message: "down") },
            { _ in throw URLError(.notConnectedToInternet) },
            FakeChatSource.pages([makeGraphChat(id: "a", previewAt: t0)]),
        ])
        let engine = makeEngine(source: source, cache: try makeCache(), sleeper: sleeper)
        let recorder = await record(engine)

        await engine.start()

        let offline = await recorder.wait { $0.connection == .offline }
        XCTAssertNotNil(offline)
        let online = await recorder.wait { $0.connection == .online && $0.chats.count == 1 }
        XCTAssertNotNil(online)
        try await waitUntil { sleeper.durations.count >= 3 }
        await engine.stop()
        // random = 0 -> exactly half of 2^attempt seconds: 1 s, then 2 s, then the normal 15 s interval.
        XCTAssertEqual(Array(sleeper.durations.prefix(3)), [1, 2, 15])
    }

    func testThrottlingUsesRetryAfter() async throws {
        let sleeper = ScriptedSleeper(immediateCount: 1)
        let source = FakeChatSource([
            { _ in throw GraphServiceError(statusCode: 429, message: "slow down", retryAfter: 42) },
            FakeChatSource.pages([makeGraphChat(id: "a", previewAt: t0)]),
        ])
        let engine = makeEngine(source: source, cache: try makeCache(), sleeper: sleeper)
        let recorder = await record(engine)
        await engine.start()
        let throttled = await recorder.wait { $0.connection == .throttled }
        XCTAssertNotNil(throttled)
        try await waitUntil { sleeper.durations.count >= 1 }
        await engine.stop()
        XCTAssertEqual(sleeper.durations.first, 42)
    }

    func testAuthenticationRequiredPausesUntilResumed() async throws {
        let source = FakeChatSource([
            { _ in throw AuthenticationRequiredError(claims: "{\"c\":1}") },
            FakeChatSource.pages([makeGraphChat(id: "a", previewAt: t0)]),
        ])
        let engine = makeEngine(source: source, cache: try makeCache())
        let recorder = await record(engine)

        await engine.start()
        let paused = await recorder.wait { $0.connection == .authenticationRequired(claims: "{\"c\":1}") }
        XCTAssertNotNil(paused)
        try await Task.sleep(nanoseconds: 100_000_000)
        XCTAssertEqual(source.callCount, 1, "no polling while the user has to sign in")

        await engine.resumeAfterAuthentication()
        let resumed = await recorder.wait { $0.connection == .online && $0.chats.count == 1 }
        XCTAssertNotNil(resumed)
        await engine.stop()
    }

    func testStopEndsPollingAndStartResumesIt() async throws {
        let sleeper = ScriptedSleeper(immediateCount: 1)
        let source = FakeChatSource([FakeChatSource.pages([makeGraphChat(id: "a", previewAt: t0)])])
        let engine = makeEngine(source: source, cache: try makeCache(), sleeper: sleeper)

        await engine.start()
        try await waitUntil { sleeper.durations.count >= 2 }
        await engine.stop()
        try await Task.sleep(nanoseconds: 100_000_000)
        let callsWhenStopped = source.callCount
        try await Task.sleep(nanoseconds: 100_000_000)
        XCTAssertEqual(source.callCount, callsWhenStopped)

        await engine.start()
        try await waitUntil { source.callCount > callsWhenStopped }
        await engine.stop()
    }

    func testNonTransientGraphErrorUsesTheErrorInterval() async throws {
        let sleeper = ScriptedSleeper(immediateCount: 1)
        let source = FakeChatSource([{ _ in throw GraphServiceError(statusCode: 403, message: "no") }])
        let engine = makeEngine(source: source, cache: try makeCache(), sleeper: sleeper)
        await engine.start()
        try await waitUntil { sleeper.durations.count >= 1 }
        await engine.stop()
        XCTAssertEqual(sleeper.durations.first, 30)
    }

    // MARK: Helpers

    private func waitUntil(timeout: TimeInterval = 5, _ condition: @escaping @Sendable () -> Bool) async throws {
        let deadline = Date().addingTimeInterval(timeout)
        while !condition() {
            if Date() > deadline {
                XCTFail("condition not met in time")
                return
            }
            try await Task.sleep(nanoseconds: 5_000_000)
        }
    }
}

/// Wraps a cache and counts writes.
final class CountingCache: ChatCache, @unchecked Sendable {
    private let inner: ChatCache
    private let lock = NSLock()
    private var upserts = 0

    init(_ inner: ChatCache) {
        self.inner = inner
    }

    var upsertCalls: Int {
        lock.lock(); defer { lock.unlock() }
        return upserts
    }

    func loadChats() throws -> [Chat] {
        try inner.loadChats()
    }

    func upsertChats(_ chats: [Chat]) throws {
        lock.lock()
        upserts += 1
        lock.unlock()
        try inner.upsertChats(chats)
    }
}

/// Consumes a stream once, in the background, and keeps everything it saw. (A second `for await` over the same AsyncStream would
/// find it terminated, so tests wait on this record instead.)
final class UpdateRecorder: @unchecked Sendable {
    private let lock = NSLock()
    private var items: [ChatListUpdate] = []
    private var task: Task<Void, Never>?

    init(_ stream: AsyncStream<ChatListUpdate>) {
        task = Task { [weak self] in
            for await update in stream {
                self?.append(update)
            }
        }
    }

    deinit {
        task?.cancel()
    }

    private func append(_ update: ChatListUpdate) {
        lock.lock(); defer { lock.unlock() }
        items.append(update)
    }

    var updates: [ChatListUpdate] {
        lock.lock(); defer { lock.unlock() }
        return items
    }

    func wait(timeout: TimeInterval = 5, where predicate: (ChatListUpdate) -> Bool) async -> ChatListUpdate? {
        let deadline = Date().addingTimeInterval(timeout)
        while Date() < deadline {
            if let match = updates.first(where: predicate) {
                return match
            }
            try? await Task.sleep(nanoseconds: 5_000_000)
        }
        return nil
    }
}
