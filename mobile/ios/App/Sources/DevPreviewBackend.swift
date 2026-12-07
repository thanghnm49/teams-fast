import Foundation

#if DEBUG
import TFCore
import TFGraph
#if canImport(UIKit)
import UIKit
#endif

// DEVELOPMENT PREVIEW ONLY (Debug builds). The message half of the synthetic Graph: a small in-memory "server" with generated history,
// the commands the app sends (send, edit, soft delete, reactions, mark read, create chat), people search, presence, hosted images and,
// with `-devIncoming N`, a new message from another person every N seconds in the first chat. It is never real Teams data.

struct SynthReaction {
    var type: String
    var userId: String
    var reactionName: String?
    var contentUrl: String?
}

struct SynthMention {
    var id: Int
    var text: String
    var userId: String
}

struct SynthMessage {
    var id: String
    var created: Date
    var modified: Date
    var edited: Date?
    var deleted: Date?
    var fromId: String
    var fromName: String
    var html: String
    var mentions: [SynthMention] = []
    var reactions: [SynthReaction] = []
}

final class SyntheticBackend: @unchecked Sendable {
    static let chatCount = 30
    static let firstPageSize = 20
    static let longChatMessages = 400
    static let mediumChatMessages = 60
    static let otherChatMessages = 24
    static let guestId = "00000000-0000-0000-0000-0000000000f1"
    static let guestName = "Lê Thị Khách (synthetic)"
    static let myName = "Nguyễn Văn An (synthetic)"
    static let firstChatId = chatId(0)

    static let people = [
        "Nguyễn Văn An", "Trần Thị Bình", "Lê Hoàng Cường", "Phạm Minh Đức", "Hoàng Thu Hà", "Vũ Quốc Huy", "Đặng Ngọc Lan",
        "Bùi Anh Khoa", "Đỗ Thanh Mai", "Ngô Gia Phúc", "Dương Tuấn Kiệt", "Lý Mỹ Linh", "Phan Đình Nam", "Trịnh Hải Yến",
        "Đinh Công Sơn", "Mai Thùy Dung", "Cao Bảo Châu", "Tạ Quang Vinh", "Hồ Diễm My", "Lương Thế Anh",
    ]

    static let topics = [
        "Dự án Alpha", "Họp tuần – Nhóm Kinh doanh", "Kế hoạch quý 4", "Hỗ trợ khách hàng", "Thiết kế giao diện", "Ăn trưa thứ Sáu",
        "Báo cáo tháng", "Tuyển dụng", "Ra mắt sản phẩm", "Chuyện phiếm",
    ]

    static let previews = [
        "Mình đã gửi file báo cáo rồi nhé", "Ok bạn, chiều nay họp lúc 3h nha", "Cảm ơn anh, em sẽ kiểm tra ngay",
        "Chị xem giúp em phần ngân sách với", "Đã xong, mọi người review giúp mình", "Hẹn mọi người ngày mai 9h sáng",
        "Tuyệt vời! Cảm ơn cả nhóm", "Em chưa nhận được email, anh gửi lại được không?",
    ]

    static func chatId(_ index: Int) -> String { "19:synthetic-chat-\(index)@unq.gbl.spaces" }

    static func userId(_ index: Int) -> String { String(format: "00000000-0000-0000-0000-%012d", index + 1) }

    /// The index of a generated chat id, or nil (a chat created in this run, or an unknown id).
    static func chatIndex(_ id: String) -> Int? {
        guard id.hasPrefix("19:synthetic-chat-"), let at = id.firstIndex(of: "@") else { return nil }
        let number = id[id.index(id.startIndex, offsetBy: "19:synthetic-chat-".count)..<at]
        return Int(number)
    }

    let baseTime: Date
    let incomingInterval: Int
    private let started = Date()
    private let lock = NSLock()
    private var history: [String: [SynthMessage]] = [:]
    private var readAt: [String: Date] = [:]
    private var createdChats: [String: [(id: String, name: String)]] = [:]
    private var incomingCount = 0
    private var counter = 0

    init(baseTime: Date, incomingInterval: Int) {
        self.baseTime = baseTime
        self.incomingInterval = incomingInterval
    }

    // MARK: People

