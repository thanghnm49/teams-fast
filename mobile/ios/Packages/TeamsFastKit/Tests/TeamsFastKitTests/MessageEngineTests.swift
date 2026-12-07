import Foundation
import XCTest
import TFCore
@testable import TFGraph
import TFStorage
@testable import TFSync

// MARK: Fakes

final class TestClock: TFClock, @unchecked Sendable {
    private let lock = NSLock()
    private var current: Date

    init(_ start: Date) { current = start }

    var now: Date {
        lock.lock(); defer { lock.unlock() }
        return current
    }

    func advance(_ seconds: TimeInterval) {
        lock.lock(); defer { lock.unlock() }
        current = current.addingTimeInterval(seconds)
    }
}

final class LockedBox<Value>: @unchecked Sendable {
    private let lock = NSLock()
    private var stored: Value

    init(_ value: Value) { stored = value }

    var value: Value {
        get { lock.lock(); defer { lock.unlock() }; return stored }
        set { lock.lock(); defer { lock.unlock() }; stored = newValue }
    }
}

final class FakeChatStore: ChatStore, @unchecked Sendable {
    private let lock = NSLock()
    private var chats: [String: Chat] = [:]

    init(_ chats: [Chat]) {
        for chat in chats { self.chats[chat.id] = chat }
    }

    func chat(id: String) async -> Chat? {
        current(id)
    }

    func store(chat: Chat) async {
        put(chat)
    }

    private func put(_ chat: Chat) {
        lock.lock(); defer { lock.unlock() }
        chats[chat.id] = chat
    }

    func current(_ id: String) -> Chat? {
        lock.lock(); defer { lock.unlock() }
        return chats[id]
    }
}

/// Scripted Graph. Set the closures before the engine runs; every call is recorded by name.
final class FakeMessageSource: MessageSource, @unchecked Sendable {
    private let lock = NSLock()
    private var recorded: [String] = []
    private var gate: CheckedContinuation<Void, Never>?
    private var gateOpen = true

    var onLatest: @Sendable (String) throws -> GraphPage<GraphChatMessage> = { _ in GraphPage(items: [], nextLink: nil) }
    var onBefore: @Sendable (String, Date) throws -> GraphPage<GraphChatMessage> = { _, _ in GraphPage(items: [], nextLink: nil) }
    var onModified: @Sendable (String, Date) throws -> GraphPage<GraphChatMessage> = { _, _ in GraphPage(items: [], nextLink: nil) }
    var onNextLink: @Sendable (String) throws -> GraphPage<GraphChatMessage> = { _ in GraphPage(items: [], nextLink: nil) }
    var onSend: @Sendable (String, OutgoingMessage) throws -> GraphChatMessage = { _, _ in throw URLError(.notConnectedToInternet) }
    var onReaction: @Sendable (Bool, String) throws -> Void = { _, _ in }
    var onMarkRead: @Sendable (String) throws -> Void = { _ in }
    var onUpdate: @Sendable (String, OutgoingMessage) throws -> Void = { _, _ in }
    var onCreateChat: @Sendable ([String], String?) throws -> GraphChat = { _, _ in throw URLError(.badServerResponse) }

    private func record(_ entry: String) {
        lock.lock(); defer { lock.unlock() }
        recorded.append(entry)
    }

    var calls: [String] {
        lock.lock(); defer { lock.unlock() }
        return recorded
    }

    func count(prefix: String) -> Int {
        calls.filter { $0.hasPrefix(prefix) }.count
    }

    /// While closed, reaction calls wait (to test the in-flight guard).
    func closeGate() {
        lock.lock(); defer { lock.unlock() }
        gateOpen = false
    }

    func openGate() {
        lock.lock()
        gateOpen = true
        let waiting = gate
        gate = nil
        lock.unlock()
        waiting?.resume()
    }

    private func waitAtGate() async {
        await withCheckedContinuation { (continuation: CheckedContinuation<Void, Never>) in
            lock.lock()
            if gateOpen {
                lock.unlock()
                continuation.resume()
            } else {
                gate = continuation
                lock.unlock()
            }
        }
    }

    func latestMessages(chatId: String, top: Int) async throws -> GraphPage<GraphChatMessage> {
        record("latest:\(chatId)")
        return try onLatest(chatId)
    }

    func messages(chatId: String, before: Date, top: Int) async throws -> GraphPage<GraphChatMessage> {
        record("before:\(chatId)")
        return try onBefore(chatId, before)
    }

    func messages(chatId: String, modifiedSince: Date, top: Int) async throws -> GraphPage<GraphChatMessage> {
        record("modified:\(chatId)")
        return try onModified(chatId, modifiedSince)
    }

    func messagesPage(nextLink: String) async throws -> GraphPage<GraphChatMessage> {
        record("next:\(nextLink)")
        return try onNextLink(nextLink)
    }

    func sendMessage(chatId: String, message: OutgoingMessage) async throws -> GraphChatMessage {
        record("send:\(chatId)")
        return try onSend(chatId, message)
    }

    func updateMessage(chatId: String, messageId: String, message: OutgoingMessage) async throws {
        record("update:\(messageId)")
        try onUpdate(messageId, message)
    }

    func softDeleteMessage(userId: String, chatId: String, messageId: String) async throws {
        record("delete:\(messageId)")
    }

    func setReaction(chatId: String, messageId: String, reactionType: String) async throws {
        record("react:\(messageId):\(reactionType)")
        await waitAtGate()
        try onReaction(true, reactionType)
    }

