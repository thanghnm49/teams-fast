import Foundation
import XCTest
@testable import TFCore

final class OutgoingMessageBuilderTests: XCTestCase {
    func testPlainTextIsEncodedAndWrapped() {
        let message = OutgoingMessageBuilder.build("  a < b & \"c\"\nsecond line  ")
        XCTAssertEqual(message.html, "<p>a &lt; b &amp; &quot;c&quot;<br>second line</p>")
        XCTAssertTrue(message.mentions.isEmpty)
    }

    func testMentionsBecomeAtTagsWithSequentialIds() {
        let text = "Hi Lan and Minh!"
        let mentions = [
            ComposerMention(start: 11, length: 4, userId: "u2", displayName: "Minh"),
            ComposerMention(start: 3, length: 3, userId: "u1", displayName: "Lan"),
        ]
        let message = OutgoingMessageBuilder.build(text, mentions: mentions)
        XCTAssertEqual(message.html, "<p>Hi <at id=\"0\">Lan</at> and <at id=\"1\">Minh</at>!</p>")
        XCTAssertEqual(message.mentions.map(\.userId), ["u1", "u2"])
        XCTAssertEqual(message.mentions.map(\.id), [0, 1])
    }

    func testOverlappingAndOutOfRangeMentionsAreIgnored() {
        let mentions = [
            ComposerMention(start: 0, length: 5, userId: "a", displayName: "Hello"),
            ComposerMention(start: 2, length: 2, userId: "b", displayName: "ll"),
            ComposerMention(start: 40, length: 3, userId: "c", displayName: "far"),
        ]
        let message = OutgoingMessageBuilder.build("Hello world", mentions: mentions)
        XCTAssertEqual(message.mentions.map(\.userId), ["a"])
        XCTAssertEqual(message.html, "<p><at id=\"0\">Hello</at> world</p>")
    }

    func testMentionOffsetsAreUtf16AfterEmoji() {
        let text = "\u{1F600} @An xong"
        let start = (text as NSString).range(of: "@An").location
        let mention = ComposerMention(start: start, length: 3, userId: "u", displayName: "An")
        let message = OutgoingMessageBuilder.build(text, mentions: [mention])
        XCTAssertEqual(message.html, "<p>&#128512; <at id=\"0\">An</at> xong</p>")
    }

    func testUrlsBecomeLinks() {
        let message = OutgoingMessageBuilder.build("see https://contoso.com/a?x=1&y=2, ok")
        XCTAssertEqual(message.html, "<p>see <a href=\"https://contoso.com/a?x=1&amp;y=2\">https://contoso.com/a?x=1&amp;y=2</a>, ok</p>")
    }

    func testReplyQuoteComesFirstAndPreviewIsTruncated() {
        let reply = ReplyQuote(messageId: "m1", senderName: "Lan <b>", previewText: String(repeating: "x", count: 250))
        let message = OutgoingMessageBuilder.build("ok", reply: reply)
        XCTAssertTrue(message.html.hasPrefix("<blockquote><strong>Lan &lt;b&gt;</strong><br>" + String(repeating: "x", count: 200) + "\u{2026}</blockquote><p>ok</p>"))
    }

    func testBuiltHtmlSurvivesTheSanitizer() {
        let message = OutgoingMessageBuilder.build("Chào @Lan\nhttps://contoso.com", mentions: [ComposerMention(start: 5, length: 4, userId: "u", displayName: "Lan")])
        let document = MessageSanitizer.sanitize(message.html, contentType: "html")
        XCTAssertEqual(document.toPlainText(), "Chào @Lan\nhttps://contoso.com")
    }
}

final class MessageModelTests: XCTestCase {
    private let t = Date(timeIntervalSince1970: 1_700_000_000.123)

    func testRowIdKeepsTheClientIdAcrossTheServerCopy() {
        let local = ChatMessage(id: ChatMessage.localId("abc"), chatId: "c", clientId: "abc", state: .pending, createdAt: t)
        let server = ChatMessage(id: "123", chatId: "c", clientId: "abc", createdAt: t)
        XCTAssertTrue(local.isLocal)
        XCTAssertFalse(server.isLocal)
        XCTAssertEqual(local.rowId, server.rowId)
    }

    func testContentEqualsComparesAtMillisecondPrecision() {
        var a = ChatMessage(id: "1", chatId: "c", createdAt: t, bodyContent: "<p>x</p>")
        var b = a
        b.createdAt = t.addingTimeInterval(0.0000004)
        XCTAssertTrue(a.contentEquals(b))
        b.bodyContent = "<p>y</p>"
        XCTAssertFalse(a.contentEquals(b))
        b = a
        b.reactions = [MessageReaction(reactionType: "\u{1F44D}", userId: "u")]
        XCTAssertFalse(a.contentEquals(b))
        a.reactions = b.reactions
        XCTAssertTrue(a.contentEquals(b))
        XCTAssertFalse(a.contentEquals(nil))
    }