    func userName(_ id: String) -> String? {
        if id.lowercased() == DevPreview.myId.lowercased() { return Self.myName }
        if id.lowercased() == Self.guestId { return Self.guestName }
        for index in Self.people.indices where Self.userId(index) == id.lowercased() {
            return Self.people[index]
        }
        return nil
    }

    /// The other members of a generated chat (the same rule the chat list always used).
    static func others(ofChat index: Int) -> [(id: String, name: String)] {
        if index >= firstPageSize {
            return (0..<3).map { k in
                let p = (index * 3 + k) % people.count
                return (userId(p), people[p])
            }
        }
        return [(userId(index), people[index % people.count])]
    }

    private func memberList(ofChat id: String) -> [(id: String, name: String)] {
        if let index = Self.chatIndex(id) { return Self.others(ofChat: index) }
        return createdChats[id] ?? []
    }

    // MARK: Generated history

    private func lastAt(_ index: Int) -> Date {
        ChatMessage.round(baseTime.addingTimeInterval(-Double(index) * 37 * 60 - 120))
    }

    private func lastSenderIsMe(_ index: Int) -> Bool { index % 5 == 0 }

    private func messages(for chatId: String) -> [SynthMessage] {
        if let existing = history[chatId] { return existing }
        guard let index = Self.chatIndex(chatId) else {
            history[chatId] = []
            return []
        }
        let count = index == 0 ? Self.longChatMessages : (index == 1 ? Self.mediumChatMessages : Self.otherChatMessages)
        let others = Self.others(ofChat: index)
        let newest = lastAt(index)
        var list: [SynthMessage] = []
        list.reserveCapacity(count)
        for k in 0..<count {
            let created = ChatMessage.round(newest.addingTimeInterval(-Double(count - 1 - k) * 180))
            let isLast = k == count - 1
            let mine = isLast ? lastSenderIsMe(index) : [1, 3, 4].contains(k % 7)
            let other = others[(k / 7 + k) % others.count]
            let from = mine ? (id: DevPreview.myId, name: Self.myName) : other
            var message = SynthMessage(
                id: String(Int(created.timeIntervalSince1970 * 1000)), created: created, modified: created,
                fromId: from.id, fromName: from.name, html: "")
            fill(&message, k: k, chatId: chatId, other: others[0], isLast: isLast, index: index)
            list.append(message)
        }
        history[chatId] = list
        return list
    }

