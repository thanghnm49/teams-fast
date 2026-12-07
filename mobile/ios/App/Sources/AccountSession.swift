import Foundation
import SwiftUI
import TFCore
import TFGraph
import TFStorage
import TFSync

/// Everything that belongs to the signed-in account: Graph client, encrypted cache, chat-list sync, and what the UI shows.
@MainActor
final class AccountSession: ObservableObject {
    let account: Account
    let isSynthetic: Bool
    /// Message ids use the Entra object id; it decides what counts as "my" message for the unread dot.
    let myUserId: String

    @Published private(set) var chats: [Chat] = []
    @Published private(set) var connection: ConnectionState = .connecting
    @Published private(set) var profile: Person?
    @Published private(set) var hasLoadedOnce = false

    /// Called when Graph needs the user to sign in again (claims challenge or expired session).
    var onAuthenticationRequired: ((String?) -> Void)?

    /// Presence by lower-cased user id (people of the one-to-one chats in the list).
    @Published private(set) var presence: [String: PresenceInfo] = [:]

    /// Names of everybody seen so far (chat members, senders, people who reacted).
    let people = PeopleDirectory()
    let messageEngine: MessageEngine
    let nameResolver: UserNameResolver
    let images: ImageStore
    let client: GraphClient

    private let engine: SyncEngine
    private let presenceTracker: PresenceTracker
    private let authRelay: AuthRelay
    private var observer: Task<Void, Never>?
    private var presenceObserver: Task<Void, Never>?
    private var isActive = false
    private var pending: Task<Void, Never>?
    private var watchedKey = ""
    private var openChatId: String?

    init(
        account: Account, client: GraphClient, cache: CacheDatabase, isSynthetic: Bool = false,
        messageOptions: MessageSyncOptions = MessageSyncOptions(), presenceInterval: TimeInterval = 60,
        imageDirectory: URL? = nil, imageProtector: CacheProtector? = nil
    ) {
        self.account = account
        self.client = client
        self.isSynthetic = isSynthetic
        self.myUserId = account.userId
        let syncEngine = SyncEngine(source: client, cache: cache, myUserId: account.userId)
        self.engine = syncEngine
        let relay = AuthRelay()
        self.authRelay = relay
        self.messageEngine = MessageEngine(
            source: client, cache: cache, chats: syncEngine,
            me: SyncIdentity(userId: account.userId, displayName: account.displayName, tenantId: account.tenantId),
            options: messageOptions,
            onAuthenticationRequired: { claims in relay.fire(claims) })
        self.nameResolver = UserNameResolver(source: client)
        self.presenceTracker = PresenceTracker(source: client, interval: presenceInterval)
        self.images = ImageStore(
            loader: { url, maxBytes in try await client.getContent(url: url, maxBytes: maxBytes).data },
            directory: imageDirectory, protector: imageProtector)
        relay.handler = { [weak self] claims in self?.onAuthenticationRequired?(claims) }
    }

    /// Starts observing and polling (scene became active). Emits the cache first.
    func activate() {
        guard !isActive else { return }
        isActive = true
        let engine = self.engine
        observer?.cancel()
        observer = Task { [weak self] in
            let stream = await engine.updates()
            for await update in stream {
                guard let self else { return }
                self.apply(update)
            }
        }
        let messages = self.messageEngine
        let presenceEngine = self.presenceTracker
        let openChat = self.openChatId
        enqueue {
            await messages.failInterruptedSends()
            await messages.setForeground(true)
            await engine.start()
            await presenceEngine.setForeground(true)
            await presenceEngine.start()
            if let openChat { await messages.setActiveChat(openChat) }
        }
        presenceObserver?.cancel()
        presenceObserver = Task { [weak self] in
            let stream = await presenceEngine.updates()
            for await batch in stream {
                guard let self else { return }
                for item in batch { self.presence[item.userId.lowercased()] = item }
            }
        }
        Task { [weak self] in
            await self?.loadProfile()
        }
    }

