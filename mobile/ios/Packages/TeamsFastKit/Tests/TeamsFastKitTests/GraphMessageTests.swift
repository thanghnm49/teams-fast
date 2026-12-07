import Foundation
import XCTest
@testable import TFGraph
import TFCore

final class GraphMessageTests: XCTestCase {
    private let t = Date(timeIntervalSince1970: 1_700_000_000.5)

    private func makeClient(_ transport: FakeTransport, tokens: AccessTokenProvider = FakeTokens()) -> GraphClient {
        GraphClient(transport: transport, tokens: tokens, sleep: { _ in }, random: { 0.5 })
    }

    private func messageJSON(id: String, text: String = "hi", extra: String = "") -> String {
        """
        {"id":"\(id)","messageType":"message","createdDateTime":"2024-05-01T10:00:00.123Z","lastModifiedDateTime":"2024-05-01T10:00:01.5Z",
         "from":{"user":{"id":"u1","displayName":"Lan","userIdentityType":"aadUser"}},
         "body":{"contentType":"html","content":"<p>\(text)</p>"}\(extra)}
        """
    }

    private func bodyJSON(_ request: HTTPRequest) throws -> [String: Any] {
        let body = try XCTUnwrap(request.body)
        return try XCTUnwrap(try JSONSerialization.jsonObject(with: body) as? [String: Any])
    }

    // MARK: Listing

