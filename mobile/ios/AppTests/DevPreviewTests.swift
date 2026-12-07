#if DEBUG
import XCTest
import TFCore
import TFGraph
import TFStorage
import TFSync
@testable import TeamsFast

final class DevPreviewTests: XCTestCase {
    func testSyntheticTransportServesThirtyChatsInTwoPages() async throws {
        let client = GraphClient(transport: SyntheticTransport(), tokens: SyntheticTokens())

        let first = try await client.listChats()
        XCTAssertEqual(first.items.count, 20)
        let next = try XCTUnwrap(first.nextLink)

        let second = try await client.listChats(nextLink: next)
        XCTAssertEqual(second.items.count, 10)
        XCTAssertNil(second.nextLink)

        let me = try await client.getMe()
        XCTAssertEqual(me.id, DevPreview.myId)
    }

    func testSyncEngineOverSyntheticDataProducesTheChatList() async throws {
        let keys = InMemoryKeyStore()
        let protector = try AESGCMCacheProtector(key: keys.key(for: "preview"))
        let cache = try CacheDatabase(path: nil, protector: protector)
        let client = GraphClient(transport: SyntheticTransport(), tokens: SyntheticTokens())
        let engine = SyncEngine(source: client, cache: cache, myUserId: DevPreview.myId)

        try await engine.syncOnce()

        let chats = await engine.currentChats()
        XCTAssertEqual(chats.count, SyntheticTransport.chatCount)
        let titles = chats.map { $0.displayTitle(myUserId: DevPreview.myId) }
        XCTAssertTrue(titles.contains("Trần Thị Bình"), "1:1 chats are titled with the other person")
        XCTAssertTrue(titles.contains("Dự án Alpha"), "group chats use their topic")
        XCTAssertTrue(chats.contains { $0.isUnread(myUserId: DevPreview.myId) })
        XCTAssertTrue(chats.contains { !$0.isUnread(myUserId: DevPreview.myId) })
        XCTAssertEqual(chats.map(\.lastMessageAt), chats.map(\.lastMessageAt).sorted { ($0 ?? .distantPast) > ($1 ?? .distantPast) })
        XCTAssertEqual(try cache.loadChats().count, SyntheticTransport.chatCount, "persisted to the encrypted cache")
    }

    func testPreviewIsOptInOrFallbackWithoutConfiguration() {
        XCTAssertTrue(DevPreview.shouldUse(configIsValid: true, arguments: ["app", "-devPreview"]))
        XCTAssertFalse(DevPreview.shouldUse(configIsValid: true, arguments: ["app"]))
        XCTAssertTrue(DevPreview.shouldUse(configIsValid: false, arguments: ["app"]))
    }
}
#endif