    /// Stops polling (scene left the foreground). The last chat list stays on screen.
    func deactivate() {
        guard isActive else { return }
        isActive = false
        observer?.cancel()
        observer = nil
        presenceObserver?.cancel()
        presenceObserver = nil
        let engine = self.engine
        let messages = self.messageEngine
        let presenceEngine = self.presenceTracker
        enqueue {
            await engine.stop()
            await messages.stop()
            await presenceEngine.stop()
        }
    }

    func refresh() {
        let engine = self.engine
        enqueue { await engine.refreshNow() }
    }

    func resumeAfterAuthentication() {
        let engine = self.engine
        enqueue { await engine.resumeAfterAuthentication() }
    }

    /// Engine commands run strictly in the order they were issued, so a quick background/foreground flip cannot leave it stopped.
    private func enqueue(_ work: @escaping @Sendable () async -> Void) {
        let previous = pending
        pending = Task {
            await previous?.value
            await work()
        }
    }

    // MARK: Conversations

    func chat(id: String) -> Chat? {
        chats.first { $0.id == id }
    }

    /// The chat being read gets the fast poll; nil stops it.
    func setOpenChat(_ chatId: String?) {
        openChatId = chatId
        let messages = self.messageEngine
        enqueue { await messages.setActiveChat(chatId) }
    }

    /// Closes the chat only if it is still the open one (a newer chat may already have taken over).
    func closeChat(_ chatId: String) {
        guard openChatId == chatId else { return }
        setOpenChat(nil)
    }

    func presence(forChat chat: Chat) -> PresenceInfo? {
        guard chat.kind == .oneOnOne, let other = otherMember(of: chat), let id = other.userId else { return nil }
        return presence[id.lowercased()]
    }

    func otherMember(of chat: Chat) -> ChatMember? {
        chat.members.first { ($0.userId ?? "").lowercased() != myUserId.lowercased() }
    }

    func searchPeople(_ query: String) async throws -> [Person] {
        let users = try await client.searchUsers(query: query)
        return users
            .filter { $0.id.lowercased() != myUserId.lowercased() }
            .map { GraphMapper.toPerson($0) }
    }

    /// Creates (or finds, for one person) a chat and returns it; it is also added to the chat list.
    func createChat(with people: [Person], topic: String?) async throws -> Chat {
        for person in people { _ = self.people.add(person.id, person.displayName) }
        return try await messageEngine.createChat(userIds: people.map(\.id), topic: topic)
    }

    func title(for chat: Chat) -> String {
        chat.displayTitle(myUserId: myUserId)
    }

    func isUnread(_ chat: Chat) -> Bool {
        chat.isUnread(myUserId: myUserId)
    }

    // MARK: Private

    private func apply(_ update: ChatListUpdate) {
        chats = update.chats
        for chat in update.chats { _ = people.addRange(chat.members) }
        updateWatchedPresence(update.chats)
        if connection != update.connection {
            connection = update.connection
            if case .authenticationRequired(let claims) = update.connection {
                onAuthenticationRequired?(claims)
            }
        }
        if update.connection == .online || !update.chats.isEmpty {
            hasLoadedOnce = true
        }
    }

    /// Presence is read for the people of the one-to-one chats in the list (at most 200).
    private func updateWatchedPresence(_ list: [Chat]) {
        var ids: [String] = []
        for chat in list where chat.kind == .oneOnOne {
            if let id = otherMember(of: chat)?.userId, !id.isEmpty { ids.append(id) }
            if ids.count >= 200 { break }
        }
        let key = ids.map { $0.lowercased() }.sorted().joined(separator: ",")
        guard key != watchedKey else { return }
        watchedKey = key
        let tracker = presenceTracker
        Task { await tracker.setWatched(ids) }
    }

    private func loadProfile() async {
        do {
            let user = try await client.getMe()
            profile = GraphMapper.toPerson(user)
        } catch {
            // The account name from the sign-in is shown instead; the sync engine reports connectivity and auth problems.
        }
    }
}

/// Carries "sign in again" from the engines (any thread) to the main-actor session.
final class AuthRelay: @unchecked Sendable {
    @MainActor var handler: ((String?) -> Void)?

    func fire(_ claims: String?) {
        Task { @MainActor [self] in
            handler?(claims)
        }
    }
}
