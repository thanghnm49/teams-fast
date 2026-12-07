import Foundation
import SwiftUI
import TFCore
import TFSync

#if canImport(UIKit)
import UIKit
#endif

struct IdentifiableURL: Identifiable, Equatable {
    let url: URL
    var id: String { url.absoluteString }
}

/// One open chat: its messages (cache first, then the live poll), paging, scroll pinning, read marking and the commands on messages.
@MainActor
final class ConversationViewModel: ObservableObject {
    /// A live list never grows past this many messages: when it does and the reader is at the bottom, the oldest are dropped.
    static let rowCap = 300
    static let trimTo = 200
    static let pageSize = 40
    static let initialLoad = 50
    static let reactionChoices = ["\u{1F44D}", "\u{2764}\u{FE0F}", "\u{1F606}", "\u{1F62E}", "\u{1F622}", "\u{1F621}"]

    let chatId: String
    let session: AccountSession
    let composer = ComposerState()

    @Published private(set) var rows: [ConversationRow] = []
    /// Incremented whenever `rows` changed, so the list view can tell cheaply.
    @Published private(set) var rowsVersion = 0
    @Published private(set) var isLoaded = false
    @Published private(set) var isLoadingOlder = false
    @Published private(set) var hasMoreHistory = true
    @Published private(set) var showJumpButton = false
    @Published private(set) var newMessageCount = 0
    @Published private(set) var replyTarget: ChatMessage?
    @Published private(set) var editTarget: ChatMessage?
    @Published var safariURL: IdentifiableURL?
    @Published var notice: String?
    @Published var deleteCandidate: ChatMessage?

    /// Set by the list view: scrolls it to its end.
    var scrollToEndHandler: ((Bool) -> Void)?

    private let initialChat: Chat
    private var messages: [String: ChatMessage] = [:]
    private var documents: [String: (stamp: Int, document: MessageDocument)] = [:]
    private var tracker = BottomPinTracker()
    private var pendingScroll: Bool?
    private var pendingAnchorRows = 0
    private var stream: Task<Void, Never>?
    private var publishScheduled = false
    private var isVisible = false
    private var sceneActive = true
    private var readTask: Task<Void, Never>?
    private var readScheduledFor: Date?
    private var markedUpTo: Date?
    private var lastReadFailure: Date?
    private var lastOlderFailure: Date?

    init(chat: Chat, session: AccountSession) {
        self.chatId = chat.id
        self.initialChat = chat
        self.session = session
    }

    // MARK: Chat info

    var chat: Chat { session.chat(id: chatId) ?? initialChat }
    var title: String { session.title(for: chat) }
    var isGroup: Bool { chat.kind != .oneOnOne }
    var presence: PresenceInfo? { session.presence(forChat: chat) }
    var myUserId: String { session.myUserId }

    var isOnline: Bool { session.connection == .online }

    // MARK: Lifecycle

    func start() {
        isVisible = true
        guard stream == nil else {
            evaluateRead()
            return
        }
        let engine = session.messageEngine
        let id = chatId
        stream = Task { [weak self] in
            // Subscribe first, then read the cache, so no update falls between the two.
            let updates = await engine.updates()
            let cached = await engine.loadCached(chatId: id, limit: ConversationViewModel.initialLoad)
            guard let first = self else { return }
            first.initialLoad(cached)
            first.session.setOpenChat(id)
            for await update in updates {
                guard let current = self else { return }
                current.apply(update)
            }
        }
    }

    func stop() {
        isVisible = false
        stream?.cancel()
        stream = nil
        readTask?.cancel()
        readTask = nil
        readScheduledFor = nil
        session.closeChat(chatId)
    }

    func setSceneActive(_ active: Bool) {
        sceneActive = active
        evaluateRead()
    }

    private func initialLoad(_ cached: [ChatMessage]) {
        for message in cached {
            messages[message.rowId] = message
            learn(message)
        }
        markedUpTo = chat.lastReadAt
        refreshCandidates()
        hasMoreHistory = true
        rebuildRows()
        isLoaded = true
        if tracker.requestEnd(fromMe: false) == .scrollToEnd {
            pendingScroll = false
        }
        schedulePublish()
        resolveNames()
    }

    // MARK: Updates

