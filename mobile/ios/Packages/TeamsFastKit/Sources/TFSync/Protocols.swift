import Foundation
import TFCore
import TFGraph
import TFStorage

/// The part of Graph the chat-list sync needs. `GraphClient` conforms; tests use a fake.
public protocol ChatListSource: Sendable {
    func listChats(nextLink: String?, top: Int) async throws -> GraphPage<GraphChat>
}

extension GraphClient: ChatListSource {}

/// Local persistence of the chat list. `CacheDatabase` conforms.
public protocol ChatCache: Sendable {
    func loadChats() throws -> [Chat]
    func upsertChats(_ chats: [Chat]) throws
}

extension CacheDatabase: ChatCache {}

/// The part of Graph the open-chat sync and the chat commands need. `GraphClient` conforms; tests use a fake.
public protocol MessageSource: Sendable {
    func latestMessages(chatId: String, top: Int) async throws -> GraphPage<GraphChatMessage>
    func messages(chatId: String, before: Date, top: Int) async throws -> GraphPage<GraphChatMessage>
    func messages(chatId: String, modifiedSince: Date, top: Int) async throws -> GraphPage<GraphChatMessage>
    func messagesPage(nextLink: String) async throws -> GraphPage<GraphChatMessage>
    func sendMessage(chatId: String, message: OutgoingMessage) async throws -> GraphChatMessage
    func updateMessage(chatId: String, messageId: String, message: OutgoingMessage) async throws
    func softDeleteMessage(userId: String, chatId: String, messageId: String) async throws
    func setReaction(chatId: String, messageId: String, reactionType: String) async throws
    func unsetReaction(chatId: String, messageId: String, reactionType: String) async throws
    func markChatRead(chatId: String, userId: String, tenantId: String) async throws
    func createChat(myUserId: String, otherUserIds: [String], topic: String?) async throws -> GraphChat
    func chat(id: String) async throws -> GraphChat
}

extension GraphClient: MessageSource {}

/// The part of Graph that names and presence need.
public protocol DirectorySource: Sendable {
    func userDisplayName(userId: String) async throws -> String?
    func presences(userIds: [String]) async throws -> [GraphPresence]
}

extension GraphClient: DirectorySource {}

/// Local persistence of messages. `CacheDatabase` conforms (the typed methods live in TFStorage).
public protocol MessageCache: Sendable {
    func loadChatMessages(chatId: String, limit: Int, before: Date?) throws -> [ChatMessage]
    func chatMessages(chatId: String, ids: [String]) throws -> [String: ChatMessage]
    func upsertChatMessages(_ messages: [ChatMessage]) throws
    func deleteChatMessage(chatId: String, id: String) throws
    func loadUnconfirmedMessages() throws -> [ChatMessage]
    @discardableResult
    func pruneMessages(chatId: String, keep: Int) throws -> Int
    func syncState(chatId: String) throws -> ChatSyncState
    func setSyncState(_ state: ChatSyncState, chatId: String) throws
    func upsertChats(_ chats: [Chat]) throws
}

extension CacheDatabase: MessageCache {}

/// Read and write access to the chat summaries the chat-list engine owns. `SyncEngine` conforms.
public protocol ChatStore: Sendable {
    func chat(id: String) async -> Chat?
    func store(chat: Chat) async
}
