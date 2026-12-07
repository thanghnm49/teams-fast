import Foundation
import TFCore
import TFGraph

/// How the engine currently reaches Graph.
public enum ConnectionState: Equatable, Sendable {
    case connecting
    case online
    case offline
    case throttled
    /// The user must sign in again; the claims challenge (if any) goes to the interactive request.
    case authenticationRequired(claims: String?)
}

/// What the UI observes: the visible chats (hidden ones excluded), newest message first, plus the connection state.
public struct ChatListUpdate: Equatable, Sendable {
    public var chats: [Chat]
    public var connection: ConnectionState

    public init(chats: [Chat], connection: ConnectionState) {
        self.chats = chats
        self.connection = connection
    }
}

public struct SyncOptions: Sendable, Equatable {
    public var chatListIntervalForeground: TimeInterval
    public var chatListIntervalBackground: TimeInterval
    /// Pages fetched on the first sync of an account without cache (50 chats each); later syncs read the first page only.
    public var initialChatPages: Int
    public var pageSize: Int
    /// Wait after a non-transient Graph error (403/404/400) before the next chat-list poll.
    public var errorInterval: TimeInterval
    public var backoff: RetryPolicy

    public init(
        chatListIntervalForeground: TimeInterval = 15,
        chatListIntervalBackground: TimeInterval = 60,
        initialChatPages: Int = 6,
        pageSize: Int = GraphClient.maxPageSize,
        errorInterval: TimeInterval = 30,
        backoff: RetryPolicy = RetryPolicy()
    ) {
        self.chatListIntervalForeground = chatListIntervalForeground
        self.chatListIntervalBackground = chatListIntervalBackground
        self.initialChatPages = initialChatPages
        self.pageSize = pageSize
        self.errorInterval = errorInterval
        self.backoff = backoff
    }
}