    func unsetReaction(chatId: String, messageId: String, reactionType: String) async throws {
        record("unreact:\(messageId):\(reactionType)")
        await waitAtGate()
        try onReaction(false, reactionType)
    }

    func markChatRead(chatId: String, userId: String, tenantId: String) async throws {
        record("markRead:\(chatId)")
        try onMarkRead(chatId)
    }

    func createChat(myUserId: String, otherUserIds: [String], topic: String?) async throws -> GraphChat {
        record("createChat")
        return try onCreateChat(otherUserIds, topic)
    }

    func chat(id: String) async throws -> GraphChat {
        record("chat:\(id)")
        return GraphChat(id: id, chatType: "group")
    }
}

/// Counts writes to the message cache.
final class CountingMessageCache: MessageCache, @unchecked Sendable {
    private let inner: CacheDatabase
    private let lock = NSLock()
    private var upserts = 0
    private var prunes = 0

    init(_ inner: CacheDatabase) { self.inner = inner }

    var upsertCalls: Int { lock.lock(); defer { lock.unlock() }; return upserts }
    var pruneCalls: Int { lock.lock(); defer { lock.unlock() }; return prunes }

    func loadChatMessages(chatId: String, limit: Int, before: Date?) throws -> [ChatMessage] {
        try inner.loadChatMessages(chatId: chatId, limit: limit, before: before)
    }

    func chatMessages(chatId: String, ids: [String]) throws -> [String: ChatMessage] {
        try inner.chatMessages(chatId: chatId, ids: ids)
    }

    func upsertChatMessages(_ messages: [ChatMessage]) throws {
        lock.lock(); upserts += 1; lock.unlock()
        try inner.upsertChatMessages(messages)
    }

    func deleteChatMessage(chatId: String, id: String) throws { try inner.deleteChatMessage(chatId: chatId, id: id) }
    func loadUnconfirmedMessages() throws -> [ChatMessage] { try inner.loadUnconfirmedMessages() }

    func pruneMessages(chatId: String, keep: Int) throws -> Int {
        lock.lock(); prunes += 1; lock.unlock()
        return try inner.pruneMessages(chatId: chatId, keep: keep)
    }

    func syncState(chatId: String) throws -> ChatSyncState { try inner.syncState(chatId: chatId) }
    func setSyncState(_ state: ChatSyncState, chatId: String) throws { try inner.setSyncState(state, chatId: chatId) }
    func upsertChats(_ chats: [Chat]) throws { try inner.upsertChats(chats) }
}

final class MessagesRecorder: @unchecked Sendable {
    private let lock = NSLock()
    private var items: [MessagesUpdate] = []
    private var task: Task<Void, Never>?

    init(_ stream: AsyncStream<MessagesUpdate>) {
        task = Task { [weak self] in
            for await update in stream {
                self?.append(update)
            }
        }
    }

    deinit { task?.cancel() }

    private func append(_ update: MessagesUpdate) {
        lock.lock(); defer { lock.unlock() }
        items.append(update)
    }

    var updates: [MessagesUpdate] {
        lock.lock(); defer { lock.unlock() }
        return items
    }

    func wait(count: Int, timeout: TimeInterval = 5) async -> Bool {
        let deadline = Date().addingTimeInterval(timeout)
        while Date() < deadline {
            if updates.count >= count { return true }
            try? await Task.sleep(nanoseconds: 5_000_000)
        }
        return false
    }
}

// MARK: Tests

final class MessageEngineTests: XCTestCase {
    private let t0 = Date(timeIntervalSince1970: 1_700_000_000)
    private let me = "me-id"
    private let chatId = "19:chat"

    private func makeCache() throws -> CacheDatabase {
        try CacheDatabase(path: nil, protector: try AESGCMCacheProtector(key: AESGCMCacheProtector.generateKey()))
    }

    private func gm(
        _ id: String, at offset: TimeInterval, from: String = "other", text: String = "hi", modified: TimeInterval? = nil,
        reactions: [GraphChatMessageReaction]? = nil
    ) -> GraphChatMessage {
        GraphChatMessage(
            id: id,
            createdDateTime: t0.addingTimeInterval(offset),
            lastModifiedDateTime: t0.addingTimeInterval(modified ?? offset),
            from: GraphIdentitySet(user: GraphIdentity(id: from, displayName: "Name-\(from)"), application: nil, device: nil),
            body: GraphItemBody(contentType: "html", content: "<p>\(text)</p>"),
            reactions: reactions)
    }

    private struct Fixture {
        let engine: MessageEngine
        let source: FakeMessageSource
        let cache: CacheDatabase
        let chats: FakeChatStore
        let clock: TestClock
        let sleeper: ScriptedSleeper
    }

    private func makeFixture(
        chat: Chat? = nil, cache: MessageCache? = nil, options: MessageSyncOptions = MessageSyncOptions(),
        sleeper: ScriptedSleeper = ScriptedSleeper(immediateCount: 3), authentication: (@Sendable (String?) -> Void)? = nil
    ) throws -> Fixture {
        let db = try makeCache()
        let source = FakeMessageSource()
        let chats = FakeChatStore([chat ?? Chat(id: chatId, kind: .group, lastMessageAt: t0, lastReadAt: t0)])
        let clock = TestClock(t0.addingTimeInterval(1000))
        let counter = LockedBox(0)
        let engine = MessageEngine(
            source: source, cache: cache ?? db, chats: chats,
            me: SyncIdentity(userId: me, displayName: "Me", tenantId: "tenant"),
            options: options, clock: clock,
            sleep: { seconds in try await sleeper.sleep(seconds) },
            random: { 0 },
            makeClientId: {
                counter.value += 1
                return "client\(counter.value)"
            },
            onAuthenticationRequired: authentication)
        return Fixture(engine: engine, source: source, cache: db, chats: chats, clock: clock, sleeper: sleeper)
    }

