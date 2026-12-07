import XCTest
import TFCore
import TFGraph
import TFStorage
import TFSync
@testable import TeamsFast

/// Chat UI logic that does not need a screen: row building, composer mentions, inline rendering, and the message commands run against
/// the dev-preview fake of Graph (Debug builds only).
@MainActor
final class ConversationLogicTests: XCTestCase {
    private func calendar() -> Calendar {
        var calendar = Calendar(identifier: .gregorian)
        calendar.timeZone = TimeZone(identifier: "UTC")!
        return calendar
    }

    private func message(_ id: String, from: String, minute: Int, day: Int = 7, html: String = "<p>hi</p>") -> ChatMessage {
        var parts = DateComponents()
        parts.year = 2026
        parts.month = 12
        parts.day = day
        parts.hour = 10
        parts.minute = minute
        parts.timeZone = TimeZone(identifier: "UTC")
        let date = calendar().date(from: parts)!
        return ChatMessage(id: id, chatId: "c", fromUserId: from, fromDisplayName: "Person \(from)", createdAt: date, bodyContent: html)
    }

    func testRowsHaveDaySeparatorsAndSenderRuns() {
        let now = calendar().date(from: DateComponents(timeZone: TimeZone(identifier: "UTC"), year: 2026, month: 12, day: 7, hour: 12))!
        let rows = ConversationRowBuilder.build(
            messages: [
                message("1", from: "a", minute: 0, day: 6),
                message("2", from: "a", minute: 1, day: 7),
                message("3", from: "a", minute: 2, day: 7),
                message("4", from: "b", minute: 3, day: 7),
                message("5", from: "me", minute: 4, day: 7),
            ],
            myUserId: "me", isGroup: true, people: PeopleDirectory(), calendar: calendar(), now: now,
            document: { MessageSanitizer.sanitize($0.bodyContent, contentType: $0.bodyContentType) })

        // day, 1, day, 2, 3, 4, 5
        XCTAssertEqual(rows.count, 7)
        guard case .separator(let first) = rows[0].kind, case .separator(let second) = rows[2].kind else { return XCTFail("separators expected") }
        XCTAssertEqual(first, "Yesterday")
        XCTAssertEqual(second, "Today")

        func item(_ index: Int) -> MessageItem? {
            if case .message(let item) = rows[index].kind { return item }
            return nil
        }
        XCTAssertEqual(item(1)?.showSender, true)
        XCTAssertEqual(item(3)?.showSender, true, "first of a new day starts a new run")
        XCTAssertEqual(item(4)?.showSender, false, "same sender within minutes continues the run")
        XCTAssertEqual(item(5)?.showSender, true, "another sender")
        XCTAssertEqual(item(6)?.isMine, true)
        XCTAssertEqual(item(6)?.showSender, false, "my own messages never show a name")
    }

    func testDeletedMessageHasNoBodyOrReactions() {
        var deleted = message("1", from: "a", minute: 0)
        deleted.deletedAt = deleted.createdAt
        deleted.reactions = [MessageReaction(reactionType: "\u{1F44D}", userId: "x")]
        let rows = ConversationRowBuilder.build(
            messages: [deleted], myUserId: "me", isGroup: false, people: PeopleDirectory(), calendar: calendar(), now: deleted.createdAt,
            document: { MessageSanitizer.sanitize($0.bodyContent, contentType: $0.bodyContentType) })
        guard case .message(let item) = rows[1].kind else { return XCTFail("message row expected") }
        XCTAssertNil(item.document)
        XCTAssertTrue(item.chips.isEmpty)
    }