    private func apply(_ update: MessagesUpdate) {
        guard update.chatId == chatId else { return }
        let hadMessages = !messages.isEmpty
        let newestBefore = messages.values.map(\.createdAt).max()

        for removed in update.removedIds {
            if let key = messages.first(where: { $0.value.id == removed })?.key {
                messages[key] = nil
            }
        }

        var appended: [ChatMessage] = []
        for message in update.upserted {
            if let stale = messages.first(where: { $0.value.id == message.id && $0.key != message.rowId })?.key {
                messages[stale] = nil
            }
            let isNew = messages[message.rowId] == nil
            messages[message.rowId] = message
            learn(message)
            if isNew, newestBefore == nil || message.createdAt > (newestBefore ?? .distantPast) {
                appended.append(message)
            }
        }

        if !appended.isEmpty {
            let mine = appended.contains { $0.isFrom(myUserId) }
            let others = appended.filter { !$0.isFrom(myUserId) && $0.kind == .message }.count
            if tracker.requestEnd(fromMe: mine) == .scrollToEnd {
                pendingScroll = hadMessages
            } else if others > 0 {
                newMessageCount += others
            }
        }

        trimIfNeeded()
        refreshCandidates()
        rebuildRows()
        schedulePublish()
        resolveNames()
    }

    private func learn(_ message: ChatMessage) {
        _ = session.people.add(message.fromUserId, message.fromDisplayName)
    }

    private func refreshCandidates() {
        let me = myUserId.lowercased()
        composer.candidates = chat.members.compactMap { member in
            guard let id = member.userId, !id.isEmpty, id.lowercased() != me else { return nil }
            return MentionCandidate(userId: id, displayName: member.displayName)
        }
    }

    private func trimIfNeeded() {
        guard messages.count > Self.rowCap, tracker.isPinned, !tracker.isAnchoring else { return }
        let keep = messages.values.sorted { $0.createdAt > $1.createdAt }.prefix(Self.trimTo)
        let kept = Set(keep.map(\.rowId))
        for key in messages.keys where !kept.contains(key) {
            messages[key] = nil
        }
        hasMoreHistory = true
    }

    private func resolveNames() {
        var ids = Set<String>()
        for message in messages.values {
            if (message.fromDisplayName ?? "").isEmpty, let id = message.fromUserId, session.people.name(for: id) == nil {
                ids.insert(id)
            }
            ids.formUnion(ReactionSummary.unresolvedUserIds(message.reactions, myUserId: myUserId, people: session.people))
        }
        guard !ids.isEmpty else { return }
        let list = Array(ids)
        let resolver = session.nameResolver
        let people = session.people
        Task { [weak self] in
            let learned = await resolver.resolve(list, into: people)
            if learned { self?.rebuildRows() }
        }
    }

    // MARK: Rows

    private func sortedMessages() -> [ChatMessage] {
        messages.values.sorted { $0.createdAt != $1.createdAt ? $0.createdAt < $1.createdAt : $0.id < $1.id }
    }

    private func document(for message: ChatMessage) -> MessageDocument {
        let stamp = message.bodyContent.hashValue ^ message.bodyContentType.hashValue
        if let cached = documents[message.id], cached.stamp == stamp { return cached.document }
        let document = MessageSanitizer.sanitize(message.bodyContent, contentType: message.bodyContentType)
        documents[message.id] = (stamp, document)
        return document
    }

    @discardableResult
    private func rebuildRows() -> Bool {
        let sorted = sortedMessages()
        let built = ConversationRowBuilder.build(
            messages: sorted, myUserId: myUserId, isGroup: isGroup, people: session.people,
            document: { self.document(for: $0) })
        guard built != rows else { return false }
        rows = built
        rowsVersion += 1
        return true
    }

    // MARK: Scrolling (called by the list view)

    func handleScroll(offset: Double, scrollable: Double, verticalChange: Double, extentChange: Double, viewportChange: Double) -> PinAction {
        let action = tracker.onScroll(
            offset: offset, scrollableHeight: scrollable, verticalChange: verticalChange, extentChange: extentChange, viewportChange: viewportChange)
        schedulePublish()
        return action
    }

    func setDragging(_ dragging: Bool) {
        tracker.setDragging(dragging)
        if !dragging { schedulePublish() }
    }