    // MARK: Poll

    func testFirstSyncCachesEmitsAndSetsTheCursor() async throws {
        let f = try makeFixture()
        let first = [gm("m2", at: 20), gm("m1", at: 10)]
        f.source.onLatest = { _ in GraphPage(items: first, nextLink: "https://graph.microsoft.com/v1.0/more") }
        let recorder = MessagesRecorder(await f.engine.updates())

        try await f.engine.syncOnce(chatId: chatId)

        let cached = try f.cache.loadChatMessages(chatId: chatId, limit: 10)
        XCTAssertEqual(cached.map(\.id), ["m1", "m2"])
        let state = try f.cache.syncState(chatId: chatId)
        XCTAssertEqual(state.cursor, ChatMessage.round(t0.addingTimeInterval(20)))
        XCTAssertTrue(state.hasMoreHistory)
        XCTAssertEqual(state.oldestLoaded, t0.addingTimeInterval(10))
        let ok = await recorder.wait(count: 1)
        XCTAssertTrue(ok)
        XCTAssertEqual(recorder.updates.first?.upserted.map(\.id).sorted(), ["m1", "m2"])
        XCTAssertEqual(f.source.calls, ["latest:\(chatId)"])
    }

    func testPollDropsMessagesEqualToTheCacheAndWritesNothing() async throws {
        let counting = CountingMessageCache(try makeCache())
        let f = try makeFixture(cache: counting)
        let same = gm("m1", at: 10)
        f.source.onLatest = { _ in GraphPage(items: [same], nextLink: nil) }
        f.source.onModified = { _, _ in GraphPage(items: [same], nextLink: nil) }
        let recorder = MessagesRecorder(await f.engine.updates())

        try await f.engine.syncOnce(chatId: chatId)
        let upsertsAfterFirst = counting.upsertCalls
        let prunesAfterFirst = counting.pruneCalls
        try await f.engine.syncOnce(chatId: chatId)
        try await f.engine.syncOnce(chatId: chatId)

        XCTAssertEqual(counting.upsertCalls, upsertsAfterFirst, "an unchanged poll must not write")
        XCTAssertEqual(counting.pruneCalls, prunesAfterFirst, "an unchanged poll must not prune")
        _ = await recorder.wait(count: 1)
        try await Task.sleep(nanoseconds: 50_000_000)
        XCTAssertEqual(recorder.updates.count, 1, "an unchanged poll must not emit")
        XCTAssertEqual(f.source.count(prefix: "modified:"), 2)
    }

    func testPollAppliesEditsDeletionsAndReactions() async throws {
        let f = try makeFixture()
        let initial = [gm("m1", at: 10, text: "old"), gm("m2", at: 20)]
        f.source.onLatest = { _ in GraphPage(items: initial, nextLink: nil) }
        try await f.engine.syncOnce(chatId: chatId)
        let recorder = MessagesRecorder(await f.engine.updates())

        var deleted = gm("m2", at: 20, modified: 40)
        deleted.deletedDateTime = t0.addingTimeInterval(40)
        let reaction = GraphChatMessageReaction(
            reactionType: "like", displayName: nil, reactionContentUrl: nil, createdDateTime: t0.addingTimeInterval(31),
            user: GraphReactionIdentitySet(user: GraphIdentity(id: "u9", displayName: nil)))
        let changes = [deleted, gm("m1", at: 10, text: "new", modified: 30, reactions: [reaction])]
        f.source.onModified = { _, _ in GraphPage(items: changes, nextLink: nil) }

        try await f.engine.syncOnce(chatId: chatId)

        let cached = try f.cache.loadChatMessages(chatId: chatId, limit: 10)
        XCTAssertEqual(cached[0].bodyContent, "<p>new</p>")
        XCTAssertEqual(cached[0].reactions.first?.reactionType, "\u{1F44D}")
        XCTAssertNotNil(cached[1].deletedAt)
        let ok = await recorder.wait(count: 1)
        XCTAssertTrue(ok)
        XCTAssertEqual(Set(recorder.updates[0].upserted.map(\.id)), ["m1", "m2"])
    }

    func testChangePagesAreFollowedUpToTheLimit() async throws {
        var options = MessageSyncOptions()
        options.maxChangePages = 2
        let f = try makeFixture(options: options)
        let first = gm("m1", at: 10)
        f.source.onLatest = { _ in GraphPage(items: [first], nextLink: nil) }
        try await f.engine.syncOnce(chatId: chatId)
        let second = gm("m2", at: 20)
        let third = gm("m3", at: 30)
        f.source.onModified = { _, _ in GraphPage(items: [second], nextLink: "https://graph.microsoft.com/v1.0/p2") }
        f.source.onNextLink = { _ in GraphPage(items: [third], nextLink: "https://graph.microsoft.com/v1.0/p3") }

        try await f.engine.syncOnce(chatId: chatId)

        XCTAssertEqual(f.source.count(prefix: "next:"), 1, "two pages at most")
        XCTAssertEqual(try f.cache.loadChatMessages(chatId: chatId, limit: 10).map(\.id), ["m1", "m2", "m3"])
    }