    func testJsonRoundTrip() throws {
        let message = ChatMessage(
            id: "1", chatId: "c", replyToId: "0", fromUserId: "u", fromDisplayName: "Lan", createdAt: t, lastEditedAt: t,
            bodyContent: "<p>Xin chào</p>",
            reactions: [MessageReaction(reactionType: "custom", userId: "u2", reactionName: "parrot", contentUrl: "https://x/y.png")],
            mentions: [MessageMention(id: 0, text: "Lan", userId: "u")],
            attachments: [MessageAttachment(id: "a", name: "f.pdf")])
        let data = try JSONEncoder().encode(message)
        XCTAssertEqual(try JSONDecoder().decode(ChatMessage.self, from: data), message)
    }

    func testPresenceDots() {
        XCTAssertEqual(PresenceInfo(userId: "u", availability: "Available", activity: "Available").dot, .available)
        XCTAssertEqual(PresenceInfo(userId: "u", availability: "DoNotDisturb", activity: "Presenting").dot, .busy)
        XCTAssertEqual(PresenceInfo(userId: "u", availability: "BeRightBack", activity: "x").dot, .away)
        XCTAssertEqual(PresenceInfo(userId: "u", availability: "PresenceUnknown", activity: "x").dot, .unknown)
    }
}

final class ReactionKeysTests: XCTestCase {
    func testToggleAddsAndRemovesWithoutDuplicates() {
        let now = Date(timeIntervalSince1970: 100)
        let first = ReactionKeys.toggle([], reaction: "\u{1F44D}", myUserId: "me", myName: "An", now: now)
        XCTAssertTrue(first.nowMine)
        XCTAssertEqual(first.reactions.count, 1)
        let second = ReactionKeys.toggle(first.reactions, reaction: "\u{1F44D}", myUserId: "ME", myName: "An", now: now)
        XCTAssertFalse(second.nowMine)
        XCTAssertTrue(second.reactions.isEmpty)
    }

    func testToggleTreatsVariationSelectorsAsTheSameReaction() {
        let existing = [MessageReaction(reactionType: "\u{2764}\u{FE0F}", userId: "me")]
        let result = ReactionKeys.toggle(existing, reaction: "\u{2764}", myUserId: "me", myName: nil, now: Date())
        XCTAssertFalse(result.nowMine)
        XCTAssertTrue(ReactionKeys.isMine(existing, "\u{2764}", myUserId: "me"))
    }

    func testPeopleDirectoryIsCaseInsensitiveAndKeepsTheFirstName() {
        let people = PeopleDirectory()
        XCTAssertTrue(people.add("ABC", "Lan"))
        XCTAssertFalse(people.add("abc", "Other"))
        XCTAssertEqual(people.name(for: "abc"), "Lan")
        XCTAssertTrue(people.add("abc", "Other", overwrite: true))
        XCTAssertEqual(people.name(for: "ABC"), "Other")
        XCTAssertFalse(people.add("", "x"))
        XCTAssertNil(people.name(for: nil))
    }

    func testLegacyReactionNames() {
        XCTAssertEqual(ReactionSummary.normalizeReaction("like"), "\u{1F44D}")
        XCTAssertEqual(ReactionSummary.normalizeReaction("\u{1F680}"), "\u{1F680}")
    }
}

final class SanitizerExtrasTests: XCTestCase {
    func testPreviewTextIsOneLineAndTruncated() {
        let html = "<p>Dòng một</p><p>Dòng hai</p>"
        XCTAssertEqual(MessageSanitizer.toPreviewText(html, contentType: "html"), "Dòng một Dòng hai")
        let long = String(repeating: "a", count: 300)
        XCTAssertEqual(MessageSanitizer.toPreviewText(long, contentType: "text").count, 161)
    }

    func testEntitiesAndNumericReferences() {
        XCTAssertEqual(HtmlEntities.decode("a &amp; b &#65;&#x42; &nbsp;&hellip; &unknown; &amp"), "a & b AB \u{A0}\u{2026} &unknown; &amp")
    }

    func testSafeUriNormalization() {
        XCTAssertEqual(SafeURI.parse("HTTPS://Example.COM:443/a/./b/../c?q=1#f")?.absoluteString, "https://example.com/a/c?q=1#f")
        XCTAssertEqual(SafeURI.parse("http://example.com:8080")?.absoluteString, "http://example.com:8080/")
        XCTAssertNil(SafeURI.parse("https://exa mple.com"))
        XCTAssertNil(SafeURI.parse("https://host:99999/"))
    }

    func testInlineImageSizing() {
        let fit = InlineImageSizing.fit(pixelWidth: 800, pixelHeight: 400, maxWidth: 200, maxHeight: 300)
        XCTAssertEqual(fit.width, 200)
        XCTAssertEqual(fit.height, 100)
        let placeholder = InlineImageSizing.placeholder(markupWidth: nil, markupHeight: nil, remembered: nil, maxWidth: 240, maxHeight: 300)
        XCTAssertEqual(placeholder.width, 240)
        XCTAssertEqual(placeholder.height, InlineImageSizing.defaultPlaceholderHeight)
        let remembered = InlineImageSizing.placeholder(markupWidth: nil, markupHeight: nil, remembered: (100, 50), maxWidth: 200, maxHeight: 300)
        XCTAssertEqual(remembered.height, 100)
    }
}