    /// Body, reactions and flags of generated message `k`: Vietnamese text, code, images with and without a size, mentions, lists,
    /// quotes, links (one unsafe), tables, emoji, edited and deleted messages, standard and custom reactions.
    private func fill(_ m: inout SynthMessage, k: Int, chatId: String, other: (id: String, name: String), isLast: Bool, index: Int) {
        let hosted = "https://graph.microsoft.com/v1.0/chats/\(chatId)/messages/\(m.id)/hostedContents/h\(k)/$value"
        let preview = Self.previews[(index + k) % Self.previews.count]
        switch isLast ? 99 : k % 14 {
        case 0: m.html = "<p>Chào cả nhà 👋 hôm nay mình review PR lúc 3h nhé</p>"
        case 1:
            m.html = "<p>Kết quả build:</p><pre>dotnet test --filter Category=Sync\n  Passed: 66, Failed: 0, Skipped: 0\nBuild succeeded in 00:00:41.38</pre>"
        case 2:
            m.html = "<p><at id=\"0\">\(other.name)</at> ơi, bạn xem giúp phần ngân sách nhé</p>"
            m.mentions = [SynthMention(id: 0, text: other.name, userId: other.id)]
        case 3: m.html = "<p>Ảnh chụp màn hình (markup không có kích thước)</p><img src=\"\(hosted)\" alt=\"ảnh không kích thước\">"
        case 4: m.html = "<p>Ảnh có kích thước trong markup</p><img src=\"\(hosted)\" width=\"480\" height=\"300\" alt=\"ảnh 480x300\">"
        case 5: m.html = "<p>Kế hoạch:</p><ul><li>Rollback canary</li><li>Chạy lại migration</li><li><b>Báo on-call</b></li></ul>"
        case 6:
            m.html = "<blockquote><strong>\(other.name)</strong><br>Chiều nay họp lúc 3h nha</blockquote><p>Ok bạn, mình sẽ có mặt.</p>"
        case 7:
            m.html = "<p>Tài liệu: <a href=\"https://learn.microsoft.com/graph/api/chat-list-messages\">List chat messages</a>, "
                + "https://example.com/docs/tiếng-việt và <a href=\"javascript:alert(1)\">liên kết không an toàn</a></p>"
        case 8: m.html = "<p><i>Ước tính</i>: <s>2 ngày</s> <b>1 ngày</b> <u>gạch chân</u> <code>let x = 1</code></p>"
        case 9: m.html = "<p>Ăn trưa không? 🍜🥢 <emoji alt=\"😀\" id=\"smile\"></emoji></p>"
        case 10:
            m.html = "<p>Số liệu:</p><table><tr><td>Lần</td><td>p50</td><td>p95</td></tr><tr><td>1</td><td>0.74</td><td>5.49</td></tr></table>"
        case 11:
            m.html = "<p>\(preview). Đoạn này đủ dài để xuống dòng nhiều lần và kiểm tra việc bubble co giãn theo chiều rộng màn hình, "
                + "kể cả khi bật cỡ chữ lớn (Dynamic Type) trong phần Cài đặt trợ năng.</p>"
        case 12:
            m.html = "<p>Đã sửa: \(preview)</p>"
            m.edited = m.created.addingTimeInterval(240)
            m.modified = m.edited ?? m.created
        case 13:
            m.html = ""
            m.deleted = m.created.addingTimeInterval(300)
            m.modified = m.deleted ?? m.created
        default: m.html = "<p>\(Self.previews[index % Self.previews.count])</p>"
        }

        if m.deleted != nil { return }
        let me = DevPreview.myId
        if k % 5 == 0 {
            m.reactions.append(SynthReaction(type: "\u{1F44D}", userId: me))
            m.reactions.append(SynthReaction(type: "\u{1F44D}", userId: other.id))
        }
        if k % 9 == 0 {
            m.reactions.append(SynthReaction(type: "\u{2764}\u{FE0F}", userId: Self.guestId))
            m.reactions.append(SynthReaction(type: "\u{2764}", userId: other.id))
        }
        if k % 11 == 0 {
            m.reactions.append(SynthReaction(
                type: "custom", userId: other.id, reactionName: "party_parrot",
                contentUrl: "https://graph.microsoft.com/v1.0/chats/\(chatId)/messages/\(m.id)/reactions/party_parrot"))
        }
        if k % 13 == 0 {
            m.reactions.append(contentsOf: (0..<3).map { SynthReaction(type: "\u{1F602}", userId: Self.userId(($0 + k) % Self.people.count)) })
        }
    }

    /// With `-devIncoming N`: one message from another person every N seconds in the first chat, since the app started.
    private func addIncoming(for chatId: String) {
        guard incomingInterval > 0, chatId == Self.firstChatId else { return }
        _ = messages(for: chatId)
        let due = min(200, Int(Date().timeIntervalSince(started) / Double(incomingInterval)))
        let sender = Self.others(ofChat: 0)[0]
        while incomingCount < due {
            incomingCount += 1
            let k = incomingCount
            let created = ChatMessage.round(started.addingTimeInterval(Double(k * incomingInterval)))
            let id = String(Int(created.timeIntervalSince1970 * 1000))
            let hosted = "https://graph.microsoft.com/v1.0/chats/\(chatId)/messages/\(id)/hostedContents/i\(k)/$value"
            let html: String
            switch k % 4 {
            case 1: html = "<p>Ảnh \(k) (không có kích thước trong markup)</p><img src=\"\(hosted)\" alt=\"ảnh đến \(k)\">"
            case 2: html = "<p>Tin nhắn \(k): thử lệnh này</p><pre>dotnet test --filter Category=Sync --no-build\n  Passed: \(60 + k)</pre>"
            case 3: html = "<p>Tin nhắn \(k) từ người khác, đủ dài để xuống dòng và kiểm tra chiều cao hàng không bị nhảy khi danh sách đang cuộn.</p>"
            default: html = "<p>Tin nhắn \(k) từ người khác</p>"
            }
            var message = SynthMessage(id: id, created: created, modified: created, fromId: sender.id, fromName: sender.name, html: html)
            if k % 3 == 0 { message.reactions = [SynthReaction(type: "\u{1F44D}", userId: Self.guestId)] }
            history[chatId, default: []].append(message)
        }
    }

    // MARK: Requests

