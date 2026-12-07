import Foundation
import TFCore

/// Strongly typed Microsoft Graph v1.0 client (port of GraphClient.cs). Every endpoint is documented in GRAPH_API_MATRIX.md.
///
/// Pipeline per request: auth (token for the Graph host only, one retry on 401) -> retry (429 / 5xx with Retry-After or backoff) ->
/// transport. Redirects are never followed by the transport; `getData` follows them by hand (https only, never carrying the token off Graph).
/// Nothing in this type logs tokens, URLs with queries, or message content.
public final class GraphClient: Sendable {
    public static let baseURLString = "https://graph.microsoft.com/v1.0/"
    public static let maxPageSize = 50
    public static let maxContentRedirects = 3
    public static let graphHost = "graph.microsoft.com"

    public typealias Sleep = @Sendable (TimeInterval) async throws -> Void

    /// Sleeps for real. Tests inject a recording fake instead.
    public static let systemSleep: Sleep = { seconds in
        let nanoseconds = UInt64(max(0, seconds) * 1_000_000_000)
        try await Task.sleep(nanoseconds: nanoseconds)
    }

    private let transport: HTTPTransport
    private let tokens: AccessTokenProvider
    private let retryPolicy: RetryPolicy
    private let sleep: Sleep
    private let clock: TFClock
    private let random: @Sendable () -> Double
    private let onThrottled: (@Sendable (TimeInterval) -> Void)?

    public init(
        transport: HTTPTransport,
        tokens: AccessTokenProvider,
        retryPolicy: RetryPolicy = RetryPolicy(),
        sleep: @escaping Sleep = GraphClient.systemSleep,
        clock: TFClock = SystemClock(),
        random: @escaping @Sendable () -> Double = { Double.random(in: 0..<1) },
        onThrottled: (@Sendable (TimeInterval) -> Void)? = nil
    ) {
        self.transport = transport
        self.tokens = tokens
        self.retryPolicy = retryPolicy
        self.sleep = sleep
        self.clock = clock
        self.random = random
        self.onThrottled = onThrottled
    }

    // MARK: Typed calls

    /// GET /me - User.Read.
    public func getMe() async throws -> GraphUser {
        try await getJSON("me?$select=id,displayName,mail,userPrincipalName,jobTitle", as: GraphUser.self)
    }

    /// GET /me/chats?$expand=members,lastMessagePreview&$orderby=lastMessagePreview/createdDateTime desc - Chat.ReadBasic / Chat.ReadWrite.
    /// `$top` is at most 50; the members expansion returns at most 25 members per chat. Pass Graph's `@odata.nextLink` to continue.
    public func listChats(nextLink: String? = nil, top: Int = GraphClient.maxPageSize) async throws -> GraphPage<GraphChat> {
        let clamped = min(max(top, 1), GraphClient.maxPageSize)
        let path = nextLink
            ?? "me/chats?$expand=members,lastMessagePreview&$orderby=lastMessagePreview/createdDateTime%20desc&$top=\(clamped)"
        let page = try await getJSON(path, as: GraphCollection<GraphChat>.self)
        return GraphPage(items: page.value, nextLink: page.nextLink)
    }

    /// GETs Graph content that may answer with a redirect to a pre-authenticated storage URL. Redirects are followed by hand
    /// (https only, no credentials in the URL, at most `maxContentRedirects`); the token is only sent to graph.microsoft.com.
    public func getData(_ pathOrUrl: String, maxBytes: Int) async throws -> (data: Data, contentType: String?) {
        try await fetchContent(from: Self.resolveURL(pathOrUrl), maxBytes: maxBytes)
    }

    /// Downloads an image (or other content) from any https URL without credentials in it. Graph URLs carry the user's token (and
    /// only those, hop by hop); every other host is contacted anonymously. Used for inline message images.
    public func getContent(url: URL, maxBytes: Int) async throws -> (data: Data, contentType: String?) {
        guard url.scheme?.lowercased() == "https", url.user == nil, url.password == nil, url.host != nil else {
            throw GraphServiceError(statusCode: 400, code: "invalidUrl", message: "Only https URLs without credentials can be downloaded.")
        }
        return try await fetchContent(from: url, maxBytes: maxBytes)
    }