    func testMentionQueryAndPick() {
        XCTAssertEqual(ComposerState.trailingQuery(in: "hello @Bi"), "Bi")
        XCTAssertEqual(ComposerState.trailingQuery(in: "@"), "")
        XCTAssertNil(ComposerState.trailingQuery(in: "mail me@home"), "an @ inside a word is not a mention")
        XCTAssertNil(ComposerState.trailingQuery(in: "no mention here"))

        let composer = ComposerState()
        composer.candidates = [
            MentionCandidate(userId: "u1", displayName: "Trần Thị Bình"),
            MentionCandidate(userId: "u2", displayName: "Lê Hoàng Cường"),
        ]
        composer.text = "Chào @tran"
        XCTAssertEqual(composer.suggestions.map(\.userId), ["u1"], "accents and case are ignored")
        composer.pick(composer.suggestions[0])
        XCTAssertEqual(composer.text, "Chào @Trần Thị Bình ")
        XCTAssertNil(composer.mentionQuery)

        let trimmed = composer.text.trimmingCharacters(in: .whitespacesAndNewlines)
        let mentions = composer.mentions(in: trimmed)
        XCTAssertEqual(mentions.count, 1)
        XCTAssertEqual(mentions[0].start, 5)
        XCTAssertEqual(mentions[0].length, "@Trần Thị Bình".utf16.count)

        let outgoing = OutgoingMessageBuilder.build(trimmed, mentions: mentions)
        XCTAssertEqual(outgoing.html, "<p>Ch&#224;o <at id=\"0\">Tr&#7847;n Th&#7883; B&#236;nh</at></p>")
        XCTAssertEqual(outgoing.mentions.first?.userId, "u1")
    }

    func testBodyRendererSplitsAtImagesAndKeepsOnlySafeLinks() {
        let document = MessageSanitizer.sanitize(
            "<p>Xem <a href=\"https://example.com/a\">tại đây</a> và <a href=\"javascript:alert(1)\">đây</a></p>"
                + "<p>Ảnh <img src=\"https://graph.microsoft.com/v1.0/chats/c/messages/m/hostedContents/h/$value\"> xong</p>",
            contentType: "html")
        guard case .paragraph(let first)? = document.blocks.first, case .paragraph(let second)? = document.blocks.last else {
            return XCTFail("two paragraphs expected")
        }
        let firstSegments = BodyRenderer.segments(first)
        XCTAssertEqual(firstSegments.count, 1)
        if case .text(let text) = firstSegments[0] {
            let links = text.runs.compactMap { $0.link }
            XCTAssertEqual(links.map(\.absoluteString), ["https://example.com/a"], "the javascript: link is plain text")
        } else {
            XCTFail("text expected")
        }

        let secondSegments = BodyRenderer.segments(second)
        XCTAssertEqual(secondSegments.count, 3, "text, image, text")
        if case .image(let ref) = secondSegments[1] {
            XCTAssertTrue(ref.requiresAuthentication, "Graph hosted content is fetched with the token")
        } else {
            XCTFail("image expected")
        }
    }

    func testIncomingFlagParsing() {
        #if DEBUG
        XCTAssertEqual(DevPreview.incomingInterval(arguments: ["app"]), 0)
        XCTAssertEqual(DevPreview.incomingInterval(arguments: ["app", "-devIncoming", "7"]), 7)
        XCTAssertEqual(DevPreview.incomingInterval(arguments: ["app", "-devIncoming"]), 5)
        XCTAssertTrue(DevPreview.shouldUse(configIsValid: true, arguments: ["app", "-devIncoming", "5"]))
        #endif
    }

    func testInlineImageSizingKeepsTheRowHeight() {
        let remembered = (width: 480, height: 300)
        let placeholder = InlineImageSizing.placeholder(markupWidth: nil, markupHeight: nil, remembered: remembered, maxWidth: 240, maxHeight: 320)
        let finished = InlineImageSizing.fit(pixelWidth: 480, pixelHeight: 300, maxWidth: 240, maxHeight: 320)
        XCTAssertEqual(placeholder.width, finished.width)
        XCTAssertEqual(placeholder.height, finished.height)
    }
}

#if DEBUG
/// The commands of the message engine, end to end against the synthetic Graph.
final class SyntheticMessageFlowTests: XCTestCase {
    private struct Stack {
        let client: GraphClient
        let list: SyncEngine
        let messages: MessageEngine
        let cache: CacheDatabase
    }