    func handle(_ request: HTTPRequest) -> HTTPResponse? {
        lock.lock()
        defer { lock.unlock() }

        let parts = request.url.path.split(separator: "/").map(String.init)
        guard parts.count >= 2, parts[0] == "v1.0" else { return nil }
        let method = request.method.uppercased()
        let query = Self.queryItems(request.url)

        switch parts[1] {
        case "me" where parts.count == 3 && parts[2] == "chats":
            return chatList(query: query, url: request.url)
        case "chats":
            return chatsRoute(parts, method: method, request: request, query: query)
        case "users":
            if parts.count == 2 { return searchUsers(query) }
            if parts.count == 3 && method == "GET" { return userResponse(parts[2]) }
            if parts.count == 8, parts[3] == "chats", parts[5] == "messages", parts[7] == "softDelete", method == "POST" {
                return mutate(chatId: parts[4], messageId: parts[6]) { message in
                    let now = ChatMessage.round(Date())
                    message.deleted = now
                    message.modified = now
                    message.html = ""
                    message.reactions = []
                }
            }
        case "communications" where parts.count == 3 && parts[2] == "getPresencesByUserId":
            return presences(request.body)
        default:
            break
        }
        return nil
    }

    private func chatsRoute(_ parts: [String], method: String, request: HTTPRequest, query: [String: String]) -> HTTPResponse? {
        if parts.count == 2 {
            return method == "POST" ? createChat(request.body) : nil
        }
        let chatId = parts[2]
        if parts.count == 3 {
            guard method == "GET" else { return nil }
            if let json = chatJSON(chatId) { return Self.json(json) }
            return Self.error(404, "NotFound")
        }
        if parts.count == 4, parts[3] == "markChatReadForUser", method == "POST" {
            addIncoming(for: chatId)
            readAt[chatId] = max(messages(for: chatId).map(\.created).max() ?? Date.distantPast, ChatMessage.round(Date()))
            return HTTPResponse(status: 204)
        }
        guard parts.count >= 4, parts[3] == "messages" else { return nil }

        if parts.count == 4 {
            switch method {
            case "GET": return listMessages(chatId: chatId, query: query, url: request.url)
            case "POST": return sendMessage(chatId: chatId, body: request.body)
            default: return nil
            }
        }
        let messageId = parts[4]
        if parts.count == 5 {
            switch method {
            case "GET":
                addIncoming(for: chatId)
                if let message = messages(for: chatId).first(where: { $0.id == messageId }) { return Self.json(messageJSON(message, chatId: chatId)) }
                return Self.error(404, "NotFound")
            case "PATCH": return editMessage(chatId: chatId, messageId: messageId, body: request.body)
            default: return nil
            }
        }
        if parts.count == 6, method == "POST", parts[5] == "setReaction" || parts[5] == "unsetReaction" {
            let type = (Self.object(request.body)?["reactionType"] as? String) ?? ""
            let set = parts[5] == "setReaction"
            return mutate(chatId: chatId, messageId: messageId) { message in
                let same: (SynthReaction) -> Bool = { r in
                    r.userId.lowercased() == DevPreview.myId.lowercased()
                        && ReactionKeys.same(r.type, type) && r.type.lowercased() != "custom"
                }
                message.reactions.removeAll(where: same)
                if set { message.reactions.append(SynthReaction(type: type, userId: DevPreview.myId)) }
                message.modified = ChatMessage.round(Date())
            }
        }
        if parts.count == 8, parts[5] == "hostedContents", parts[7] == "$value", method == "GET" {
            return HTTPResponse(status: 200, headers: ["Content-Type": "image/png"], body: Self.samplePNG)
        }
        return nil
    }

    // MARK: Chats

    private func chatList(query: [String: String], url: URL) -> HTTPResponse {
        let secondPage = query["$skiptoken"] != nil
        let range = secondPage ? Self.firstPageSize..<Self.chatCount : 0..<Self.firstPageSize
        var body: [String: Any] = ["value": range.compactMap { chatJSON(Self.chatId($0)) }]
        if !secondPage {
            body["@odata.nextLink"] = "https://graph.microsoft.com/v1.0/me/chats?$skiptoken=2"
        }
        return Self.json(body)
    }