    private func fetchContent(from start: URL, maxBytes: Int) async throws -> (data: Data, contentType: String?) {
        var target = start
        for _ in 0...Self.maxContentRedirects {
            let response = try await execute(makeRequest(url: target, accept: "*/*"))
            if [301, 302, 307, 308].contains(response.status) {
                guard let location = response.headers["location"],
                      let next = URL(string: location, relativeTo: target)?.absoluteURL,
                      next.scheme?.lowercased() == "https",
                      next.user == nil, next.password == nil else {
                    throw GraphServiceError(statusCode: 502, code: "invalidRedirect", message: "The file redirect was not a safe https URL.", requestId: Self.requestId(response))
                }
                target = next
                continue
            }

            try Self.ensureSuccess(response)
            if response.body.count > maxBytes {
                throw GraphServiceError(statusCode: 413, code: "contentTooLarge", message: "Content exceeds the allowed size.", requestId: Self.requestId(response))
            }
            let type = response.headers["content-type"]?
                .split(separator: ";").first.map { $0.trimmingCharacters(in: .whitespaces) }
            return (response.body, type)
        }

        throw GraphServiceError(statusCode: 502, code: "tooManyRedirects", message: "The file redirected too many times.")
    }

    // MARK: URL policy

    /// True for https://graph.microsoft.com/... on the default port without credentials: the only URLs that may carry the token.
    public static func isGraphURL(_ url: URL) -> Bool {
        guard url.scheme?.lowercased() == "https", url.host?.lowercased() == graphHost else { return false }
        if let port = url.port, port != 443 { return false }
        if url.user != nil || url.password != nil { return false }
        return true
    }

    /// Relative paths resolve against v1.0; absolute links (nextLink) must be Graph URLs, which prevents token leakage.
    static func resolveURL(_ pathOrLink: String) throws -> URL {
        let lower = pathOrLink.lowercased()
        if lower.hasPrefix("https://") || lower.hasPrefix("http://") {
            guard let url = URL(string: pathOrLink), isGraphURL(url) else {
                throw GraphServiceError(statusCode: 400, code: "invalidNextLink", message: "Pagination link does not point to Microsoft Graph.")
            }
            return url
        }

        var path = pathOrLink
        while path.hasPrefix("/") {
            path.removeFirst()
        }
        guard let url = URL(string: baseURLString + path) else {
            throw GraphServiceError(statusCode: 400, code: "invalidUrl", message: "The request URL is not valid.")
        }
        return url
    }

    // MARK: Pipeline

    func makeRequest(url: URL, method: String = "GET", accept: String = "application/json", body: Data? = nil) -> HTTPRequest {
        var headers = ["Accept": accept, "User-Agent": "TeamsFast-iOS/0.1"]
        if body != nil {
            headers["Content-Type"] = "application/json; charset=utf-8"
        }
        return HTTPRequest(url: url, method: method, headers: headers, body: body)
    }

    func getJSON<T: Decodable>(_ path: String, as type: T.Type, headers: [String: String] = [:]) async throws -> T {
        let url = try Self.resolveURL(path)
        var request = makeRequest(url: url)
        for (name, value) in headers {
            request.setHeader(name, value)
        }
        let response = try await execute(request)
        try Self.ensureSuccess(response)
        do {
            return try GraphJSON.makeDecoder().decode(type, from: response.body)
        } catch {
            // The decoding error is deliberately not propagated: it may quote parts of the payload.
            throw GraphServiceError(
                statusCode: response.status, code: "invalidResponse",
                message: "Microsoft Graph returned a response the app could not read.", requestId: Self.requestId(response))
        }
    }

    /// Auth layer: attaches the bearer token to Graph URLs only, and handles 401 / claims challenges.
    func execute(_ request: HTTPRequest) async throws -> HTTPResponse {
        var req = request
        guard Self.isGraphURL(req.url) else {
            // Never send the user's token to any other host.
            req.removeHeader("Authorization")
            return try await sendWithRetry(req)
        }

        let firstToken = try await tokens.accessToken(claims: nil, forceRefresh: false)
        req.setHeader("Authorization", "Bearer \(firstToken)")
        let first = try await sendWithRetry(req)
        guard first.status == 401 else { return first }

        // With claims: the provider tries silent acquisition with the claims and throws AuthenticationRequiredError when the user is
        // needed. Without claims: exactly one forced refresh.
        let claims = Self.extractClaims(first.headers["www-authenticate"])
        let secondToken = try await tokens.accessToken(claims: claims, forceRefresh: claims == nil)
        req.setHeader("Authorization", "Bearer \(secondToken)")
        let second = try await sendWithRetry(req)
        if second.status == 401 {
            let claims2 = Self.extractClaims(second.headers["www-authenticate"]) ?? claims
            throw AuthenticationRequiredError(claims: claims2, message: "Microsoft Graph rejected the access token.")
        }
        return second
    }