    private func makeStack(incomingInterval: Int = 0) async throws -> Stack {
        let keys = InMemoryKeyStore()
        let protector = try AESGCMCacheProtector(key: keys.key(for: "flow"))
        let cache = try CacheDatabase(path: nil, protector: protector)
        let client = GraphClient(transport: SyntheticTransport(incomingInterval: incomingInterval), tokens: SyntheticTokens())
        let list = SyncEngine(source: client, cache: cache, myUserId: DevPreview.myId)
        try await list.syncOnce()
        let messages = MessageEngine(
            source: client, cache: cache, chats: list,
            me: SyncIdentity(userId: DevPreview.myId, displayName: SyntheticBackend.myName, tenantId: DevPreview.account.tenantId))
        return Stack(client: client, list: list, messages: messages, cache: cache)
    }

    func testHistoryPagesBackThroughTheLongChat() async throws {
        let stack = try await makeStack()
        let chatId = SyntheticBackend.firstChatId
        try await stack.messages.syncOnce(chatId: chatId)

        var all = await stack.messages.loadCached(chatId: chatId, limit: 1000)
        XCTAssertEqual(all.count, 50, "the first poll loads the newest page")

        var guardCount = 0
        while all.count < SyntheticBackend.longChatMessages, guardCount < 20 {
            let oldest = try XCTUnwrap(all.first?.createdAt)
            let page = try await stack.messages.loadOlder(chatId: chatId, oldest: oldest, pageSize: 50)
            XCTAssertFalse(page.messages.isEmpty)
            all = await stack.messages.loadCached(chatId: chatId, limit: 1000)
            guardCount += 1
        }
        XCTAssertEqual(all.count, SyntheticBackend.longChatMessages)
        XCTAssertEqual(Set(all.map(\.id)).count, all.count, "no duplicates across pages")
    }

    func testGeneratedMessagesCoverTheRichContent() async throws {
        let stack = try await makeStack()
        let chatId = SyntheticBackend.chatId(1)
        try await stack.messages.syncOnce(chatId: chatId)
        let messages = await stack.messages.loadCached(chatId: chatId, limit: 100)
        XCTAssertTrue(messages.contains { $0.bodyContent.contains("<pre>") })
        XCTAssertTrue(messages.contains { $0.bodyContent.contains("<img") && !$0.bodyContent.contains("width=") })
        XCTAssertTrue(messages.contains { !$0.mentions.isEmpty })
        XCTAssertTrue(messages.contains { $0.lastEditedAt != nil })
        XCTAssertTrue(messages.contains { $0.isDeleted })
        XCTAssertTrue(messages.contains { $0.reactions.contains { ReactionKeys.isCustom($0) } })
        XCTAssertTrue(messages.contains { $0.bodyContent.contains("Chào") })
    }

    func testSendEditReactDeleteRoundTrip() async throws {
        let stack = try await makeStack()
        let chatId = SyntheticBackend.chatId(1)
        try await stack.messages.syncOnce(chatId: chatId)

        let local = await stack.messages.send(chatId: chatId, text: "Xin chào cả nhà")
        XCTAssertEqual(local.state, .pending)
        XCTAssertTrue(local.isLocal)
        await stack.messages.waitForSends()

        var cached = await stack.messages.loadCached(chatId: chatId, limit: 200)
        XCTAssertFalse(cached.contains { $0.isLocal }, "the server copy replaced the local one")
        let sent = try XCTUnwrap(cached.last)
        XCTAssertEqual(sent.fromUserId, DevPreview.myId)
        XCTAssertEqual(sent.clientId, local.clientId)

        try await stack.messages.edit(sent, newText: "Đã sửa nội dung")
        try await stack.messages.syncOnce(chatId: chatId)
        cached = await stack.messages.loadCached(chatId: chatId, limit: 200)
        let edited = try XCTUnwrap(cached.last)
        XCTAssertNotNil(edited.lastEditedAt)
        XCTAssertTrue(MessageSanitizer.toPlainText(edited.bodyContent, contentType: edited.bodyContentType).contains("Đã sửa"))

        try await stack.messages.toggleReaction(edited, reaction: "\u{1F44D}")
        try await stack.messages.syncOnce(chatId: chatId)
        cached = await stack.messages.loadCached(chatId: chatId, limit: 200)
        let reacted = try XCTUnwrap(cached.last)
        XCTAssertTrue(ReactionKeys.isMine(reacted.reactions, "\u{1F44D}", myUserId: DevPreview.myId))

        try await stack.messages.delete(reacted)
        try await stack.messages.syncOnce(chatId: chatId)
        cached = await stack.messages.loadCached(chatId: chatId, limit: 200)
        XCTAssertTrue(try XCTUnwrap(cached.last).isDeleted)
    }