    private func chatJSON(_ chatId: String) -> [String: Any]? {
        addIncoming(for: chatId)
        let others = memberList(ofChat: chatId)
        let index = Self.chatIndex(chatId)
        if index == nil && createdChats[chatId] == nil { return nil }

        let isGroup = (index.map { $0 >= Self.firstPageSize }) ?? (others.count > 1)
        var members: [[String: Any]] = [[
            "id": "m-me", "displayName": Self.myName, "userId": DevPreview.myId, "email": "an.nguyen@contoso.example",
        ]]
        for (k, other) in others.enumerated() {
            members.append(["id": "m-\(chatId)-\(k)", "displayName": other.name, "userId": other.id, "email": NSNull()])
        }

        let list = messages(for: chatId)
        let newest = list.max { $0.created < $1.created }
        let lastAtDate = newest?.created ?? ChatMessage.round(Date())
        let unreadByDefault = index.map { !lastSenderIsMe($0) && $0 % 3 == 0 } ?? false
        let read = readAt[chatId] ?? (unreadByDefault ? lastAtDate.addingTimeInterval(-3600) : lastAtDate)

        var json: [String: Any] = [
            "id": chatId,
            "chatType": isGroup ? "group" : "oneOnOne",
            "topic": (index.map { $0 >= Self.firstPageSize } ?? false) ? (Self.topics[(index! - Self.firstPageSize) % Self.topics.count] as Any) : NSNull(),
            "createdDateTime": Self.iso(lastAtDate.addingTimeInterval(-86_400)),
            "lastUpdatedDateTime": Self.iso(lastAtDate),
            "webUrl": "https://teams.microsoft.com/l/chat/synthetic",
            "viewpoint": ["isHidden": false, "lastMessageReadDateTime": Self.iso(read)],
            "members": members,
        ]
        if let newest {
            json["lastMessagePreview"] = [
                "id": newest.id,
                "createdDateTime": Self.iso(newest.created),
                "isDeleted": newest.deleted != nil,
                "messageType": "message",
                "body": ["contentType": "html", "content": newest.html],
                "from": ["user": ["id": newest.fromId, "displayName": newest.fromName, "userIdentityType": "aadUser"]],
            ] as [String: Any]
        }
        return json
    }

    private func createChat(_ body: Data?) -> HTTPResponse {
        guard let object = Self.object(body), let list = object["members"] as? [[String: Any]] else { return Self.error(400, "BadRequest") }
        var ids: [String] = []
        for member in list {
            guard let bind = member["user@odata.bind"] as? String,
                  let open = bind.range(of: "users('"), let close = bind.range(of: "')", range: open.upperBound..<bind.endIndex) else { continue }
            let id = String(bind[open.upperBound..<close.lowerBound])
            if id.lowercased() != DevPreview.myId.lowercased() { ids.append(id) }
        }
        guard !ids.isEmpty else { return Self.error(400, "BadRequest") }

        // A one-to-one chat with someone you already talk to is that chat (what Graph does).
        if ids.count == 1 {
            for index in 0..<Self.firstPageSize where Self.userId(index) == ids[0].lowercased() {
                return Self.json(chatJSON(Self.chatId(index)) ?? [:], status: 201)
            }
        }
        counter += 1
        let chatId = "19:synthetic-new-\(counter)@unq.gbl.spaces"
        createdChats[chatId] = ids.map { (id: $0, name: userName($0) ?? "Unknown user") }
        history[chatId] = []
        var json = chatJSON(chatId) ?? [:]
        if ids.count > 1, let topic = object["topic"] as? String { json["topic"] = topic }
        return Self.json(json, status: 201)
    }

    // MARK: Messages

    private func listMessages(chatId: String, query: [String: String], url: URL) -> HTTPResponse {
        addIncoming(for: chatId)
        var all = messages(for: chatId)
        let filter = query["$filter"] ?? ""
        let date = filter.split(separator: " ").last.flatMap { GraphDate.parse(String($0)) }
        let byModified = (query["$orderby"] ?? "").hasPrefix("lastModifiedDateTime")
        if filter.contains("lastModifiedDateTime gt"), let date {
            all = all.filter { $0.modified > date }
        } else if filter.contains("createdDateTime lt"), let date {
            all = all.filter { $0.created < date }
        }
        all.sort { byModified ? $0.modified > $1.modified : $0.created > $1.created }

        let skip = Int(query["$skiptoken"] ?? "") ?? 0
        let top = min(max(Int(query["$top"] ?? "") ?? 50, 1), 50)
        let page = all.dropFirst(skip).prefix(top)
        var body: [String: Any] = ["value": page.map { messageJSON($0, chatId: chatId) }]
        if skip + top < all.count, var components = URLComponents(url: url, resolvingAgainstBaseURL: false) {
            var items = (components.queryItems ?? []).filter { $0.name != "$skiptoken" }
            items.append(URLQueryItem(name: "$skiptoken", value: String(skip + top)))
            components.queryItems = items
            if let next = components.url { body["@odata.nextLink"] = next.absoluteString }
        }
        return Self.json(body)
    }