    func testSummaryFollowsTheNewestMessageButNeverMovesBack() async throws {
        let f = try makeFixture()
        let page = [gm("m2", at: 50, from: "other", text: "Chào <b>bạn</b>"), gm("m1", at: 10)]
        f.source.onLatest = { _ in GraphPage(items: page, nextLink: nil) }

        try await f.engine.syncOnce(chatId: chatId)

        let chat = try XCTUnwrap(f.chats.current(chatId))
        XCTAssertEqual(chat.lastMessageId, "m2")
        XCTAssertEqual(chat.lastMessageAt, t0.addingTimeInterval(50))
        XCTAssertEqual(chat.lastMessagePreview, "Chào bạn")
        XCTAssertEqual(chat.lastMessageFromId, "other")
        XCTAssertEqual(chat.lastReadAt, t0, "someone else's message stays unread")
        XCTAssertTrue(chat.isUnread(myUserId: me))

        let older = gm("m0", at: 5, modified: 60)
        f.source.onModified = { _, _ in GraphPage(items: [older], nextLink: nil) }
        try await f.engine.syncOnce(chatId: chatId)
        XCTAssertEqual(f.chats.current(chatId)?.lastMessageId, "m2")
    }

    func testMyOwnNewMessageAlsoMarksTheSummaryRead() async throws {
        let f = try makeFixture()
        let mine = gm("m1", at: 50, from: me.uppercased())
        f.source.onLatest = { _ in GraphPage(items: [mine], nextLink: nil) }
        try await f.engine.syncOnce(chatId: chatId)
        let chat = try XCTUnwrap(f.chats.current(chatId))
        XCTAssertEqual(chat.lastReadAt, t0.addingTimeInterval(50))
        XCTAssertFalse(chat.isUnread(myUserId: me))
    }

    // MARK: History

    func testLoadOlderUsesTheCacheBeforeGraph() async throws {
        let f = try makeFixture()
        let cached = (0..<5).map { ChatMessage(id: "c\($0)", chatId: chatId, createdAt: t0.addingTimeInterval(Double($0))) }
        try f.cache.upsertChatMessages(cached)

        let page = try await f.engine.loadOlder(chatId: chatId, oldest: t0.addingTimeInterval(4), pageSize: 3)

        XCTAssertEqual(page.messages.map(\.id), ["c1", "c2", "c3"])
        XCTAssertTrue(page.hasMore)
        XCTAssertTrue(f.source.calls.isEmpty)
    }

    func testLoadOlderFetchesFromGraphWhenTheCacheRunsOutAndRemembersTheEnd() async throws {
        let f = try makeFixture()
        try f.cache.upsertChats([Chat(id: chatId)])
        let anchor = t0.addingTimeInterval(100)
        try f.cache.upsertChatMessages([ChatMessage(id: "c0", chatId: chatId, createdAt: anchor)])
        let history = [gm("g2", at: 90), gm("g1", at: 80)]
        f.source.onBefore = { _, before in
            XCTAssertEqual(before, anchor, "continues before the oldest cached message")
            return GraphPage(items: history, nextLink: nil)
        }

        let page = try await f.engine.loadOlder(chatId: chatId, oldest: t0.addingTimeInterval(101), pageSize: 50)

        XCTAssertEqual(page.messages.map(\.id), ["g1", "g2", "c0"])
        XCTAssertFalse(page.hasMore)
        XCTAssertFalse(try f.cache.syncState(chatId: chatId).hasMoreHistory)
        XCTAssertEqual(try f.cache.loadChatMessages(chatId: chatId, limit: 10).count, 3, "fetched history is cached")

        let again = try await f.engine.loadOlder(chatId: chatId, oldest: t0.addingTimeInterval(80), pageSize: 50)
        XCTAssertEqual(f.source.count(prefix: "before:"), 1, "no second request once the end is known")
        XCTAssertFalse(again.hasMore)
    }

    // MARK: Send

    func testOptimisticSendIsReplacedByTheServerCopy() async throws {
        let f = try makeFixture()
        let myId = me
        let created = t0.addingTimeInterval(1010)
        f.source.onSend = { _, outgoing in
            GraphChatMessage(
                id: "srv1", createdDateTime: created, lastModifiedDateTime: created,
                from: GraphIdentitySet(user: GraphIdentity(id: myId, displayName: "Me"), application: nil, device: nil),
                body: GraphItemBody(contentType: "html", content: outgoing.html))
        }
        let recorder = MessagesRecorder(await f.engine.updates())

        let local = await f.engine.send(chatId: chatId, text: "  Xin chào  ")
        XCTAssertEqual(local.state, .pending)
        XCTAssertEqual(local.id, "local:client1")
        XCTAssertEqual(local.fromUserId, me)
        XCTAssertEqual(local.bodyContent, "<p>Xin ch&#224;o</p>")
        XCTAssertEqual(try f.cache.loadChatMessages(chatId: chatId, limit: 5).first?.state, .pending, "stored before the request finishes")

        await f.engine.waitForSends()

        let ok = await recorder.wait(count: 2)
        XCTAssertTrue(ok)
        XCTAssertEqual(recorder.updates[0].upserted.first?.id, "local:client1")
        XCTAssertEqual(recorder.updates[1].removedIds, ["local:client1"])
        let server = try XCTUnwrap(recorder.updates[1].upserted.first)
        XCTAssertEqual(server.id, "srv1")
        XCTAssertEqual(server.clientId, "client1", "the row keeps its identity")
        XCTAssertEqual(server.rowId, local.rowId)
        XCTAssertEqual(try f.cache.loadChatMessages(chatId: chatId, limit: 5).map(\.id), ["srv1"])
        let chat = try XCTUnwrap(f.chats.current(chatId))
        XCTAssertEqual(chat.lastMessageId, "srv1")
        XCTAssertEqual(chat.lastReadAt, server.createdAt)
    }