    func testRefusedSendBecomesFailedAndCanBeDiscarded() async throws {
        let stack = try await makeStack()
        let chatId = SyntheticBackend.chatId(1)
        try await stack.messages.syncOnce(chatId: chatId)
        _ = await stack.messages.send(chatId: chatId, text: "this one #fail")
        await stack.messages.waitForSends()

        var cached = await stack.messages.loadCached(chatId: chatId, limit: 200)
        let failed = try XCTUnwrap(cached.last)
        XCTAssertEqual(failed.state, .failed)
        XCTAssertNotNil(failed.errorMessage)

        await stack.messages.discardLocal(failed)
        cached = await stack.messages.loadCached(chatId: chatId, limit: 200)
        XCTAssertFalse(cached.contains { $0.isLocal })
    }

    func testOpeningAnUnreadChatMarksItRead() async throws {
        let stack = try await makeStack()
        let unreadId = SyntheticBackend.chatId(3)
        let beforeChat = await stack.list.chat(id: unreadId)
        let before = try XCTUnwrap(beforeChat)
        XCTAssertTrue(before.isUnread(myUserId: DevPreview.myId))

        try await stack.messages.syncOnce(chatId: unreadId)
        try await stack.messages.markRead(chatId: unreadId)
        let afterChat = await stack.list.chat(id: unreadId)
        let after = try XCTUnwrap(afterChat)
        XCTAssertFalse(after.isUnread(myUserId: DevPreview.myId))
    }

    func testCreateChatReusesOneToOneAndMakesGroups() async throws {
        let stack = try await makeStack()
        let existing = try await stack.messages.createChat(userIds: [SyntheticBackend.userId(3)], topic: nil)
        XCTAssertEqual(existing.id, SyntheticBackend.chatId(3))

        let group = try await stack.messages.createChat(userIds: [SyntheticBackend.userId(2), SyntheticBackend.userId(5)], topic: "Nhóm thử")
        XCTAssertTrue(group.id.contains("synthetic-new"))
        XCTAssertEqual(group.topic, "Nhóm thử")
        let listed = await stack.list.chat(id: group.id)
        XCTAssertNotNil(listed, "the new chat is in the chat list")
    }

    func testPeopleSearchPresenceAndNames() async throws {
        let stack = try await makeStack()
        let found = try await stack.client.searchUsers(query: "Bình")
        XCTAssertTrue(found.contains { $0.displayName == "Trần Thị Bình" })

        let presences = try await stack.client.presences(userIds: [SyntheticBackend.userId(0), SyntheticBackend.userId(1)])
        XCTAssertEqual(presences.count, 2)
        XCTAssertTrue(presences.compactMap(GraphMapper.toPresence).allSatisfy { $0.dot != .unknown })

        let directory = PeopleDirectory()
        let resolver = UserNameResolver(source: stack.client)
        let learned = await resolver.resolve([SyntheticBackend.guestId], into: directory)
        XCTAssertTrue(learned)
        XCTAssertEqual(directory.name(for: SyntheticBackend.guestId), SyntheticBackend.guestName)
    }

    func testIncomingMessagesArriveWhilePolling() async throws {
        let stack = try await makeStack(incomingInterval: 1)
        let chatId = SyntheticBackend.firstChatId
        try await stack.messages.syncOnce(chatId: chatId)
        let before = await stack.messages.loadCached(chatId: chatId, limit: 1000).count

        try await Task.sleep(nanoseconds: 2_500_000_000)
        try await stack.messages.syncOnce(chatId: chatId)
        let after = await stack.messages.loadCached(chatId: chatId, limit: 1000)
        XCTAssertGreaterThan(after.count, before)
        XCTAssertTrue(after.suffix(2).contains { $0.bodyContent.contains("Tin nhắn") || $0.bodyContent.contains("Ảnh") })
    }
}
#endif
