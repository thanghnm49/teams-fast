import Foundation
import TFCore
import TFGraph
import TFStorage

/// Who the signed-in user is, as far as sending and read marks are concerned.
public struct SyncIdentity: Equatable, Sendable {
    public let userId: String
    public let displayName: String
    public let tenantId: String

    public init(userId: String, displayName: String, tenantId: String) {
        self.userId = userId
        self.displayName = displayName
        self.tenantId = tenantId
    }
}

/// A change to the messages of one chat: messages added or replaced, and ids that disappeared (a local message that the
/// server's copy replaced, a discarded failed send).
public struct MessagesUpdate: Equatable, Sendable {
    public let chatId: String
    public let upserted: [ChatMessage]
    public let removedIds: [String]

    public init(chatId: String, upserted: [ChatMessage], removedIds: [String]) {
        self.chatId = chatId
        self.upserted = upserted
        self.removedIds = removedIds
    }
}

public struct MessageSyncOptions: Sendable, Equatable {
    public var activeChatIntervalForeground: TimeInterval
    public var activeChatIntervalBackground: TimeInterval
    public var maxCachedMessagesPerChat: Int
    public var maxChangePages: Int
    public var cursorOverlap: TimeInterval
    public var pageSize: Int
    /// Wait after a non-transient Graph error before the next poll of the open chat.
    public var errorInterval: TimeInterval
    /// Wait after a 404 (the chat is gone or not readable).
    public var notFoundInterval: TimeInterval
    public var backoff: RetryPolicy

    public init(
        activeChatIntervalForeground: TimeInterval = 5,
        activeChatIntervalBackground: TimeInterval = 30,
        maxCachedMessagesPerChat: Int = 2000,
        maxChangePages: Int = 5,
        cursorOverlap: TimeInterval = 2,
        pageSize: Int = GraphClient.maxPageSize,
        errorInterval: TimeInterval = 30,
        notFoundInterval: TimeInterval = 60,
        backoff: RetryPolicy = RetryPolicy()
    ) {
        self.activeChatIntervalForeground = activeChatIntervalForeground
        self.activeChatIntervalBackground = activeChatIntervalBackground
        self.maxCachedMessagesPerChat = maxCachedMessagesPerChat
        self.maxChangePages = maxChangePages
        self.cursorOverlap = cursorOverlap
        self.pageSize = pageSize
        self.errorInterval = errorInterval
        self.notFoundInterval = notFoundInterval
        self.backoff = backoff
    }
}