    func testSendBuildsMentionsAndReplyQuote() async throws {
        let f = try makeFixture()
        let captured = LockedBox<OutgoingMessage?>(nil)
        let reply = gm("srv", at: 1010, from: me)
        f.source.onSend = { _, outgoing in
            captured.value = outgoing
            return reply
        }
        let quote = ReplyQuote(messageId: "m0", senderName: "Lan", previewText: "câu hỏi")
        _ = await f.engine.send(
            chatId: chatId, text: "ok Lan",
            mentions: [ComposerMention(start: 3, length: 3, userId: "u-lan", displayName: "Lan")], reply: quote)
        await f.engine.waitForSends()

        let outgoing = try XCTUnwrap(captured.value)
        XCTAssertTrue(outgoing.html.hasPrefix("<blockquote><strong>Lan</strong><br>"))
        XCTAssertTrue(outgoing.html.contains("<at id=\"0\">Lan</at>"))
        XCTAssertEqual(outgoing.mentions.map(\.userId), ["u-lan"])
    }

    func testFailedSendCanBeRetriedThenSucceeds() async throws {
        let f = try makeFixture()
        let attempts = LockedBox(0)
        let success = gm("srv1", at: 1010, from: me)
        f.source.onSend = { _, _ in
            attempts.value += 1
            if attempts.value == 1 { throw URLError(.notConnectedToInternet) }
            return success
        }
        let recorder = MessagesRecorder(await f.engine.updates())

        _ = await f.engine.send(chatId: chatId, text: "hello")
        await f.engine.waitForSends()
        let ok = await recorder.wait(count: 2)
        XCTAssertTrue(ok)
        let failed = try XCTUnwrap(recorder.updates[1].upserted.first)
        XCTAssertEqual(failed.state, .failed)
        XCTAssertEqual(failed.errorMessage, "Network unavailable. The message was not sent.")
        XCTAssertEqual(try f.cache.loadUnconfirmedMessages().first?.state, .failed)

        await f.engine.retrySend(failed)
        await f.engine.waitForSends()

        XCTAssertEqual(attempts.value, 2)
        XCTAssertTrue(try f.cache.loadUnconfirmedMessages().isEmpty)
        XCTAssertEqual(try f.cache.loadChatMessages(chatId: chatId, limit: 5).map(\.id), ["srv1"])
    }

    func testFailedSendCanBeDiscarded() async throws {
        let f = try makeFixture()
        f.source.onSend = { _, _ in throw GraphServiceError(statusCode: 403, code: "Forbidden", message: "nope") }
        _ = await f.engine.send(chatId: chatId, text: "hello")
        await f.engine.waitForSends()
        let failed = try XCTUnwrap(try f.cache.loadUnconfirmedMessages().first)
        XCTAssertEqual(failed.errorMessage, "You don't have permission to send to this chat.")
        let recorder = MessagesRecorder(await f.engine.updates())

        await f.engine.discardLocal(failed)

        let ok = await recorder.wait(count: 1)
        XCTAssertTrue(ok)
        XCTAssertEqual(recorder.updates[0].removedIds, [failed.id])
        XCTAssertTrue(try f.cache.loadChatMessages(chatId: chatId, limit: 5).isEmpty)
    }

    func testAuthenticationFailureOnSendIsReported() async throws {
        let claims = LockedBox<String?>("unset")
        let f = try makeFixture(authentication: { claims.value = $0 })
        f.source.onSend = { _, _ in throw AuthenticationRequiredError(claims: "{\"c\":1}") }
        _ = await f.engine.send(chatId: chatId, text: "hello")
        await f.engine.waitForSends()
        XCTAssertEqual(claims.value, "{\"c\":1}")
        XCTAssertEqual(try f.cache.loadUnconfirmedMessages().first?.errorMessage, "Sign-in required. Sign in again, then retry.")
    }

    func testFailedLocalMessageIsReconciledWhenThePollSeesTheServerCopy() async throws {
        let f = try makeFixture()
        f.source.onSend = { _, _ in throw URLError(.timedOut) }
        _ = await f.engine.send(chatId: chatId, text: "same words")
        await f.engine.waitForSends()
        let failed = try XCTUnwrap(try f.cache.loadUnconfirmedMessages().first)
        XCTAssertEqual(failed.errorMessage, "The request timed out. It may or may not have been delivered.")
        let recorder = MessagesRecorder(await f.engine.updates())
        let serverCopy = gm("srv", at: 1005, from: me, text: "same words")
        f.source.onLatest = { _ in GraphPage(items: [serverCopy], nextLink: nil) }

        try await f.engine.syncOnce(chatId: chatId)

        let ok = await recorder.wait(count: 1)
        XCTAssertTrue(ok)
        XCTAssertEqual(recorder.updates[0].removedIds, [failed.id])
        XCTAssertTrue(try f.cache.loadUnconfirmedMessages().isEmpty)
    }