    /// The animation flag of a scroll-to-end the last update asked for, once.
    func takePendingScroll() -> Bool? {
        defer { pendingScroll = nil }
        return pendingScroll
    }

    /// The list applied a new snapshot: finish a history prepend (the view restored its position).
    func listDidApply() {
        if tracker.isAnchoring, pendingAnchorRows > 0 {
            _ = tracker.endAnchor(rowsAddedAbove: pendingAnchorRows)
            pendingAnchorRows = 0
        }
    }

    func jumpToLatest() {
        _ = tracker.jumpToLatest()
        newMessageCount = 0
        showJumpButton = false
        scrollToEndHandler?(true)
        schedulePublish()
    }

    private func schedulePublish() {
        guard !publishScheduled else { return }
        publishScheduled = true
        Task { @MainActor [weak self] in
            guard let self else { return }
            self.publishScheduled = false
            let jump = !self.tracker.isPinned
            if self.showJumpButton != jump { self.showJumpButton = jump }
            if self.tracker.isPinned, self.newMessageCount != 0 { self.newMessageCount = 0 }
            self.evaluateRead()
        }
    }

    // MARK: History

    func loadOlderIfNeeded() {
        guard isLoaded, hasMoreHistory, !isLoadingOlder else { return }
        if let failed = lastOlderFailure, Date().timeIntervalSince(failed) < 5 { return }
        guard let oldest = sortedMessages().first(where: { !$0.isLocal }) else { return }

        isLoadingOlder = true
        tracker.beginAnchor()
        let engine = session.messageEngine
        let id = chatId
        let before = oldest.createdAt
        Task { [weak self] in
            do {
                let page = try await engine.loadOlder(chatId: id, oldest: before, pageSize: ConversationViewModel.pageSize)
                self?.finishOlder(page.messages, hasMore: page.hasMore)
            } catch {
                self?.failOlder()
            }
        }
    }

    private func finishOlder(_ older: [ChatMessage], hasMore: Bool) {
        var added = 0
        for message in older where messages.values.first(where: { $0.id == message.id }) == nil {
            messages[message.rowId] = message
            learn(message)
            added += 1
        }
        hasMoreHistory = hasMore
        let changed = rebuildRows()
        if added > 0, changed {
            pendingAnchorRows = added
        } else {
            _ = tracker.endAnchor(rowsAddedAbove: 0)
        }
        isLoadingOlder = false
        resolveNames()
    }

    private func failOlder() {
        _ = tracker.endAnchor(rowsAddedAbove: 0)
        lastOlderFailure = Date()
        isLoadingOlder = false
        notice = "Couldn't load older messages."
    }

    // MARK: Read marking

    /// Marks the chat read when someone else's message is on screen: app in front, list at its end, one call per burst (1 s debounce).
    func evaluateRead() {
        let latest = messages.values
            .filter { !$0.isLocal && $0.kind == .message && !$0.isFrom(myUserId) }
            .map(\.createdAt).max()
        let readUpTo = [chat.lastReadAt, markedUpTo].compactMap { $0 }.max()
        let unseen: Bool
        if let latest { unseen = readUpTo.map { latest > $0 } ?? true } else { unseen = false }

        let allowed = ReadMarkPolicy.shouldMarkRead(
            windowForeground: sceneActive && isVisible, pinnedToBottom: tracker.isPinned, hasUnseenFromOthers: unseen)
        guard allowed, let latest else {
            readTask?.cancel()
            readTask = nil
            readScheduledFor = nil
            return
        }
        if readScheduledFor == latest { return }
        if let failed = lastReadFailure, Date().timeIntervalSince(failed) < 10 { return }

        readTask?.cancel()
        readScheduledFor = latest
        let engine = session.messageEngine
        let id = chatId
        readTask = Task { [weak self] in
            try? await Task.sleep(nanoseconds: UInt64(ReadMarkPolicy.debounce * 1_000_000_000))
            guard !Task.isCancelled, let self, self.readStillAllowed() else { return }
            do {
                try await engine.markRead(chatId: id)
                self.markedUpTo = latest
            } catch {
                self.lastReadFailure = Date()
                self.readScheduledFor = nil
            }
        }
    }