/// Messages of the open chat and the commands on them (port of the message half of SyncEngine.cs): local-first reads, history paging,
/// the open-chat poll, optimistic send / edit / delete / reactions, monotonic mark-read and the chat summary that follows the newest message.
public actor MessageEngine {
    public static let minimumWait: TimeInterval = 0.2

    private let source: MessageSource
    private let cache: MessageCache
    private let chats: ChatStore
    private let me: SyncIdentity
    private let options: MessageSyncOptions
    private let clock: TFClock
    private let sleep: GraphClient.Sleep
    private let random: @Sendable () -> Double
    private let makeClientId: @Sendable () -> String
    private let authenticationHandler: (@Sendable (String?) -> Void)?

    private var subscribers: [UUID: AsyncStream<MessagesUpdate>.Continuation] = [:]
    private var activeChatId: String?
    private var foreground = true
    private var loop: Task<Void, Never>?
    private var loopGeneration = 0
    private var consecutiveFailures = 0
    private var pendingSends: [String: Task<Void, Never>] = [:]
    private var reactionsInFlight = Set<String>()
    private var lastMarkedRead: [String: Date] = [:]
    private var syncBusy = false
    private var syncWaiters: [CheckedContinuation<Void, Never>] = []

    public init(
        source: MessageSource,
        cache: MessageCache,
        chats: ChatStore,
        me: SyncIdentity,
        options: MessageSyncOptions = MessageSyncOptions(),
        clock: TFClock = SystemClock(),
        sleep: @escaping GraphClient.Sleep = GraphClient.systemSleep,
        random: @escaping @Sendable () -> Double = { Double.random(in: 0..<1) },
        makeClientId: @escaping @Sendable () -> String = { UUID().uuidString.replacingOccurrences(of: "-", with: "").lowercased() },
        onAuthenticationRequired: (@Sendable (String?) -> Void)? = nil
    ) {
        self.source = source
        self.cache = cache
        self.chats = chats
        self.me = me
        self.options = options
        self.clock = clock
        self.sleep = sleep
        self.random = random
        self.makeClientId = makeClientId
        self.authenticationHandler = onAuthenticationRequired
    }

    // MARK: Observing

    /// Every change of every chat's messages. Buffered without limit (a change is small and the UI filters by chat).
    public func updates() -> AsyncStream<MessagesUpdate> {
        let id = UUID()
        let (stream, continuation) = AsyncStream<MessagesUpdate>.makeStream(of: MessagesUpdate.self, bufferingPolicy: .unbounded)
        subscribers[id] = continuation
        continuation.onTermination = { [weak self] _ in
            Task { await self?.removeSubscriber(id) }
        }
        return stream
    }

    private func removeSubscriber(_ id: UUID) {
        subscribers.removeValue(forKey: id)
    }

    private func emit(_ update: MessagesUpdate) {
        for continuation in subscribers.values {
            continuation.yield(update)
        }
    }

    // MARK: Reading

    /// Cached messages of a chat, oldest first (the newest `limit`, or the `limit` before `before`).
    public func loadCached(chatId: String, limit: Int, before: Date? = nil) -> [ChatMessage] {
        (try? cache.loadChatMessages(chatId: chatId, limit: limit, before: before)) ?? []
    }

    /// Sends that were still in flight when the app stopped can never finish: they become failed (retry / discard) at the next start.
    public func failInterruptedSends() {
        guard let unconfirmed = try? cache.loadUnconfirmedMessages() else { return }
        var failed: [ChatMessage] = []
        for message in unconfirmed where message.state == .pending && pendingSends[message.id] == nil {
            var copy = message
            copy.state = .failed
            copy.errorMessage = "The message was not sent."
            failed.append(copy)
        }
        if failed.isEmpty { return }
        try? cache.upsertChatMessages(failed)
        for chatId in Set(failed.map(\.chatId)) {
            emit(MessagesUpdate(chatId: chatId, upserted: failed.filter { $0.chatId == chatId }, removedIds: []))
        }
    }

    /// Loads older history: cache first, then Graph (`$filter=createdDateTime lt oldest`). Messages are returned oldest first.
    public func loadOlder(chatId: String, oldest: Date, pageSize: Int? = nil) async throws -> (messages: [ChatMessage], hasMore: Bool) {
        let size = pageSize ?? options.pageSize
        let cached = (try? cache.loadChatMessages(chatId: chatId, limit: size, before: oldest)) ?? []
        if cached.count >= size {
            return (cached, true)
        }

        let state = (try? cache.syncState(chatId: chatId)) ?? ChatSyncState()
        if !state.hasMoreHistory && !cached.isEmpty {
            return (cached, false)
        }

        let before = cached.first?.createdAt ?? oldest
        let page = try await source.messages(chatId: chatId, before: before, top: size)
        let fetched = page.items.map { GraphMapper.toMessage($0, chatId: chatId) }
        try? cache.upsertChatMessages(fetched)
        let hasMore = page.nextLink != nil || fetched.count >= size
        var next = state
        next.hasMoreHistory = hasMore
        if let minimum = fetched.map(\.createdAt).min() {
            next.oldestLoaded = minimum
        }
        try? cache.setSyncState(next, chatId: chatId)

        var merged: [String: ChatMessage] = [:]
        for message in cached + fetched {
            if let existing = merged[message.id], existing.lastModifiedAt >= message.lastModifiedAt { continue }
            merged[message.id] = message
        }
        return (merged.values.sorted { $0.createdAt != $1.createdAt ? $0.createdAt < $1.createdAt : $0.id < $1.id }, hasMore)
    }

    // MARK: Polling

    /// Makes `chatId` the chat that is polled (nil stops polling). A chat is polled every 5 s in the foreground, every 30 s otherwise.
    public func setActiveChat(_ chatId: String?) {
        loop?.cancel()
        loop = nil
        loopGeneration += 1
        activeChatId = chatId
        consecutiveFailures = 0
        guard let chatId else { return }
        let generation = loopGeneration
        loop = Task { [weak self] in
            await self?.runLoop(chatId: chatId, generation: generation)
        }
    }

    public func setForeground(_ value: Bool) {
        guard foreground != value else { return }
        foreground = value
        if let activeChatId, loop != nil {
            setActiveChat(activeChatId)
        }
    }

    /// Stops polling (the account session went to the background for good).
    public func stop() {
        setActiveChat(nil)
    }

    public var currentChatId: String? { activeChatId }

    private func runLoop(chatId: String, generation: Int) async {
        while !Task.isCancelled && generation == loopGeneration {
            let wait: TimeInterval
            do {
                try await syncOnce(chatId: chatId)
                consecutiveFailures = 0
                wait = foreground ? options.activeChatIntervalForeground : options.activeChatIntervalBackground
            } catch is CancellationError {
                return
            } catch let error as AuthenticationRequiredError {
                authenticationHandler?(error.claims)
                return
            } catch let error as GraphServiceError {
                if error.isTransient {
                    consecutiveFailures += 1
                    wait = error.retryAfter ?? options.backoff.computeBackoff(attempt: consecutiveFailures, randomUnit: random())
                } else if error.isNotFound {
                    wait = options.notFoundInterval
                } else {
                    wait = options.errorInterval
                }
            } catch let error as URLError {
                if error.code == .cancelled || Task.isCancelled { return }
                consecutiveFailures += 1
                wait = options.backoff.computeBackoff(attempt: consecutiveFailures, randomUnit: random())
            } catch {
                wait = options.errorInterval
            }

            if Task.isCancelled || generation != loopGeneration { return }
            do {
                try await sleep(max(wait, Self.minimumWait))
            } catch {
                return
            }
        }
    }

    private func acquireSync() async {
        if !syncBusy {
            syncBusy = true
            return
        }
        await withCheckedContinuation { (continuation: CheckedContinuation<Void, Never>) in
            syncWaiters.append(continuation)
        }
    }

    private func releaseSync() {
        if syncWaiters.isEmpty {
            syncBusy = false
        } else {
            syncWaiters.removeFirst().resume()
        }
    }

    /// One poll of a chat: the newest page on the first run, then only what changed since the cursor. Messages equal to the cache
    /// are dropped (no event, no write, no prune when nothing changed). Throws what Graph throws.
    public func syncOnce(chatId: String) async throws {
        await acquireSync()
        defer { releaseSync() }

        let state = (try? cache.syncState(chatId: chatId)) ?? ChatSyncState()
        var fetched: [ChatMessage] = []
        var hasMore: Bool?
        if let cursor = state.cursor {
            var page = try await source.messages(chatId: chatId, modifiedSince: cursor.addingTimeInterval(-options.cursorOverlap), top: options.pageSize)
            fetched.append(contentsOf: page.items.map { GraphMapper.toMessage($0, chatId: chatId) })
            var pages = 1
            while pages < options.maxChangePages, let next = page.nextLink {
                page = try await source.messagesPage(nextLink: next)
                fetched.append(contentsOf: page.items.map { GraphMapper.toMessage($0, chatId: chatId) })
                pages += 1
            }
        } else {
            let page = try await source.latestMessages(chatId: chatId, top: options.pageSize)
            fetched.append(contentsOf: page.items.map { GraphMapper.toMessage($0, chatId: chatId) })
            hasMore = page.nextLink != nil
        }

        // The cursor overlap returns the newest message(s) again on every poll: keep only what differs from the cache.
        let changed = dropUnchanged(chatId: chatId, fetched: fetched)
        let removed = reconcileLocal(chatId: chatId, serverMessages: changed)
        if !changed.isEmpty {
            try? cache.upsertChatMessages(changed)
        }

        var cursor = fetched.map(\.lastModifiedAt).max() ?? state.cursor
        if let known = state.cursor, let value = cursor, value < known {
            cursor = known
        }

        var oldest = state.oldestLoaded
        if let minimum = fetched.map(\.createdAt).min() {
            oldest = oldest.map { min($0, minimum) } ?? minimum
        }

        // Make sure a chat row exists so the sync state can be stored.
        if state.cursor == nil, let chat = await chats.chat(id: chatId) {
            try? cache.upsertChats([chat])
        }

        let next = ChatSyncState(cursor: cursor ?? clock.now, hasMoreHistory: hasMore ?? state.hasMoreHistory, oldestLoaded: oldest)
        if next != state {
            try? cache.setSyncState(next, chatId: chatId)
        }

        if !changed.isEmpty || !removed.isEmpty {
            emit(MessagesUpdate(chatId: chatId, upserted: changed, removedIds: removed))
            _ = try? cache.pruneMessages(chatId: chatId, keep: options.maxCachedMessagesPerChat)
            await updateSummary(chatId: chatId, from: changed)
        }
    }

    private func dropUnchanged(chatId: String, fetched: [ChatMessage]) -> [ChatMessage] {
        if fetched.isEmpty { return fetched }
        let cached = (try? cache.chatMessages(chatId: chatId, ids: fetched.map(\.id))) ?? [:]
        return fetched.filter { message in
            guard let old = cached[message.id] else { return true }
            return !old.contentEquals(message) && (message.lastModifiedAt >= old.lastModifiedAt || message.state != old.state)
        }
    }

    /// Resolves failed local messages whose send actually succeeded (the response was lost): a server message from me with the same
    /// plain text within two minutes replaces the local copy.
    private func reconcileLocal(chatId: String, serverMessages: [ChatMessage]) -> [String] {
        let mine = serverMessages.filter { $0.isFrom(me.userId) }
        if mine.isEmpty { return [] }
        guard let unconfirmed = try? cache.loadUnconfirmedMessages() else { return [] }

        var removed: [String] = []
        for local in unconfirmed where local.chatId == chatId && local.state == .failed {
            let text = MessageSanitizer.toPlainText(local.bodyContent, contentType: local.bodyContentType)
            let match = mine.first { server in
                abs(server.createdAt.timeIntervalSince(local.createdAt)) < 120
                    && MessageSanitizer.toPlainText(server.bodyContent, contentType: server.bodyContentType) == text
            }
            if match != nil {
                try? cache.deleteChatMessage(chatId: chatId, id: local.id)
                removed.append(local.id)
            }
        }
        return removed
    }

    /// The chat list only learns about a new message at its next poll. When the open chat's own sync sees a message newer than the
    /// summary, the summary (preview, sender, time) is updated at once, so Home and its unread dot do not lag.
    private func updateSummary(chatId: String, from messages: [ChatMessage]) async {
        let newest = messages
            .filter { !$0.isLocal && $0.kind == .message && $0.state == .sent }
            .max { $0.createdAt < $1.createdAt }
        guard let newest, let chat = await chats.chat(id: chatId),
              newest.createdAt > (chat.lastMessageAt ?? .distantPast) else { return }

        var updated = Self.withNewestMessage(chat, newest)
        if newest.isFrom(me.userId) {
            updated.lastReadAt = GraphMapper.maxDate(chat.lastReadAt, newest.createdAt)
        }
        await chats.store(chat: updated)
    }

    /// The summary with its "last message" fields taken from a message the chat list has not reported yet.
    static func withNewestMessage(_ chat: Chat, _ message: ChatMessage) -> Chat {
        var updated = chat
        updated.lastMessageId = message.id
        updated.lastMessageAt = message.createdAt
        updated.lastMessageFromId = message.fromUserId
        updated.lastMessageFromName = message.fromDisplayName
        updated.lastMessagePreview = message.isDeleted
            ? "This message has been deleted."
            : MessageSanitizer.toPreviewText(message.bodyContent, contentType: message.bodyContentType)
        return updated
    }

    // MARK: Commands

    /// Optimistic send. The local message is stored and announced at once and replaced by the server's copy on success;
    /// a failure turns it into a failed message that can be retried or discarded.
    @discardableResult
    public func send(chatId: String, text: String, mentions: [ComposerMention] = [], reply: ReplyQuote? = nil) -> ChatMessage {
        let outgoing = OutgoingMessageBuilder.build(text, mentions: mentions, reply: reply)
        let clientId = makeClientId()
        let now = ChatMessage.round(clock.now)
        let local = ChatMessage(
            id: ChatMessage.localId(clientId),
            chatId: chatId,
            clientId: clientId,
            state: .pending,
            fromUserId: me.userId,
            fromDisplayName: me.displayName,
            createdAt: now,
            lastModifiedAt: now,
            bodyContentType: "html",
            bodyContent: outgoing.html,
            mentions: outgoing.mentions.map { MessageMention(id: $0.id, text: $0.mentionText, userId: $0.userId) })

        try? cache.upsertChatMessages([local])
        emit(MessagesUpdate(chatId: chatId, upserted: [local], removedIds: []))
        startSend(local, outgoing)
        return local
    }

    private func startSend(_ local: ChatMessage, _ outgoing: OutgoingMessage) {
        pendingSends[local.id] = Task { [weak self] in
            await self?.sendCore(local, outgoing)
        }
    }

    /// Waits until every send in flight has finished (tests, and "wait before sign-out").
    public func waitForSends() async {
        while let task = pendingSends.values.first {
            await task.value
        }
    }

    public func retrySend(_ failed: ChatMessage) {
        guard failed.isLocal else { return }
        var pending = failed
        pending.state = .pending
        pending.errorMessage = nil
        try? cache.upsertChatMessages([pending])
        emit(MessagesUpdate(chatId: failed.chatId, upserted: [pending], removedIds: []))
        let mentions = failed.mentions.map { OutgoingMention(id: $0.id, mentionText: $0.text, userId: $0.userId ?? "", displayName: $0.text) }
        startSend(pending, OutgoingMessage(html: failed.bodyContent, mentions: mentions))
    }

    public func discardLocal(_ local: ChatMessage) {
        guard local.isLocal else { return }
        pendingSends[local.id]?.cancel()
        pendingSends.removeValue(forKey: local.id)
        try? cache.deleteChatMessage(chatId: local.chatId, id: local.id)
        emit(MessagesUpdate(chatId: local.chatId, upserted: [], removedIds: [local.id]))
    }

    private func sendCore(_ local: ChatMessage, _ outgoing: OutgoingMessage) async {
        defer { pendingSends.removeValue(forKey: local.id) }
        do {
            let sent = try await source.sendMessage(chatId: local.chatId, message: outgoing)
            var server = GraphMapper.toMessage(sent, chatId: local.chatId)
            server.clientId = local.clientId
            try? cache.deleteChatMessage(chatId: local.chatId, id: local.id)
            try? cache.upsertChatMessages([server])
            emit(MessagesUpdate(chatId: local.chatId, upserted: [server], removedIds: [local.id]))

            if var chat = await chats.chat(id: local.chatId) {
                chat.lastMessageId = server.id
                chat.lastMessageAt = server.createdAt
                chat.lastMessageFromId = me.userId
                chat.lastMessageFromName = me.displayName
                chat.lastMessagePreview = MessageSanitizer.toPreviewText(server.bodyContent, contentType: server.bodyContentType)
                chat.lastReadAt = GraphMapper.maxDate(chat.lastReadAt, server.createdAt)
                await chats.store(chat: chat)
            }
        } catch is CancellationError {
            // The message was discarded or the engine stopped: it stays as it is (pending ones fail at the next start).
        } catch {
            var failed = local
            failed.state = .failed
            failed.errorMessage = Self.describeSendFailure(error)
            try? cache.upsertChatMessages([failed])
            emit(MessagesUpdate(chatId: local.chatId, upserted: [failed], removedIds: []))
            if let auth = error as? AuthenticationRequiredError {
                authenticationHandler?(auth.claims)
            }
        }
    }

    static func describeSendFailure(_ error: Error) -> String {
        if error is AuthenticationRequiredError {
            return "Sign-in required. Sign in again, then retry."
        }
        if let graph = error as? GraphServiceError {
            return graph.isForbidden ? "You don't have permission to send to this chat." : graph.message
        }
        if let url = error as? URLError {
            return url.code == .timedOut
                ? "The request timed out. It may or may not have been delivered."
                : "Network unavailable. The message was not sent."
        }
        return "The message could not be sent."
    }

    /// Edits one of my messages. The server call comes first; the cache and the UI follow once it succeeded.
    public func edit(_ message: ChatMessage, newText: String, mentions: [ComposerMention] = []) async throws {
        let outgoing = OutgoingMessageBuilder.build(newText, mentions: mentions)
        try await source.updateMessage(chatId: message.chatId, messageId: message.id, message: outgoing)
        let now = ChatMessage.round(clock.now)
        var updated = message
        updated.bodyContent = outgoing.html
        updated.bodyContentType = "html"
        updated.lastEditedAt = now
        updated.lastModifiedAt = now
        updated.mentions = outgoing.mentions.map { MessageMention(id: $0.id, text: $0.mentionText, userId: $0.userId) }
        try? cache.upsertChatMessages([updated])
        emit(MessagesUpdate(chatId: message.chatId, upserted: [updated], removedIds: []))
    }

    /// Soft-deletes one of my messages (the bubble stays as "This message has been deleted.").
    public func delete(_ message: ChatMessage) async throws {
        try await source.softDeleteMessage(userId: me.userId, chatId: message.chatId, messageId: message.id)
        let now = ChatMessage.round(clock.now)
        var updated = message
        updated.deletedAt = now
        updated.lastModifiedAt = now
        updated.bodyContent = ""
        updated.reactions = []
        try? cache.upsertChatMessages([updated])
        emit(MessagesUpdate(chatId: message.chatId, upserted: [updated], removedIds: []))
    }

    /// Toggles the user's reaction. The change is stored and shown first and sent afterwards; a failed request restores the previous
    /// reactions and rethrows. A second toggle of the same reaction while the first is in flight is ignored.
    public func toggleReaction(_ message: ChatMessage, reaction: String) async throws {
        let key = message.id + "|" + ReactionKeys.normalize(reaction)
        guard reactionsInFlight.insert(key).inserted else { return }
        defer { reactionsInFlight.remove(key) }

        let toggled = ReactionKeys.toggle(message.reactions, reaction: reaction, myUserId: me.userId, myName: me.displayName, now: clock.now)
        let removedByMe = message.reactions.filter {
            !ReactionKeys.isCustom($0) && ReactionKeys.same($0.reactionType, reaction) && ReactionKeys.isSameUser($0.userId, me.userId)
        }
        var shown = message
        shown.reactions = toggled.reactions
        try? cache.upsertChatMessages([shown])
        emit(MessagesUpdate(chatId: message.chatId, upserted: [shown], removedIds: []))

        do {
            if toggled.nowMine {
                try await source.setReaction(chatId: message.chatId, messageId: message.id, reactionType: reaction)
            } else {
                try await source.unsetReaction(chatId: message.chatId, messageId: message.id, reactionType: reaction)
            }
        } catch {
            // Roll back only this reaction on the current copy: other changes made meanwhile stay.
            var current = (try? cache.chatMessages(chatId: message.chatId, ids: [message.id]))?[message.id] ?? shown
            if toggled.nowMine {
                current.reactions.removeAll {
                    !ReactionKeys.isCustom($0) && ReactionKeys.same($0.reactionType, reaction) && ReactionKeys.isSameUser($0.userId, me.userId)
                }
            } else {
                current.reactions.append(contentsOf: removedByMe)
            }
            try? cache.upsertChatMessages([current])
            emit(MessagesUpdate(chatId: message.chatId, upserted: [current], removedIds: []))
            throw error
        }
    }

    /// Marks the chat read up to its newest message. Monotonic: a chat is never marked again for a message already marked, and the read
    /// marker never moves backwards. The newest message is the later of the summary's and the newest one in the cache (the chat
    /// list lags behind the open chat's own sync).
    public func markRead(chatId: String) async throws {
        guard var chat = await chats.chat(id: chatId) else { return }
        let newest = loadCached(chatId: chatId, limit: 8).last { !$0.isLocal && $0.kind == .message }
        if let newest, newest.createdAt > (chat.lastMessageAt ?? .distantPast) {
            chat = Self.withNewestMessage(chat, newest)
        }

        guard chat.isUnread(myUserId: me.userId), let lastAt = chat.lastMessageAt else { return }
        if let marked = lastMarkedRead[chatId], lastAt <= marked { return }

        try await source.markChatRead(chatId: chatId, userId: me.userId, tenantId: me.tenantId)
        lastMarkedRead[chatId] = lastAt
        let latest = await chats.chat(id: chatId) ?? chat
        var stored = chat
        stored.lastReadAt = GraphMapper.maxDate(GraphMapper.maxDate(chat.lastReadAt, latest.lastReadAt), lastAt)
        await chats.store(chat: stored)
    }

    /// Creates a chat (a 1:1 chat with an existing conversation returns that conversation) and stores it in the chat list.
    public func createChat(userIds: [String], topic: String?) async throws -> Chat {
        let created = try await source.createChat(myUserId: me.userId, otherUserIds: userIds, topic: topic)
        let full: GraphChat
        if let members = created.members, !members.isEmpty {
            full = created
        } else {
            full = try await source.chat(id: created.id)
        }
        var chat = GraphMapper.toChat(full, existing: await chats.chat(id: full.id))
        if chat.lastMessageAt == nil {
            chat.lastMessageAt = clock.now
        }
        await chats.store(chat: chat)
        return chat
    }
}