/// Chat-list part of the sync engine (port of SyncEngine.cs), local first: emit the cache, fetch, merge, persist, emit.
///
/// Without a push channel the engine polls with an adaptive interval: 15 s in the foreground, 60 s otherwise, exponential backoff
/// with Retry-After after connectivity failures, and a pause while authentication is required. The app starts it when the scene
/// becomes active and stops it when it leaves the foreground; `setForeground(false)` keeps a slower poll for callers that want one.
public actor SyncEngine: ChatStore {
    public static let minimumWait: TimeInterval = 0.2

    private let source: ChatListSource
    private let cache: ChatCache
    private let myUserId: String
    private let options: SyncOptions
    private let sleep: GraphClient.Sleep
    private let random: @Sendable () -> Double

    private var chats: [String: Chat] = [:]
    private var connection: ConnectionState = .connecting
    private var initialListDone = false
    private var cacheLoaded = false
    private var consecutiveFailures = 0
    private var foreground = true
    private var loop: Task<Void, Never>?
    private var loopGeneration = 0
    private var subscribers: [UUID: AsyncStream<ChatListUpdate>.Continuation] = [:]

    public init(
        source: ChatListSource,
        cache: ChatCache,
        myUserId: String,
        options: SyncOptions = SyncOptions(),
        sleep: @escaping GraphClient.Sleep = GraphClient.systemSleep,
        random: @escaping @Sendable () -> Double = { Double.random(in: 0..<1) }
    ) {
        self.source = source
        self.cache = cache
        self.myUserId = myUserId
        self.options = options
        self.sleep = sleep
        self.random = random
    }

    // MARK: Observing

    /// A stream of chat-list updates. The current state is delivered first. Every call returns an independent stream.
    /// By default a slow consumer only sees the newest state (every update is a full snapshot).
    public func updates(
        buffering: AsyncStream<ChatListUpdate>.Continuation.BufferingPolicy = .bufferingNewest(1)
    ) -> AsyncStream<ChatListUpdate> {
        let id = UUID()
        let (stream, continuation) = AsyncStream<ChatListUpdate>.makeStream(of: ChatListUpdate.self, bufferingPolicy: buffering)
        subscribers[id] = continuation
        continuation.onTermination = { [weak self] _ in
            Task { await self?.removeSubscriber(id) }
        }
        continuation.yield(snapshot())
        return stream
    }

    public func currentChats() -> [Chat] {
        sortedVisibleChats()
    }

    public var connectionState: ConnectionState { connection }

    private func removeSubscriber(_ id: UUID) {
        subscribers.removeValue(forKey: id)
    }

    // MARK: Lifecycle

    /// Loads the cache (emitted immediately) and starts polling. Calling it again restarts the loop.
    public func start() {
        if !cacheLoaded { loadCache() }
        startLoop()
    }

    /// Stops polling. The cache and the last emitted state stay.
    public func stop() {
        loop?.cancel()
        loop = nil
        loopGeneration += 1
    }

    /// Foreground polls every 15 s, otherwise every 60 s.
    public func setForeground(_ value: Bool) {
        guard foreground != value else { return }
        foreground = value
        if loop != nil {
            startLoop()
        }
    }

    /// Call after the user re-authenticated: leaves the `authenticationRequired` state and syncs at once.
    public func resumeAfterAuthentication() {
        consecutiveFailures = 0
        setConnection(.connecting)
        startLoop()
    }

    /// Polls immediately (pull to refresh) and restarts the interval from now. Errors are reported through the connection state.
    public func refreshNow() {
        startLoop()
    }

    /// Syncs once, for callers that drive the engine themselves. Throws what Graph throws.
    public func syncOnce() async throws {
        if !cacheLoaded { loadCache() }
        try await syncChatList()
        consecutiveFailures = 0
        setConnection(.online)
    }

    public func interval(foreground: Bool) -> TimeInterval {
        foreground ? options.chatListIntervalForeground : options.chatListIntervalBackground
    }

    // MARK: Chat summaries for the message engine

    /// The known chat (hidden ones included), or nil.
    public func chat(id: String) -> Chat? {
        chats[id]
    }

    /// Replaces a chat summary (a message was sent, seen or read), persists it and emits the new list.
    public func store(chat: Chat) {
        chats[chat.id] = chat
        do {
            try cache.upsertChats([chat])
        } catch {
            // A failing cache must not stop the list from updating; the next sync writes again.
        }
        emit()
    }

    // MARK: Cache

    private func loadCache() {
        let cached = (try? cache.loadChats()) ?? []
        for chat in cached {
            chats[chat.id] = chat
        }
        initialListDone = initialListDone || !cached.isEmpty
        cacheLoaded = true
        emit()
    }

    // MARK: Loop

    private func startLoop() {
        loop?.cancel()
        loopGeneration += 1
        let generation = loopGeneration
        loop = Task { [weak self] in
            await self?.runLoop(generation: generation)
        }
    }

    private func runLoop(generation: Int) async {
        while !Task.isCancelled && generation == loopGeneration {
            let wait: TimeInterval
            do {
                try await syncChatList()
                consecutiveFailures = 0
                setConnection(.online)
                wait = interval(foreground: foreground)
            } catch is CancellationError {
                return
            } catch let error as AuthenticationRequiredError {
                setConnection(.authenticationRequired(claims: error.claims))
                // Paused: resumeAfterAuthentication() starts a new loop.
                return
            } catch let error as GraphServiceError {
                if error.isTransient {
                    consecutiveFailures += 1
                    wait = error.retryAfter
                        ?? options.backoff.computeBackoff(attempt: consecutiveFailures, randomUnit: random())
                    setConnection(error.isThrottled ? .throttled : .offline)
                } else {
                    // Non-transient (403/404/400): do not hammer the endpoint; continue with a slower cadence.
                    wait = options.errorInterval
                }
            } catch let error as URLError {
                if error.code == .cancelled || Task.isCancelled { return }
                consecutiveFailures += 1
                wait = options.backoff.computeBackoff(attempt: consecutiveFailures, randomUnit: random())
                setConnection(.offline)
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

    // MARK: Sync

    /// Fetches the chat list (first sync: up to `initialChatPages` pages, later: one), merges it into the known chats without moving
    /// timestamps backwards, persists the changes, and emits.
    func syncChatList() async throws {
        let maxPages = initialListDone ? 1 : max(1, options.initialChatPages)
        var next: String?
        var fetched: [GraphChat] = []
        for _ in 0..<maxPages {
            let page = try await source.listChats(nextLink: next, top: options.pageSize)
            fetched.append(contentsOf: page.items)
            next = page.nextLink
            if next == nil { break }
        }

        var changed: [Chat] = []
        for graphChat in fetched {
            let existing = chats[graphChat.id]
            let mapped = GraphMapper.toChat(graphChat, existing: existing)
            if let existing, !Self.hasMeaningfulChange(existing, mapped) {
                continue
            }
            changed.append(mapped)
            chats[graphChat.id] = mapped
        }
        initialListDone = true

        if !changed.isEmpty {
            do {
                try cache.upsertChats(changed)
            } catch {
                // A failing cache must not stop the list from updating; the next sync writes again.
            }
            emit()
        }
    }

    static func hasMeaningfulChange(_ a: Chat, _ b: Chat) -> Bool {
        a.lastMessageId != b.lastMessageId
            || a.lastMessageAt != b.lastMessageAt
            || a.lastReadAt != b.lastReadAt
            || a.lastMessagePreview != b.lastMessagePreview
            || a.topic != b.topic
            || a.isHidden != b.isHidden
            || a.meetingJoinUrl != b.meetingJoinUrl
            || a.members.map { ($0.userId ?? "") + "|" + $0.displayName } != b.members.map { ($0.userId ?? "") + "|" + $0.displayName }
    }

    // MARK: Emitting

    private func sortedVisibleChats() -> [Chat] {
        chats.values
            .filter { !$0.isHidden }
            .sorted { lhs, rhs in
                let l = lhs.lastMessageAt ?? Date.distantPast
                let r = rhs.lastMessageAt ?? Date.distantPast
                return l != r ? l > r : lhs.id < rhs.id
            }
    }

    private func snapshot() -> ChatListUpdate {
        ChatListUpdate(chats: sortedVisibleChats(), connection: connection)
    }

    private func setConnection(_ state: ConnectionState) {
        if connection != state {
            connection = state
            emit()
        }
    }

    private func emit() {
        let update = snapshot()
        for continuation in subscribers.values {
            continuation.yield(update)
        }
    }
}