    private func readStillAllowed() -> Bool {
        ReadMarkPolicy.shouldMarkRead(windowForeground: sceneActive && isVisible, pinnedToBottom: tracker.isPinned, hasUnseenFromOthers: true)
    }

    // MARK: Commands

    func send() {
        let trimmed = composer.text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return }
        let mentions = composer.mentions(in: trimmed)
        let engine = session.messageEngine

        if let target = editTarget {
            composer.reset()
            editTarget = nil
            Task { [weak self] in
                do {
                    try await engine.edit(target, newText: trimmed, mentions: mentions)
                } catch {
                    self?.notice = "Couldn't save the edit."
                }
            }
            return
        }

        let reply = replyTarget.map { quote(of: $0) }
        composer.reset()
        replyTarget = nil
        let id = chatId
        Task {
            _ = await engine.send(chatId: id, text: trimmed, mentions: mentions, reply: reply)
        }
    }

    private func quote(of message: ChatMessage) -> ReplyQuote {
        ReplyQuote(
            messageId: message.id,
            senderName: ConversationRowBuilder.senderName(message, people: session.people),
            previewText: MessageSanitizer.toPreviewText(message.bodyContent, contentType: message.bodyContentType, maxLength: 200))
    }

    func beginReply(_ message: ChatMessage) {
        guard !message.isLocal, !message.isDeleted else { return }
        editTarget = nil
        replyTarget = message
    }

    func cancelReply() { replyTarget = nil }

    func canEdit(_ message: ChatMessage) -> Bool {
        message.isFrom(myUserId) && !message.isLocal && !message.isDeleted && message.kind == .message
    }

    func beginEdit(_ message: ChatMessage) {
        guard canEdit(message) else { return }
        replyTarget = nil
        editTarget = message
        let document = MessageSanitizer.sanitize(message.bodyContent, contentType: message.bodyContentType)
        // A reply quote at the top is not part of what the person typed.
        var blocks = document.blocks
        while case .quote? = blocks.first { blocks.removeFirst() }
        let people = message.mentions.compactMap { mention -> MentionCandidate? in
            guard let id = mention.userId, !mention.text.isEmpty else { return nil }
            return MentionCandidate(userId: id, displayName: mention.text)
        }
        composer.load(text: MessageDocument(blocks: blocks).toPlainText(), mentions: people)
    }

    func cancelEdit() {
        editTarget = nil
        composer.reset()
    }

    func confirmDelete(_ message: ChatMessage) {
        guard canEdit(message) else { return }
        deleteCandidate = message
    }

    func delete(_ message: ChatMessage) {
        deleteCandidate = nil
        let engine = session.messageEngine
        Task { [weak self] in
            do {
                try await engine.delete(message)
            } catch {
                self?.notice = "Couldn't delete the message."
            }
        }
    }

    func copy(_ message: ChatMessage) {
        #if canImport(UIKit)
        UIPasteboard.general.string = MessageSanitizer.toPlainText(message.bodyContent, contentType: message.bodyContentType)
        #endif
    }

    func react(_ message: ChatMessage, _ emoji: String) {
        guard !message.isLocal, !message.isDeleted else { return }
        let current = messages[message.rowId] ?? message
        let engine = session.messageEngine
        Task { [weak self] in
            do {
                try await engine.toggleReaction(current, reaction: emoji)
            } catch {
                self?.notice = "Couldn't update the reaction."
            }
        }
    }

    func toggle(_ chip: ReactionChip, on message: ChatMessage) {
        guard !chip.isCustom else { return }
        react(message, chip.reactionType)
    }

    func retry(_ message: ChatMessage) {
        let engine = session.messageEngine
        Task { await engine.retrySend(message) }
    }

    func discard(_ message: ChatMessage) {
        let engine = session.messageEngine
        Task { await engine.discardLocal(message) }
    }

    func open(_ url: URL) {
        // The same policy that sanitized the body is checked again: only http, https and mailto ever leave the app.
        guard let safe = UrlPolicy.safeLink(url.absoluteString), let target = URL(string: safe.absoluteString) else { return }
        if safe.scheme == "mailto" {
            #if canImport(UIKit)
            UIApplication.shared.open(target)
            #endif
        } else {
            safariURL = IdentifiableURL(url: target)
        }
    }
}