    /// Retry layer: transient statuses and (GET only) network errors, with Retry-After or exponential backoff.
    private func sendWithRetry(_ request: HTTPRequest) async throws -> HTTPResponse {
        var attempt = 0
        while true {
            try Task.checkCancellation()
            let response: HTTPResponse
            do {
                response = try await transport.send(request)
            } catch {
                if error is CancellationError || (error as? URLError)?.code == .cancelled {
                    throw error
                }
                if request.method.uppercased() == "GET", error is URLError, attempt + 1 < retryPolicy.maxAttempts {
                    try await sleep(retryPolicy.computeBackoff(attempt: attempt, randomUnit: random()))
                    attempt += 1
                    continue
                }
                throw error
            }

            if attempt + 1 >= retryPolicy.maxAttempts || !RetryPolicy.isSafeToRetry(method: request.method, status: response.status) {
                return response
            }

            let delay = retryPolicy.retryAfter(headers: response.headers, now: clock.now)
                ?? retryPolicy.computeBackoff(attempt: attempt, randomUnit: random())
            if response.status == 429 {
                onThrottled?(delay)
            }
            try await sleep(delay)
            attempt += 1
        }
    }

    // MARK: Helpers

    static func requestId(_ response: HTTPResponse) -> String? {
        response.headers["request-id"]
    }

    static func ensureSuccess(_ response: HTTPResponse) throws {
        if (200..<300).contains(response.status) {
            return
        }

        var code: String?
        var message = "Microsoft Graph returned \(response.status)."
        if !response.body.isEmpty, response.body.count <= 64 * 1024,
           let envelope = try? JSONDecoder().decode(GraphErrorEnvelope.self, from: response.body) {
            code = envelope.error?.code
            if let text = envelope.error?.message, !text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                message = text
            }
        }

        let retryAfter = response.headers["retry-after"].flatMap { Double($0.trimmingCharacters(in: .whitespaces)) }
        throw GraphServiceError(statusCode: response.status, code: code, message: message, requestId: requestId(response), retryAfter: retryAfter)
    }

    /// Extracts and base64url-decodes the `claims` parameter of a Bearer challenge (CAE / Conditional Access).
    public static func extractClaims(_ wwwAuthenticate: String?) -> String? {
        guard let header = wwwAuthenticate, header.range(of: "bearer", options: .caseInsensitive) != nil else { return nil }
        let marker = "claims=\""
        var searchStart = header.startIndex
        while let range = header.range(of: marker, options: .caseInsensitive, range: searchStart..<header.endIndex) {
            // Must be a parameter of its own, not the tail of e.g. "insufficient_claims=".
            var isOwnParameter = true
            if range.lowerBound > header.startIndex {
                let previous = header[header.index(before: range.lowerBound)]
                isOwnParameter = !(previous.isLetter || previous.isNumber || previous == "_")
            }

            if isOwnParameter {
                guard let close = header[range.upperBound...].firstIndex(of: "\"") else { return nil }
                let raw = String(header[range.upperBound..<close])
                if raw.isEmpty { return nil }
                return decodeClaims(raw)
            }
            searchStart = range.upperBound
        }
        return nil
    }

    private static func decodeClaims(_ raw: String) -> String? {
        var base64 = raw.replacingOccurrences(of: "-", with: "+").replacingOccurrences(of: "_", with: "/")
        let remainder = base64.count % 4
        if remainder != 0 {
            base64 += String(repeating: "=", count: 4 - remainder)
        }
        if let data = Data(base64Encoded: base64), let text = String(data: data, encoding: .utf8) {
            return text
        }
        return raw.trimmingCharacters(in: .whitespaces).hasPrefix("{") ? raw : nil
    }
}