    func testInterruptedPendingSendsBecomeFailedAtTheNextStart() async throws {
        let f = try makeFixture()
        try f.cache.upsertChatMessages([ChatMessage(id: "local:x", chatId: chatId, clientId: "x", state: .pending, createdAt: t0)])
        await f.engine.failInterruptedSends()
        let failed = try XCTUnwrap(try f.cache.loadUnconfirmedMessages().first)
        XCTAssertEqual(failed.state, .failed)
    }

    // MARK: Edit and delete

    func testEditAndDeleteUpdateTheCacheAfterTheServerAccepted() async throws {
        let f = try makeFixture()
        let original = ChatMessage(
            id: "m1", chatId: chatId, fromUserId: me, createdAt: t0, bodyContent: "<p>old</p>",
            reactions: [MessageReaction(reactionType: "\u{1F44D}", userId: "u")])
        try f.cache.upsertChatMessages([original])
        let recorder = MessagesRecorder(await f.engine.updates())

        try await f.engine.edit(original, newText: "edited")
        var cached = try XCTUnwrap(try f.cache.loadChatMessages(chatId: chatId, limit: 1).first)
        XCTAssertEqual(cached.bodyContent, "<p>edited</p>")
        XCTAssertNotNil(cached.lastEditedAt)

        try await f.engine.delete(cached)
        cached = try XCTUnwrap(try f.cache.loadChatMessages(chatId: chatId, limit: 1).first)
        XCTAssertNotNil(cached.deletedAt)
        XCTAssertEqual(cached.bodyContent, "")
        XCTAssertTrue(cached.reactions.isEmpty)

        XCTAssertEqual(f.source.calls, ["update:m1", "delete:m1"])
        let ok = await recorder.wait(count: 2)
        XCTAssertTrue(ok)
    }

    func testEditFailureLeavesTheMessageUntouched() async throws {
        let f = try makeFixture()
        f.source.onUpdate = { _, _ in throw GraphServiceError(statusCode: 403, message: "no") }
        let original = ChatMessage(id: "m1", chatId: chatId, fromUserId: me, createdAt: t0, bodyContent: "<p>old</p>")
        try f.cache.upsertChatMessages([original])
        do {
            try await f.engine.edit(original, newText: "new")
            XCTFail("expected an error")
        } catch {}
        XCTAssertEqual(try f.cache.loadChatMessages(chatId: chatId, limit: 1).first?.bodyContent, "<p>old</p>")
    }

    // MARK: Reactions

    func testReactionIsShownFirstAndRolledBackWhenGraphFails() async throws {
        let f = try makeFixture()
        let message = ChatMessage(id: "m1", chatId: chatId, createdAt: t0, bodyContent: "<p>x</p>")
        try f.cache.upsertChatMessages([message])
        f.source.onReaction = { _, _ in throw GraphServiceError(statusCode: 500, message: "boom") }
        let recorder = MessagesRecorder(await f.engine.updates())

        do {
            try await f.engine.toggleReaction(message, reaction: "\u{1F44D}")
            XCTFail("expected an error")
        } catch let error as GraphServiceError {
            XCTAssertEqual(error.statusCode, 500)
        }

        let ok = await recorder.wait(count: 2)
        XCTAssertTrue(ok)
        XCTAssertEqual(recorder.updates[0].upserted.first?.reactions.first?.userId, me, "shown before the request finished")
        XCTAssertTrue(recorder.updates[1].upserted.first?.reactions.isEmpty ?? false, "rolled back")
        XCTAssertTrue(try f.cache.loadChatMessages(chatId: chatId, limit: 1).first?.reactions.isEmpty ?? false)
    }

    func testRemovingMyReactionRestoresItWhenGraphFails() async throws {
        let f = try makeFixture()
        let mine = MessageReaction(reactionType: "\u{1F44D}", userId: me, createdAt: t0)
        let other = MessageReaction(reactionType: "\u{1F44D}", userId: "u2", createdAt: t0)
        let message = ChatMessage(id: "m1", chatId: chatId, createdAt: t0, reactions: [other, mine])
        try f.cache.upsertChatMessages([message])
        f.source.onReaction = { _, _ in throw URLError(.notConnectedToInternet) }

        do {
            try await f.engine.toggleReaction(message, reaction: "\u{1F44D}")
            XCTFail("expected an error")
        } catch is URLError {}

        let reactions = try XCTUnwrap(try f.cache.loadChatMessages(chatId: chatId, limit: 1).first).reactions
        XCTAssertEqual(Set(reactions.compactMap(\.userId)), [me, "u2"])
        XCTAssertEqual(f.source.calls, ["unreact:m1:\u{1F44D}"])
    }

    func testSecondToggleOfTheSameReactionWhileInFlightIsIgnored() async throws {
        let f = try makeFixture()
        let message = ChatMessage(id: "m1", chatId: chatId, createdAt: t0)
        try f.cache.upsertChatMessages([message])
        f.source.closeGate()

        let engine = f.engine
        let source = f.source
        let first = Task { try await engine.toggleReaction(message, reaction: "\u{1F44D}") }
        try await waitUntil { source.count(prefix: "react:") == 1 }
        try await f.engine.toggleReaction(message, reaction: "\u{1F44D}\u{FE0F}")
        f.source.openGate()
        try await first.value

        XCTAssertEqual(f.source.count(prefix: "react:"), 1)
        XCTAssertEqual(f.source.count(prefix: "unreact:"), 0)
        XCTAssertEqual(try f.cache.loadChatMessages(chatId: chatId, limit: 1).first?.reactions.count, 1)
    }