    private func sendMessage(chatId: String, body: Data?) -> HTTPResponse {
        guard let object = Self.object(body), let content = (object["body"] as? [String: Any])?["content"] as? String else {
            return Self.error(400, "BadRequest")
        }
        // Dev aid: a message containing #fail is refused, to see the failed-send state with Retry and Discard.
        if content.contains("#fail") { return Self.error(403, "Forbidden") }

        addIncoming(for: chatId)
        var list = messages(for: chatId)
        counter += 1
        let now = ChatMessage.round(Date())
        var message = SynthMessage(
            id: String(Int(now.timeIntervalSince1970 * 1000)) + String(counter), created: now, modified: now,
            fromId: DevPreview.myId, fromName: Self.myName, html: content)
        message.mentions = Self.mentions(object["mentions"])
        list.append(message)
        history[chatId] = list
        return Self.json(messageJSON(message, chatId: chatId), status: 201)
    }

    private func editMessage(chatId: String, messageId: String, body: Data?) -> HTTPResponse {
        guard let object = Self.object(body), let content = (object["body"] as? [String: Any])?["content"] as? String else {
            return Self.error(400, "BadRequest")
        }
        let mentions = Self.mentions(object["mentions"])
        return mutate(chatId: chatId, messageId: messageId) { message in
            let now = ChatMessage.round(Date())
            message.html = content
            message.mentions = mentions
            message.edited = now
            message.modified = now
        }
    }

    /// Applies a change to one message and answers 204 (what Graph does for these calls), or 404.
    private func mutate(chatId: String, messageId: String, _ change: (inout SynthMessage) -> Void) -> HTTPResponse {
        var list = messages(for: chatId)
        guard let position = list.firstIndex(where: { $0.id == messageId }) else { return Self.error(404, "NotFound") }
        change(&list[position])
        history[chatId] = list
        return HTTPResponse(status: 204)
    }

    private static func mentions(_ raw: Any?) -> [SynthMention] {
        (raw as? [[String: Any]] ?? []).compactMap { item in
            guard let id = item["id"] as? Int,
                  let user = ((item["mentioned"] as? [String: Any])?["user"] as? [String: Any]),
                  let userId = user["id"] as? String else { return nil }
            return SynthMention(id: id, text: item["mentionText"] as? String ?? "", userId: userId)
        }
    }

    private func messageJSON(_ m: SynthMessage, chatId: String) -> [String: Any] {
        [
            "id": m.id,
            "messageType": "message",
            "chatId": chatId,
            "createdDateTime": Self.iso(m.created),
            "lastModifiedDateTime": Self.iso(m.modified),
            "lastEditedDateTime": m.edited.map { Self.iso($0) } ?? NSNull(),
            "deletedDateTime": m.deleted.map { Self.iso($0) } ?? NSNull(),
            "from": ["user": ["id": m.fromId, "displayName": m.fromName, "userIdentityType": "aadUser"]],
            "body": ["contentType": "html", "content": m.html],
            "attachments": [Any](),
            "mentions": m.mentions.map { mention -> [String: Any] in
                [
                    "id": mention.id,
                    "mentionText": mention.text,
                    "mentioned": ["user": ["id": mention.userId, "displayName": mention.text, "userIdentityType": "aadUser"]],
                ]
            },
            // Graph names nobody in reactions: the app resolves the names itself.
            "reactions": m.reactions.map { reaction -> [String: Any] in
                var json: [String: Any] = [
                    "reactionType": reaction.type,
                    "createdDateTime": Self.iso(m.created.addingTimeInterval(60)),
                    "user": ["user": ["id": reaction.userId, "userIdentityType": "aadUser"]],
                ]
                if let name = reaction.reactionName { json["displayName"] = name }
                if let url = reaction.contentUrl { json["reactionContentUrl"] = url }
                return json
            },
        ]
    }