    func testLatestMessagesBuildsTheDesktopQueryAndFollowsNextLink() async throws {
        let transport = FakeTransport()
        transport.enqueue(json(#"{"value":[\#(messageJSON(id: "2")),\#(messageJSON(id: "1"))],"@odata.nextLink":"https://graph.microsoft.com/v1.0/chats/c/messages?$skiptoken=x"}"#))
        transport.enqueue(json(#"{"value":[\#(messageJSON(id: "0"))]}"#))
        let client = makeClient(transport)

        let first = try await client.latestMessages(chatId: "19:abc@unq.gbl.spaces", top: 80)
        XCTAssertEqual(first.items.map(\.id), ["2", "1"])
        XCTAssertEqual(first.items[0].createdDateTime, GraphDate.parse("2024-05-01T10:00:00.123Z"))
        let next = try XCTUnwrap(first.nextLink)
        let second = try await client.messagesPage(nextLink: next)
        XCTAssertEqual(second.items.map(\.id), ["0"])
        XCTAssertNil(second.nextLink)

        XCTAssertEqual(
            transport.requests[0].url.absoluteString,
            "https://graph.microsoft.com/v1.0/chats/19%3Aabc%40unq.gbl.spaces/messages?$top=50&$orderby=createdDateTime%20desc")
        XCTAssertEqual(transport.requests[1].url.absoluteString, next)
    }

    func testOlderAndModifiedSinceUseUtcMillisecondFilters() async throws {
        let transport = FakeTransport()
        transport.enqueue(json(#"{"value":[]}"#))
        transport.enqueue(json(#"{"value":[]}"#))
        let client = makeClient(transport)
        let moment = Date(timeIntervalSince1970: 1_714_557_600.25) // 2024-05-01T10:00:00.250Z

        _ = try await client.messages(chatId: "c", before: moment, top: 20)
        _ = try await client.messages(chatId: "c", modifiedSince: moment, top: 20)

        XCTAssertEqual(
            transport.requests[0].url.absoluteString,
            "https://graph.microsoft.com/v1.0/chats/c/messages?$top=20&$orderby=createdDateTime%20desc&$filter=createdDateTime%20lt%202024-05-01T10:00:00.250Z")
        XCTAssertEqual(
            transport.requests[1].url.absoluteString,
            "https://graph.microsoft.com/v1.0/chats/c/messages?$top=20&$orderby=lastModifiedDateTime%20desc&$filter=lastModifiedDateTime%20gt%202024-05-01T10:00:00.250Z")
    }

    func testNextLinkToAnotherHostIsRefusedAndNeverGetsTheToken() async {
        let transport = FakeTransport()
        let client = makeClient(transport)
        do {
            _ = try await client.messagesPage(nextLink: "https://evil.example.com/v1.0/chats/c/messages")
            XCTFail("expected an error")
        } catch let error as GraphServiceError {
            XCTAssertEqual(error.code, "invalidNextLink")
        } catch {
            XCTFail("unexpected \(error)")
        }
        XCTAssertTrue(transport.requests.isEmpty)
    }

    func testMessageMappingCoversReactionsMentionsAttachmentsAndDeletion() async throws {
        let extra = """
        ,"deletedDateTime":null,"lastEditedDateTime":"2024-05-01T10:05:00Z","replyToId":"p",
        "mentions":[{"id":0,"mentionText":"Lan","mentioned":{"user":{"id":"u1","displayName":"Lan"}}}],
        "attachments":[{"id":"a1","contentType":"reference","contentUrl":"https://x/f.pdf","name":"f.pdf"}],
        "reactions":[
          {"reactionType":"like","createdDateTime":"2024-05-01T10:01:00Z","user":{"user":{"id":"u2","displayName":null}}},
          {"reactionType":"custom","displayName":"party_parrot","reactionContentUrl":"https://x/y.png","createdDateTime":"2024-05-01T10:02:00Z","user":{"user":{"id":"u3"}}},
          {"reactionType":"","user":{"user":{"id":"u4"}}}]
        """
        let transport = FakeTransport()
        transport.enqueue(json(messageJSON(id: "m1", text: "Xin chào", extra: extra)))
        let client = makeClient(transport)

        let graph = try await client.message(chatId: "c", messageId: "m1")
        let message = GraphMapper.toMessage(graph, chatId: "c")

        XCTAssertEqual(message.chatId, "c")
        XCTAssertEqual(message.kind, .message)
        XCTAssertEqual(message.state, .sent)
        XCTAssertEqual(message.fromUserId, "u1")
        XCTAssertEqual(message.replyToId, "p")
        XCTAssertNotNil(message.lastEditedAt)
        XCTAssertNil(message.deletedAt)
        XCTAssertEqual(message.mentions, [MessageMention(id: 0, text: "Lan", userId: "u1")])
        XCTAssertEqual(message.attachments.first?.name, "f.pdf")
        XCTAssertEqual(message.reactions.count, 2, "a reaction without a type is dropped")
        XCTAssertEqual(message.reactions[0].reactionType, "\u{1F44D}", "legacy names become emoji")
        XCTAssertEqual(message.reactions[1].reactionType, "custom")
        XCTAssertEqual(message.reactions[1].reactionName, "party_parrot")
        XCTAssertEqual(message.reactions[1].contentUrl, "https://x/y.png")
        XCTAssertEqual(message.createdAt, ChatMessage.round(GraphDate.parse("2024-05-01T10:00:00.123Z")!))
        XCTAssertEqual(
            transport.requests[0].url.absoluteString, "https://graph.microsoft.com/v1.0/chats/c/messages/m1")
    }

    // MARK: Commands

    func testSendPostsHtmlAndMentions() async throws {
        let transport = FakeTransport()
        transport.enqueue(json(messageJSON(id: "new"), status: 201))
        let client = makeClient(transport)
        let outgoing = OutgoingMessageBuilder.build(
            "Chào Lan", mentions: [ComposerMention(start: 5, length: 3, userId: "u1", displayName: "Lan")])

        let sent = try await client.sendMessage(chatId: "c", message: outgoing)

        XCTAssertEqual(sent.id, "new")
        let request = transport.requests[0]
        XCTAssertEqual(request.method, "POST")
        XCTAssertEqual(request.url.absoluteString, "https://graph.microsoft.com/v1.0/chats/c/messages")
        XCTAssertEqual(request.header("Content-Type"), "application/json; charset=utf-8")
        XCTAssertEqual(request.header("Authorization"), "Bearer token-1")
        let body = try bodyJSON(request)
        let bodyObject = try XCTUnwrap(body["body"] as? [String: Any])
        XCTAssertEqual(bodyObject["contentType"] as? String, "html")
        XCTAssertEqual(bodyObject["content"] as? String, outgoing.html)
        let mentions = try XCTUnwrap(body["mentions"] as? [[String: Any]])
        XCTAssertEqual(mentions.count, 1)
        XCTAssertEqual(mentions[0]["id"] as? Int, 0)
        XCTAssertEqual(mentions[0]["mentionText"] as? String, "Lan")
        let user = try XCTUnwrap((mentions[0]["mentioned"] as? [String: Any])?["user"] as? [String: Any])
        XCTAssertEqual(user["id"] as? String, "u1")
        XCTAssertEqual(user["userIdentityType"] as? String, "aadUser")
    }

    func testSendWithoutMentionsOmitsTheMentionsArray() async throws {
        let transport = FakeTransport()
        transport.enqueue(json(messageJSON(id: "new")))
        _ = try await makeClient(transport).sendMessage(chatId: "c", message: OutgoingMessageBuilder.build("hi"))
        XCTAssertNil(try bodyJSON(transport.requests[0])["mentions"])
    }

    func testEditPatchesAndAcceptsNoContent() async throws {
        let transport = FakeTransport()
        transport.enqueue(HTTPResponse(status: 204))
        try await makeClient(transport).updateMessage(chatId: "c", messageId: "m", message: OutgoingMessageBuilder.build("sửa"))
        let request = transport.requests[0]
        XCTAssertEqual(request.method, "PATCH")
        XCTAssertEqual(request.url.absoluteString, "https://graph.microsoft.com/v1.0/chats/c/messages/m")
        XCTAssertEqual((try bodyJSON(request)["mentions"] as? [Any])?.count, 0, "an edit always sends the mentions array")
    }

    func testSoftDeleteAndReactionsAndMarkRead() async throws {
        let transport = FakeTransport()
        for _ in 0..<4 { transport.enqueue(HTTPResponse(status: 204)) }
        let client = makeClient(transport)

        try await client.softDeleteMessage(userId: "me", chatId: "c", messageId: "m")
        try await client.setReaction(chatId: "c", messageId: "m", reactionType: "\u{1F44D}")
        try await client.unsetReaction(chatId: "c", messageId: "m", reactionType: "\u{1F44D}")
        try await client.markChatRead(chatId: "c", userId: "me", tenantId: "t")

        let urls = transport.requests.map(\.url.absoluteString)
        XCTAssertEqual(urls, [
            "https://graph.microsoft.com/v1.0/users/me/chats/c/messages/m/softDelete",
            "https://graph.microsoft.com/v1.0/chats/c/messages/m/setReaction",
            "https://graph.microsoft.com/v1.0/chats/c/messages/m/unsetReaction",
            "https://graph.microsoft.com/v1.0/chats/c/markChatReadForUser",
        ])
        XCTAssertEqual(try bodyJSON(transport.requests[1])["reactionType"] as? String, "\u{1F44D}")
        let user = try XCTUnwrap(try bodyJSON(transport.requests[3])["user"] as? [String: Any])
        XCTAssertEqual(user["id"] as? String, "me")
        XCTAssertEqual(user["tenantId"] as? String, "t")
    }

    func testCreateChatChoosesOneOnOneOrGroup() async throws {
        let chatJSON = #"{"id":"19:new","chatType":"oneOnOne"}"#
        let transport = FakeTransport()
        transport.enqueue(json(chatJSON, status: 201))
        transport.enqueue(json(#"{"id":"19:grp","chatType":"group","topic":"Dự án"}"#, status: 201))
        let client = makeClient(transport)

        _ = try await client.createChat(myUserId: "me", otherUserIds: ["u1", "ME", "u1"], topic: "ignored for 1:1")
        let one = try bodyJSON(transport.requests[0])
        XCTAssertEqual(one["chatType"] as? String, "oneOnOne")
        XCTAssertNil(one["topic"])
        let oneMembers = try XCTUnwrap(one["members"] as? [[String: Any]])
        XCTAssertEqual(oneMembers.count, 2)
        XCTAssertEqual(oneMembers[1]["user@odata.bind"] as? String, "https://graph.microsoft.com/v1.0/users('u1')")
        XCTAssertEqual(oneMembers[0]["@odata.type"] as? String, "#microsoft.graph.aadUserConversationMember")

        let group = try await client.createChat(myUserId: "me", otherUserIds: ["u1", "u2"], topic: "  Dự án  ")
        XCTAssertEqual(group.topic, "Dự án")
        let body = try bodyJSON(transport.requests[1])
        XCTAssertEqual(body["chatType"] as? String, "group")
        XCTAssertEqual(body["topic"] as? String, "Dự án")
    }

    func testCreateChatNeedsAnotherMember() async {
        let client = makeClient(FakeTransport())
        do {
            _ = try await client.createChat(myUserId: "me", otherUserIds: ["ME"], topic: nil)
            XCTFail("expected an error")
        } catch let error as GraphServiceError {
            XCTAssertEqual(error.statusCode, 400)
        } catch {
            XCTFail("unexpected \(error)")
        }
    }

    // MARK: People and presence

    func testSearchUsersSendsConsistencyLevelAndEscapesTheQuery() async throws {
        let transport = FakeTransport()
        transport.enqueue(json(#"{"value":[{"id":"u1","displayName":"Nguyễn Văn An","mail":"an@x.io"}]}"#))
        let users = try await makeClient(transport).searchUsers(query: "  \"An\\ ", top: 99)

        XCTAssertEqual(users.map(\.displayName), ["Nguyễn Văn An"])
        let request = transport.requests[0]
        XCTAssertEqual(request.header("ConsistencyLevel"), "eventual")
        let url = request.url.absoluteString
        XCTAssertTrue(url.hasPrefix("https://graph.microsoft.com/v1.0/users?$search=%22displayName%3AAn%22%20OR%20%22mail%3AAn%22"), url)
        XCTAssertTrue(url.hasSuffix("&$top=50&$count=true"), url)
    }

    func testSearchWithBlankQueryDoesNotCallGraph() async throws {
        let transport = FakeTransport()
        let users = try await makeClient(transport).searchUsers(query: " \" ")
        XCTAssertTrue(users.isEmpty)
        XCTAssertTrue(transport.requests.isEmpty)
    }

    func testUserDisplayNameReturnsNilForNotFoundAndForbidden() async throws {
        let transport = FakeTransport()
        transport.enqueue(json(#"{"id":"u","displayName":"  Lan  "}"#))
        transport.enqueue(json(#"{"error":{"code":"Request_ResourceNotFound","message":"x"}}"#, status: 404))
        transport.enqueue(json(#"{"error":{"code":"Authorization_RequestDenied","message":"x"}}"#, status: 403))
        let client = makeClient(transport)
        let found = try await client.userDisplayName(userId: "u")
        let missing = try await client.userDisplayName(userId: "x")
        let denied = try await client.userDisplayName(userId: "y")
        XCTAssertEqual(found, "Lan")
        XCTAssertNil(missing)
        XCTAssertNil(denied)
        XCTAssertEqual(transport.requests[0].url.absoluteString, "https://graph.microsoft.com/v1.0/users/u?$select=id,displayName")
    }

    func testPresencesAreBatchedAtSixHundredFifty() async throws {
        let transport = FakeTransport()
        transport.enqueue(json(#"{"value":[{"id":"u0","availability":"Available","activity":"Available"}]}"#))
        transport.enqueue(json(#"{"value":[{"id":"u700","availability":"Busy","activity":"InACall"}]}"#))
        let ids = (0..<701).map { "u\($0)" } + ["U0"]
        let result = try await makeClient(transport).presences(userIds: ids)

        XCTAssertEqual(result.map(\.id), ["u0", "u700"])
        XCTAssertEqual(transport.requests.count, 2)
        XCTAssertEqual(transport.requests[0].url.absoluteString, "https://graph.microsoft.com/v1.0/communications/getPresencesByUserId")
        XCTAssertEqual((try bodyJSON(transport.requests[0])["ids"] as? [String])?.count, 650)
        XCTAssertEqual((try bodyJSON(transport.requests[1])["ids"] as? [String])?.count, 51)
        XCTAssertEqual(GraphMapper.toPresence(result[1])?.dot, .busy)
    }

    // MARK: Inline images and hosted content

    func testGraphContentCarriesTheTokenButOtherHostsNever() async throws {
        let transport = FakeTransport()
        transport.enqueue(HTTPResponse(status: 200, headers: ["Content-Type": "image/png; charset=binary"], body: Data([1, 2, 3])))
        transport.enqueue(HTTPResponse(status: 200, headers: ["Content-Type": "image/jpeg"], body: Data([4, 5])))
        let client = makeClient(transport)

        let graphImage = try await client.getContent(
            url: URL(string: "https://graph.microsoft.com/v1.0/chats/c/messages/m/hostedContents/h/$value")!, maxBytes: 1024)
        let publicImage = try await client.getContent(url: URL(string: "https://cdn.contoso.com/a.jpg")!, maxBytes: 1024)

        XCTAssertEqual(graphImage.contentType, "image/png")
        XCTAssertEqual(publicImage.data, Data([4, 5]))
        XCTAssertEqual(transport.requests[0].header("Authorization"), "Bearer token-1")
        XCTAssertNil(transport.requests[1].header("Authorization"))
    }

    func testRedirectFromGraphToStorageDropsTheToken() async throws {
        let transport = FakeTransport()
        transport.enqueue(HTTPResponse(status: 302, headers: ["Location": "https://storage.contoso.net/blob?sig=abc"]))
        transport.enqueue(HTTPResponse(status: 200, headers: ["Content-Type": "image/png"], body: Data([9])))
        let client = makeClient(transport)

        let result = try await client.getContent(url: URL(string: "https://graph.microsoft.com/v1.0/x/$value")!, maxBytes: 1024)

        XCTAssertEqual(result.data, Data([9]))
        XCTAssertNotNil(transport.requests[0].header("Authorization"))
        XCTAssertNil(transport.requests[1].header("Authorization"))
    }

    func testGetContentRefusesHttpAndCredentialedUrls() async {
        let client = makeClient(FakeTransport())
        for text in ["http://cdn.contoso.com/a.png", "https://user:pw@cdn.contoso.com/a.png"] {
            do {
                _ = try await client.getContent(url: URL(string: text)!, maxBytes: 10)
                XCTFail("expected an error for \(text)")
            } catch let error as GraphServiceError {
                XCTAssertEqual(error.code, "invalidUrl")
            } catch {
                XCTFail("unexpected \(error)")
            }
        }
    }

    func testOversizedContentIsRejected() async {
        let transport = FakeTransport()
        transport.enqueue(HTTPResponse(status: 200, headers: ["Content-Type": "image/png"], body: Data(count: 100)))
        do {
            _ = try await makeClient(transport).getContent(url: URL(string: "https://cdn.contoso.com/a.png")!, maxBytes: 10)
            XCTFail("expected an error")
        } catch let error as GraphServiceError {
            XCTAssertEqual(error.statusCode, 413)
        } catch {
            XCTFail("unexpected \(error)")
        }
    }
}