    // MARK: Mark read

    func testMarkReadIsMonotonicAndFollowsTheNewestCachedMessage() async throws {
        let unread = Chat(
            id: chatId, kind: .group, lastMessageId: "m1", lastMessageAt: t0.addingTimeInterval(10), lastMessageFromId: "other", lastReadAt: t0)
        let f = try makeFixture(chat: unread)

        try await f.engine.markRead(chatId: chatId)
        try await f.engine.markRead(chatId: chatId)
        XCTAssertEqual(f.source.count(prefix: "markRead:"), 1, "already marked")
        XCTAssertEqual(f.chats.current(chatId)?.lastReadAt, t0.addingTimeInterval(10))

        // The open chat's own sync saw a newer message than the chat list knows.
        try f.cache.upsertChatMessages([ChatMessage(id: "m2", chatId: chatId, fromUserId: "other", createdAt: t0.addingTimeInterval(20))])
        try await f.engine.markRead(chatId: chatId)
        XCTAssertEqual(f.source.count(prefix: "markRead:"), 2)
        XCTAssertEqual(f.chats.current(chatId)?.lastReadAt, t0.addingTimeInterval(20))
        XCTAssertEqual(f.chats.current(chatId)?.lastMessageId, "m2")

        try await f.engine.markRead(chatId: chatId)
        XCTAssertEqual(f.source.count(prefix: "markRead:"), 2)
    }

    func testMarkReadSkipsReadChatsAndMyOwnMessages() async throws {
        let f = try makeFixture(chat: Chat(id: chatId, lastMessageAt: t0, lastMessageFromId: "other", lastReadAt: t0))
        try await f.engine.markRead(chatId: chatId)
        XCTAssertEqual(f.source.count(prefix: "markRead:"), 0)

        let mine = Chat(id: "other-chat", lastMessageAt: t0.addingTimeInterval(5), lastMessageFromId: me, lastReadAt: t0)
        let g = try makeFixture(chat: mine)
        try await g.engine.markRead(chatId: "other-chat")
        XCTAssertEqual(g.source.count(prefix: "markRead:"), 0)
    }

    func testMarkReadFailureLeavesTheChatUnread() async throws {
        let unread = Chat(id: chatId, lastMessageAt: t0.addingTimeInterval(10), lastMessageFromId: "other", lastReadAt: t0)
        let f = try makeFixture(chat: unread)
        f.source.onMarkRead = { _ in throw URLError(.notConnectedToInternet) }
        do {
            try await f.engine.markRead(chatId: chatId)
            XCTFail("expected an error")
        } catch is URLError {}
        XCTAssertEqual(f.chats.current(chatId)?.lastReadAt, t0)
        f.source.onMarkRead = { _ in }
        try await f.engine.markRead(chatId: chatId)
        XCTAssertEqual(f.source.count(prefix: "markRead:"), 2, "a failed call is retried")
    }

    // MARK: Create chat

    func testCreateChatStoresTheChatInTheList() async throws {
        let f = try makeFixture()
        f.source.onCreateChat = { ids, topic in
            XCTAssertEqual(ids, ["u1", "u2"])
            XCTAssertEqual(topic, "Dự án")
            return GraphChat(
                id: "19:new", topic: topic, chatType: "group",
                members: [GraphConversationMember(id: "m", displayName: "An", userId: "u1", email: nil, tenantId: nil, roles: nil)])
        }

        let chat = try await f.engine.createChat(userIds: ["u1", "u2"], topic: "Dự án")

        XCTAssertEqual(chat.id, "19:new")
        XCTAssertEqual(chat.kind, .group)
        XCTAssertEqual(chat.lastMessageAt, f.clock.now, "a new chat sorts to the top")
        XCTAssertEqual(f.chats.current("19:new")?.topic, "Dự án")
        XCTAssertEqual(f.source.count(prefix: "chat:"), 0, "members came with the response")
    }

    func testCreateChatFetchesMembersWhenTheResponseHasNone() async throws {
        let f = try makeFixture()
        f.source.onCreateChat = { _, _ in GraphChat(id: "19:one", chatType: "oneOnOne") }
        _ = try await f.engine.createChat(userIds: ["u1"], topic: nil)
        XCTAssertEqual(f.source.count(prefix: "chat:19:one"), 1)
    }

    // MARK: Polling loop

    func testOpenChatPollingUsesTheForegroundInterval() async throws {
        let sleeper = ScriptedSleeper(immediateCount: 2)
        let f = try makeFixture(sleeper: sleeper)

        await f.engine.setActiveChat(chatId)
        try await waitUntil { sleeper.durations.count >= 3 }
        await f.engine.setActiveChat(nil)

        XCTAssertEqual(Array(sleeper.durations.prefix(3)), [5, 5, 5])
        XCTAssertGreaterThanOrEqual(f.source.count(prefix: "latest:") + f.source.count(prefix: "modified:"), 3)
    }

    func testBackgroundPollingIsSlower() async throws {
        let sleeper = ScriptedSleeper(immediateCount: 1)
        let f = try makeFixture(sleeper: sleeper)
        await f.engine.setForeground(false)
        await f.engine.setActiveChat(chatId)
        try await waitUntil { sleeper.durations.count >= 2 }
        await f.engine.stop()
        XCTAssertEqual(sleeper.durations.first, 30)
    }

