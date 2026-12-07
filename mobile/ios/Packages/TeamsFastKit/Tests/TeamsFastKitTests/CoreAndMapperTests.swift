import Foundation
import XCTest
@testable import TFGraph
import TFCore

final class AppConfigTests: XCTestCase {
    private let guid = "0b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0"

    func testValidConfigurationUsesDesktopScopes() throws {
        let config = try AppConfig.validated(clientId: guid.uppercased(), tenantId: "contoso.onmicrosoft.com")
        XCTAssertEqual(config.clientId, guid)
        XCTAssertEqual(config.scopes, AppConfig.defaultScopes)
        XCTAssertEqual(config.redirectUri, "msauth.com.teamsfast.app://auth")
        XCTAssertEqual(config.authorityURLString, "https://login.microsoftonline.com/contoso.onmicrosoft.com")
        XCTAssertTrue(config.hasScope("chat.readwrite"))
    }

    func testPlaceholderAndMissingIdsAreRejected() {
        let zero = "00000000-0000-0000-0000-000000000000"
        XCTAssertThrowsError(try AppConfig.validated(clientId: zero, tenantId: guid))
        XCTAssertThrowsError(try AppConfig.validated(clientId: nil, tenantId: guid))
        XCTAssertThrowsError(try AppConfig.validated(clientId: "not-a-guid", tenantId: guid))
        XCTAssertThrowsError(try AppConfig.validated(clientId: guid, tenantId: zero))
        XCTAssertThrowsError(try AppConfig.validated(clientId: guid, tenantId: ""))
        XCTAssertThrowsError(try AppConfig.validated(clientId: guid, tenantId: "$(TEAMSFAST_TENANT_ID)"))
    }

    func testMultiTenantAuthoritiesAreRejected() {
        for tenant in ["common", "Organizations", "consumers"] {
            XCTAssertThrowsError(try AppConfig.validated(clientId: guid, tenantId: tenant), tenant) { error in
                XCTAssertTrue(error is ConfigurationError)
            }
        }
    }

    func testTenantGuidIsAccepted() throws {
        XCTAssertEqual(try AppConfig.validated(clientId: guid, tenantId: guid).tenantId, guid)
    }

    func testScopesAreParsedAndValidated() throws {
        let config = try AppConfig.validated(clientId: guid, tenantId: guid, scopes: "User.Read, openid; Chat.ReadWrite user.read offline_access")
        XCTAssertEqual(config.scopes, ["User.Read", "Chat.ReadWrite"])
        XCTAssertThrowsError(try AppConfig.validated(clientId: guid, tenantId: guid, scopes: "https://graph.microsoft.com/.default"))
        XCTAssertThrowsError(try AppConfig.validated(clientId: guid, tenantId: guid, scopes: "bad scope!"))
        XCTAssertThrowsError(try AppConfig.validated(clientId: guid, tenantId: guid, scopes: "openid profile"))
    }

    func testRedirectMustBeAnMsauthUri() {
        XCTAssertThrowsError(try AppConfig.validated(clientId: guid, tenantId: guid, redirectUri: "http://localhost"))
        XCTAssertNoThrow(try AppConfig.validated(clientId: guid, tenantId: guid, redirectUri: "msauth.com.example.app://auth"))
    }
}

final class ModelTests: XCTestCase {
    private let t = Date(timeIntervalSince1970: 1_700_000_000)

    func testUnreadRules() {
        var chat = Chat(id: "c", lastMessageAt: t, lastMessageFromId: "other")
        XCTAssertTrue(chat.isUnread(myUserId: "me"), "no read marker")
        chat.lastReadAt = t.addingTimeInterval(-10)
        XCTAssertTrue(chat.isUnread(myUserId: "me"))
        chat.lastReadAt = t
        XCTAssertFalse(chat.isUnread(myUserId: "me"), "read up to the last message")
        chat.lastReadAt = nil
        chat.lastMessageFromId = "ME"
        XCTAssertFalse(chat.isUnread(myUserId: "me"), "own message, case-insensitive")
        XCTAssertFalse(Chat(id: "x").isUnread(myUserId: "me"), "no messages")
    }

    func testDisplayTitle() {
        let members = [
            ChatMember(userId: "me", displayName: "Tôi"),
            ChatMember(userId: "a", displayName: "Lê Thị Hồng"),
            ChatMember(userId: "b", displayName: "Trần Quốc Bảo"),
        ]
        XCTAssertEqual(Chat(id: "1", topic: "Dự án Alpha", members: members).displayTitle(myUserId: "me"), "Dự án Alpha")
        XCTAssertEqual(Chat(id: "2", kind: .group, members: members).displayTitle(myUserId: "me"), "Lê Thị Hồng, Trần Quốc Bảo")
        XCTAssertEqual(Chat(id: "3", kind: .oneOnOne).displayTitle(myUserId: "me"), "Chat")
        XCTAssertEqual(Chat(id: "4", kind: .group).displayTitle(myUserId: "me"), "Group chat")
        let many = (0..<7).map { ChatMember(userId: "u\($0)", displayName: "N\($0)") }
        XCTAssertEqual(Chat(id: "5", members: many).membersSummary(myUserId: "me"), "N0, N1, N2 +4")
    }