    // MARK: People and presence

    private func userResponse(_ id: String) -> HTTPResponse {
        guard let name = userName(id) else { return Self.error(404, "NotFound") }
        return Self.json(["id": id, "displayName": name])
    }

    private func searchUsers(_ query: [String: String]) -> HTTPResponse {
        let raw = query["$search"] ?? ""
        var term = ""
        if let start = raw.range(of: "\"displayName:") {
            term = String(raw[start.upperBound...].prefix(while: { $0 != "\"" }))
        }
        var all = Self.people.enumerated().map { (id: Self.userId($0.offset), name: $0.element) }
        all.append((Self.guestId, Self.guestName))
        let found = all.filter { term.isEmpty || $0.name.range(of: term, options: [.caseInsensitive, .diacriticInsensitive]) != nil }
        let value: [[String: Any]] = found.prefix(15).map { person in
            [
                "id": person.id, "displayName": person.name,
                "mail": person.name.folding(options: .diacriticInsensitive, locale: nil).lowercased().replacingOccurrences(of: " ", with: ".") + "@contoso.example",
                "jobTitle": "Synthetic person",
            ]
        }
        return Self.json(["value": value])
    }

    private func presences(_ body: Data?) -> HTTPResponse {
        let ids = (Self.object(body)?["ids"] as? [String]) ?? []
        let states = [
            ("Available", "Available"), ("Busy", "InAMeeting"), ("Away", "Away"), ("Offline", "OffWork"),
            ("DoNotDisturb", "Presenting"), ("BeRightBack", "BeRightBack"), ("AvailableIdle", "Available"),
        ]
        let value: [[String: Any]] = ids.map { id in
            let number = Int(id.suffix(12)) ?? 0
            let state = states[number % states.count]
            return ["id": id, "availability": state.0, "activity": state.1]
        }
        return Self.json(["value": value])
    }

    // MARK: Encoding

    private static let formatter: ISO8601DateFormatter = {
        let formatter = ISO8601DateFormatter()
        formatter.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        return formatter
    }()

    static func iso(_ date: Date) -> String {
        formatter.string(from: date)
    }

    private static func queryItems(_ url: URL) -> [String: String] {
        var result: [String: String] = [:]
        for item in URLComponents(url: url, resolvingAgainstBaseURL: false)?.queryItems ?? [] {
            result[item.name] = item.value ?? ""
        }
        return result
    }

    private static func object(_ data: Data?) -> [String: Any]? {
        guard let data else { return nil }
        return (try? JSONSerialization.jsonObject(with: data)) as? [String: Any]
    }

    static func json(_ object: [String: Any], status: Int = 200) -> HTTPResponse {
        let data = (try? JSONSerialization.data(withJSONObject: object)) ?? Data("{}".utf8)
        return HTTPResponse(status: status, headers: ["Content-Type": "application/json"], body: data)
    }

    static func error(_ status: Int, _ code: String) -> HTTPResponse {
        let data = Data("{\"error\":{\"code\":\"\(code)\",\"message\":\"Synthetic transport\"}}".utf8)
        return HTTPResponse(status: status, headers: ["Content-Type": "application/json"], body: data)
    }

    /// The picture behind every synthetic inline image: 480x300, so a placeholder without a size grows when it loads.
    static let samplePNG: Data = {
        #if canImport(UIKit)
        let size = CGSize(width: 480, height: 300)
        let renderer = UIGraphicsImageRenderer(size: size)
        return renderer.pngData { context in
            let colors = [UIColor.systemTeal.cgColor, UIColor.systemIndigo.cgColor] as CFArray
            if let gradient = CGGradient(colorsSpace: CGColorSpaceCreateDeviceRGB(), colors: colors, locations: [0, 1]) {
                context.cgContext.drawLinearGradient(gradient, start: .zero, end: CGPoint(x: size.width, y: size.height), options: [])
            }
            let text = "Synthetic 480x300" as NSString
            text.draw(at: CGPoint(x: 24, y: 130), withAttributes: [.font: UIFont.boldSystemFont(ofSize: 32), .foregroundColor: UIColor.white])
        }
        #else
        return Data()
        #endif
    }()
}
#endif