    func testPollingBacksOffOnTransientErrorsAndStopsOnAuthentication() async throws {
        let sleeper = ScriptedSleeper(immediateCount: 5)
        let reported = LockedBox<String?>("none")
        let calls = LockedBox(0)
        let f = try makeFixture(sleeper: sleeper, authentication: { reported.value = $0 })
        f.source.onLatest = { _ in
            calls.value += 1
            switch calls.value {
            case 1: throw GraphServiceError(statusCode: 503, message: "down")
            case 2: throw URLError(.notConnectedToInternet)
            case 3: throw GraphServiceError(statusCode: 404, message: "gone")
            default: throw AuthenticationRequiredError(claims: "c")
            }
        }

        await f.engine.setActiveChat(chatId)
        try await waitUntil { reported.value == "c" }

        XCTAssertEqual(sleeper.durations, [1.0, 2.0, 60], "backoff (random 0: half of 2, then of 4), then the not-found wait")
        XCTAssertEqual(calls.value, 4)
        await f.engine.stop()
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

// MARK: Names and presence

final class FakeDirectory: DirectorySource, @unchecked Sendable {
    private let lock = NSLock()
    private var nameCalls: [String] = []
    private var presenceCalls: [[String]] = []
    var names: [String: String] = [:]
    var failing = Set<String>()
    var presenceResult: @Sendable ([String]) throws -> [GraphPresence] = { _ in [] }

    var lookedUp: [String] { lock.lock(); defer { lock.unlock() }; return nameCalls }
    var presenceRequests: [[String]] { lock.lock(); defer { lock.unlock() }; return presenceCalls }

    func userDisplayName(userId: String) async throws -> String? {
        lock.lock(); nameCalls.append(userId); lock.unlock()
        if failing.contains(userId) { throw GraphServiceError(statusCode: 500, message: "x") }
        return names[userId]
    }

    func presences(userIds: [String]) async throws -> [GraphPresence] {
        lock.lock(); presenceCalls.append(userIds); lock.unlock()
        return try presenceResult(userIds)
    }
}

final class NamesAndPresenceTests: XCTestCase {
    func testNameResolverLooksEachIdUpOnceIncludingMisses() async {
        let directory = FakeDirectory()
        directory.names = ["u1": "Lan", "u2": "Minh"]
        directory.failing = ["u3"]
        let people = PeopleDirectory()
        people.add("known", "Đã biết")
        let resolver = UserNameResolver(source: directory)

        let learned = await resolver.resolve(["u1", "U1", "u2", "u3", "u4", "known", ""], into: people)
        XCTAssertTrue(learned)
        XCTAssertEqual(people.name(for: "u1"), "Lan")
        XCTAssertEqual(people.name(for: "u2"), "Minh")
        XCTAssertNil(people.name(for: "u3"))
        XCTAssertNil(people.name(for: "u4"))

        let again = await resolver.resolve(["u1", "u3", "u4", "u2"], into: people)
        XCTAssertFalse(again)
        XCTAssertEqual(directory.lookedUp.sorted(), ["u1", "u2", "u3", "u4"], "misses are remembered too")
    }

    func testNameResolverCapsLookupsPerCall() async {
        let directory = FakeDirectory()
        let resolver = UserNameResolver(source: directory)
        _ = await resolver.resolve((0..<50).map { "u\($0)" }, into: PeopleDirectory())
        XCTAssertEqual(directory.lookedUp.count, UserNameResolver.maxLookupsPerCall)
    }

    func testPresenceTrackerReadsWatchedPeopleAndPublishesUpdates() async throws {
        let directory = FakeDirectory()
        directory.presenceResult = { ids in
            ids.map { GraphPresence(id: $0, availability: $0 == "u1" ? "Available" : "Busy", activity: "x") }
        }
        let tracker = PresenceTracker(source: directory, sleep: { _ in })
        let stream = await tracker.updates()
        await tracker.watch(["u1", "u2", "U1"])

        let list = try await tracker.refreshOnce()

        XCTAssertEqual(Set(list.map(\.userId)), ["u1", "u2"])
        XCTAssertEqual(directory.presenceRequests.first?.count, 2, "watched ids are deduplicated case-insensitively")
        let u1 = await tracker.presence(for: "U1")
        XCTAssertEqual(u1?.dot, .available)
        var iterator = stream.makeAsyncIterator()
        let published = await iterator.next()
        XCTAssertEqual(published?.count, 2)
    }

    func testPresenceIsDisabledAfterForbidden() async throws {
        let directory = FakeDirectory()
        directory.presenceResult = { _ in throw GraphServiceError(statusCode: 403, message: "no consent") }
        let tracker = PresenceTracker(source: directory, sleep: { _ in })
        await tracker.watch(["u1"])
        _ = try await tracker.refreshOnce()
        let enabled = await tracker.isEnabled
        XCTAssertFalse(enabled)
        _ = try await tracker.refreshOnce()
        XCTAssertEqual(directory.presenceRequests.count, 1, "no more requests once disabled")
    }

    func testPresenceTrackerWithNothingWatchedDoesNotCallGraph() async throws {
        let directory = FakeDirectory()
        let tracker = PresenceTracker(source: directory, sleep: { _ in })
        let result = try await tracker.refreshOnce()
        XCTAssertTrue(result.isEmpty)
        XCTAssertTrue(directory.presenceRequests.isEmpty)
    }
}
