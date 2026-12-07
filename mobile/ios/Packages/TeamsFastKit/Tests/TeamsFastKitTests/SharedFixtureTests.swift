import Foundation
import XCTest
@testable import TFCore

/// Runs every case of the shared vectors (sanitizer, url-policy, reaction-summary, read-mark-policy, bottom-pin-tracker).
final class SharedFixtureTests: XCTestCase {
    // MARK: sanitizer

    func testSanitizerFixtures() throws {
        let cases = try SharedFixtures.cases("sanitizer")
        XCTAssertFalse(cases.isEmpty)
        for item in cases {
            let content = item.input["content"] as? String
            let contentType = item.input["contentType"] as? String
            let document = MessageSanitizer.sanitize(content, contentType: contentType)
            let actual: [String: Any] = ["blocks": document.blocks.map(Self.json), "plainText": document.toPlainText()]
            XCTAssertEqual(SharedFixtures.canonical(actual), SharedFixtures.canonical(item.expected), "sanitizer: \(item.name)")
        }
    }

    static func json(_ block: MessageBlock) -> [String: Any] {
        switch block {
        case .paragraph(let inlines):
            return ["type": "paragraph", "inlines": inlines.map(json)]
        case .heading(let level, let inlines):
            return ["type": "heading", "level": level, "inlines": inlines.map(json)]
        case .quote(let blocks):
            return ["type": "quote", "blocks": blocks.map(json)]
        case .code(let text):
            return ["type": "code", "text": text]
        case .list(let ordered, let items):
            return ["type": "list", "ordered": ordered, "items": items.map { $0.map(json) }]
        case .table(let rows):
            return ["type": "table", "rows": rows.map { row in row.map { cell in cell.map(json) } }]
        case .rule:
            return ["type": "rule"]
        case .attachment(let id):
            return ["type": "attachment", "id": id]
        }
    }

    static func json(_ inline: MessageInline) -> [String: Any] {
        switch inline {
        case .text(let text, let style):
            return ["type": "text", "text": text, "style": style.names]
        case .link(let text, let url, let style):
            return ["type": "link", "text": text, "url": url, "style": style.names]
        case .mention(let id, let text):
            return ["type": "mention", "id": id, "text": text]
        case .lineBreak:
            return ["type": "lineBreak"]
        case .image(let image):
            return [
                "type": "image",
                "src": image.src,
                "alt": image.alt as Any? ?? NSNull(),
                "width": image.width as Any? ?? NSNull(),
                "height": image.height as Any? ?? NSNull(),
                "requiresAuthentication": image.requiresAuthentication,
            ]
        }
    }

    // MARK: url-policy

    func testUrlPolicyFixtures() throws {
        let cases = try SharedFixtures.cases("url-policy")
        XCTAssertFalse(cases.isEmpty)
        for item in cases {
            let function = item.input["function"] as? String ?? ""
            let actual: [String: Any]
            switch function {
            case "safeLink":
                let uri = UrlPolicy.safeLink(SharedFixtures.optionalString(item.input["href"]))
                actual = ["safe": uri != nil, "uri": uri?.absoluteString as Any? ?? NSNull()]
            case "imageSource":
                let result = UrlPolicy.imageSource(SharedFixtures.optionalString(item.input["src"]))
                actual = [
                    "ok": result != nil,
                    "uri": result?.uri.absoluteString as Any? ?? NSNull(),
                    "requiresAuthentication": result?.requiresAuthentication ?? false,
                ]
            case "findUrls":
                let matches = UrlPolicy.findUrls(item.input["text"] as? String ?? "")
                actual = ["matches": matches.map { ["index": $0.index, "text": $0.text, "uri": $0.uri.absoluteString] as [String: Any] }]
            case "sanitizeFileName":
                actual = ["result": UrlPolicy.sanitizeFileName(SharedFixtures.optionalString(item.input["name"]))]
            default:
                XCTFail("url-policy: unknown function \(function) in \(item.name)")
                continue
            }
            XCTAssertEqual(SharedFixtures.canonical(actual), SharedFixtures.canonical(item.expected), "url-policy: \(item.name)")
        }
    }

    // MARK: reaction-summary