    func testChatSurvivesJsonRoundTrip() throws {
        let chat = Chat(id: "c", kind: .group, topic: "Đội ngũ", members: [ChatMember(userId: "u", displayName: "An", email: "an@x.io")],
                        lastMessageAt: t, lastMessagePreview: "xin chào", lastReadAt: t, isHidden: true)
        let data = try JSONEncoder().encode(chat)
        XCTAssertEqual(try JSONDecoder().decode(Chat.self, from: data), chat)
    }
}

final class GraphMapperTests: XCTestCase {
    private let t1 = Date(timeIntervalSince1970: 1_700_000_000)
    private let t2 = Date(timeIntervalSince1970: 1_700_000_500)

    func testMapsBasicFields() {
        var graph = makeGraphChat(id: "c1", topic: "Kế hoạch", type: "oneOnOne", previewAt: t1, previewText: "Chào bạn", fromId: "u2", readAt: t1)
        graph.members = [GraphConversationMember(id: "m", displayName: "An", userId: "u2", email: "an@x.io", tenantId: nil, roles: nil)]
        let chat = GraphMapper.toChat(graph)
        XCTAssertEqual(chat.kind, .oneOnOne)
        XCTAssertEqual(chat.topic, "Kế hoạch")
        XCTAssertEqual(chat.lastMessageAt, t1)
        XCTAssertEqual(chat.lastMessagePreview, "Chào bạn")
        XCTAssertEqual(chat.lastMessageFromId, "u2")
        XCTAssertEqual(chat.lastMessageFromName, "Sender")
        XCTAssertEqual(chat.members, [ChatMember(userId: "u2", displayName: "An", email: "an@x.io")])
        XCTAssertEqual(GraphMapper.toKind("meeting"), .meeting)
        XCTAssertEqual(GraphMapper.toKind("weird"), .unknown)
    }

    func testReadMarkerNeverMovesBackwards() {
        let existing = Chat(id: "c1", lastMessageAt: t2, lastReadAt: t2)
        let stale = makeGraphChat(id: "c1", previewAt: t2, readAt: t1)
        XCTAssertEqual(GraphMapper.toChat(stale, existing: existing).lastReadAt, t2)
        let newer = makeGraphChat(id: "c1", previewAt: t2, readAt: t2.addingTimeInterval(60))
        XCTAssertEqual(GraphMapper.toChat(newer, existing: existing).lastReadAt, t2.addingTimeInterval(60))
    }

    func testLastMessageNeverMovesBackwards() {
        let existing = Chat(id: "c1", members: [ChatMember(userId: "u", displayName: "Keep")], lastMessageId: "newest", lastMessageAt: t2,
                            lastMessagePreview: "newest text", lastMessageFromId: "u", lastMessageFromName: "Keep")
        let lagging = makeGraphChat(id: "c1", previewAt: t1, previewText: "old text", fromId: "other")
        let merged = GraphMapper.toChat(lagging, existing: existing)
        XCTAssertEqual(merged.lastMessageId, "newest")
        XCTAssertEqual(merged.lastMessageAt, t2)
        XCTAssertEqual(merged.lastMessagePreview, "newest text")
        XCTAssertEqual(merged.lastMessageFromId, "u")
        XCTAssertEqual(merged.members.map(\.displayName), ["Keep"], "an empty member list keeps the known members")
    }

    func testFallsBackToLastUpdatedWhenNoPreview() {
        var graph = makeGraphChat(id: "c1")
        graph.lastUpdatedDateTime = t1
        XCTAssertEqual(GraphMapper.toChat(graph).lastMessageAt, t1)
    }

    func testDeletedPreview() {
        var graph = makeGraphChat(id: "c1", previewAt: t1)
        graph.lastMessagePreview?.isDeleted = true
        XCTAssertEqual(GraphMapper.toChat(graph).lastMessagePreview, "This message has been deleted.")
    }

    func testPlainTextFromHtml() {
        let html = "<p>Xin&nbsp;chào <b>cả nhà</b> &amp; &lt;mọi người&gt;</p><div>Dòng 2<br>Dòng 3 &#128512; &#x41;</div><attachment id=\"1\"></attachment>"
        XCTAssertEqual(
            GraphMapper.toPlainText(html, contentType: "html"),
            "Xin chào cả nhà & <mọi người> Dòng 2 Dòng 3 \u{1F600} A")
        XCTAssertEqual(GraphMapper.toPlainText("a < b  and c", contentType: "html"), "a < b and c")
        XCTAssertEqual(GraphMapper.toPlainText("  plain \n text ", contentType: "text"), "plain text")
        XCTAssertEqual(GraphMapper.toPlainText(nil, contentType: "html"), "")
    }

    func testLongPreviewIsTruncated() {
        let long = String(repeating: "a", count: 300)
        let graph = makeGraphChat(id: "c1", previewAt: t1, previewText: long)
        let preview = GraphMapper.toChat(graph).lastMessagePreview ?? ""
        XCTAssertEqual(preview.count, 161)
        XCTAssertTrue(preview.hasSuffix("\u{2026}"))
    }

    func testPersonMapping() {
        let person = GraphMapper.toPerson(GraphUser(id: "u", displayName: nil, mail: nil, userPrincipalName: "upn@x.io"))
        XCTAssertEqual(person.displayName, "upn@x.io")
    }
}