    func testReactionSummaryFixtures() throws {
        let cases = try SharedFixtures.cases("reaction-summary")
        XCTAssertFalse(cases.isEmpty)
        for item in cases {
            let myUserId = SharedFixtures.optionalString(item.input["myUserId"])
            let directory = PeopleDirectory()
            for person in item.input["people"] as? [[String: Any]] ?? [] {
                directory.add(person["id"] as? String, person["name"] as? String)
            }
            let reactions: [MessageReaction] = (item.input["reactions"] as? [[String: Any]] ?? []).map { raw in
                MessageReaction(
                    reactionType: raw["reactionType"] as? String ?? "",
                    userId: SharedFixtures.optionalString(raw["userId"]),
                    displayName: SharedFixtures.optionalString(raw["displayName"]),
                    createdAt: nil,
                    reactionName: SharedFixtures.optionalString(raw["reactionName"]),
                    contentUrl: SharedFixtures.optionalString(raw["contentUrl"]))
            }

            let chips = ReactionSummary.build(reactions, myUserId: myUserId, people: directory)
            let actual: [String: Any] = [
                "chips": chips.map { chip -> [String: Any] in
                    [
                        "key": chip.key,
                        "emoji": chip.emoji,
                        "reactionType": chip.reactionType,
                        "count": chip.count,
                        "isMine": chip.isMine,
                        "isCustom": chip.isCustom,
                        "contentUrl": chip.contentUrl as Any? ?? NSNull(),
                        "names": chip.names,
                        "tooltip": chip.tooltip,
                        "accessibleName": chip.accessibleName,
                    ]
                },
                "unresolvedUserIds": ReactionSummary.unresolvedUserIds(reactions, myUserId: myUserId, people: directory),
            ]
            XCTAssertEqual(SharedFixtures.canonical(actual), SharedFixtures.canonical(item.expected), "reaction-summary: \(item.name)")
        }
    }

    // MARK: read-mark-policy

    func testReadMarkPolicyFixtures() throws {
        let cases = try SharedFixtures.cases("read-mark-policy")
        XCTAssertFalse(cases.isEmpty)
        var truthRows = 0
        for item in cases {
            if item.input["query"] as? String == "debounceMilliseconds" {
                XCTAssertEqual(item.expected["value"] as? Int, ReadMarkPolicy.debounceMilliseconds, item.name)
                XCTAssertEqual(ReadMarkPolicy.debounce * 1000, Double(ReadMarkPolicy.debounceMilliseconds))
                continue
            }
            truthRows += 1
            let result = ReadMarkPolicy.shouldMarkRead(
                windowForeground: item.input["windowForeground"] as? Bool ?? false,
                pinnedToBottom: item.input["pinnedToBottom"] as? Bool ?? false,
                hasUnseenFromOthers: item.input["hasUnseenFromOthers"] as? Bool ?? false)
            XCTAssertEqual(result, item.expected["shouldMarkRead"] as? Bool, "read-mark-policy: \(item.name)")
        }
        XCTAssertEqual(truthRows, 8)
    }

    // MARK: bottom-pin-tracker

    func testBottomPinTrackerFixtures() throws {
        let cases = try SharedFixtures.cases("bottom-pin-tracker")
        XCTAssertFalse(cases.isEmpty)
        for item in cases {
            XCTAssertEqual(item.input["bottomTolerance"] as? Double, BottomPinTracker.bottomTolerance, item.name)
            var tracker = BottomPinTracker()
            XCTAssertEqual(tracker.isPinned, item.expected["initialPinned"] as? Bool, "initial state: \(item.name)")

            let steps = item.input["steps"] as? [[String: Any]] ?? []
            var results: [[String: Any]] = []
            for step in steps {
                var action: Any = NSNull()
                var restore: Any = NSNull()
                switch step["op"] as? String ?? "" {
                case "reset":
                    tracker.reset()
                case "userScrollIntent":
                    tracker.userScrollIntent()
                case "clearUserScrollIntent":
                    tracker.clearUserScrollIntent()
                case "setDragging":
                    tracker.setDragging(step["dragging"] as? Bool ?? false)
                case "scroll":
                    action = tracker.onScroll(
                        offset: Self.number(step["offset"]), scrollableHeight: Self.number(step["scrollableHeight"]),
                        verticalChange: Self.number(step["verticalChange"]), extentChange: Self.number(step["extentChange"]),
                        viewportChange: Self.number(step["viewportChange"])).rawValue
                case "requestEnd":
                    action = tracker.requestEnd(fromMe: step["fromMe"] as? Bool ?? false).rawValue
                case "jumpToLatest":
                    action = tracker.jumpToLatest().rawValue
                case "beginAnchor":
                    tracker.beginAnchor()
                case "endAnchor":
                    restore = tracker.endAnchor(rowsAddedAbove: step["rowsAddedAbove"] as? Int ?? 0)
                default:
                    XCTFail("bottom-pin-tracker: unknown op in \(item.name)")
                }
                results.append(["action": action, "restore": restore, "isPinned": tracker.isPinned, "isAnchoring": tracker.isAnchoring])
            }

            let actual: [String: Any] = ["initialPinned": BottomPinTracker().isPinned, "afterEachStep": results]
            XCTAssertEqual(SharedFixtures.canonical(actual), SharedFixtures.canonical(item.expected), "bottom-pin-tracker: \(item.name)")
        }
    }

    private static func number(_ value: Any?) -> Double {
        (value as? NSNumber)?.doubleValue ?? 0
    }
}
