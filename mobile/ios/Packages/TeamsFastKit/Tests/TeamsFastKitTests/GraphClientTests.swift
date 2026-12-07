import Foundation
import XCTest
@testable import TFGraph
import TFCore

final class GraphClientTests: XCTestCase {
    private let meJSON = #"{"id":"u1","displayName":"Nguyễn Văn An","mail":"an@contoso.com","userPrincipalName":"an@contoso.com","jobTitle":null}"#

    private func makeClient(
        _ transport: FakeTransport,
        tokens: AccessTokenProvider = FakeTokens(),
        sleeper: ScriptedSleeper = ScriptedSleeper(),
        random: Double = 0.5,
        onThrottled: (@Sendable (TimeInterval) -> Void)? = nil
    ) -> GraphClient {
        GraphClient(
            transport: transport,
            tokens: tokens,
            sleep: { seconds in try await sleeper.sleep(seconds) },
            random: { random },
            onThrottled: onThrottled)
    }

    private func claimsHeader(json: String) -> String {
        let b64 = Data(json.utf8).base64EncodedString()
            .replacingOccurrences(of: "+", with: "-")
            .replacingOccurrences(of: "/", with: "_")
            .replacingOccurrences(of: "=", with: "")
        return "Bearer realm=\"\", authority_uri=\"https://login.microsoftonline.com/common\", error=\"insufficient_claims\", claims=\"\(b64)\""
    }

    // MARK: Basics

    func testGetMeSendsBearerTokenAndDecodes() async throws {
        let transport = FakeTransport()
        transport.enqueue(json(meJSON))
        let tokens = FakeTokens()
        let client = makeClient(transport, tokens: tokens)

        let me = try await client.getMe()

        XCTAssertEqual(me.id, "u1")
        XCTAssertEqual(me.displayName, "Nguyễn Văn An")
        XCTAssertNil(me.jobTitle)
        let request = try XCTUnwrap(transport.requests.first)
        XCTAssertEqual(request.method, "GET")
        XCTAssertEqual(request.url.absoluteString, "https://graph.microsoft.com/v1.0/me?$select=id,displayName,mail,userPrincipalName,jobTitle")
        XCTAssertEqual(request.header("Authorization"), "Bearer token-1")
        XCTAssertEqual(tokens.calls, [FakeTokens.Call(claims: nil, forceRefresh: false)])
    }

    func testErrorBodyIsParsedWithoutLeakingAnythingElse() async {
        let transport = FakeTransport()
        transport.enqueue(json(#"{"error":{"code":"Forbidden","message":"Insufficient privileges."}}"#, status: 403, headers: ["request-id": "r-1"]))
        let client = makeClient(transport)

        do {
            _ = try await client.getMe()
            XCTFail("expected an error")
        } catch let error as GraphServiceError {
            XCTAssertEqual(error.statusCode, 403)
            XCTAssertEqual(error.code, "Forbidden")
            XCTAssertEqual(error.message, "Insufficient privileges.")
            XCTAssertEqual(error.requestId, "r-1")
            XCTAssertTrue(error.isForbidden)
            XCTAssertEqual(transport.requests.count, 1, "403 is not retried")
        } catch {
            XCTFail("unexpected error \(error)")
        }
    }

    func testUnreadableBodyBecomesInvalidResponse() async {
        let transport = FakeTransport()
        transport.enqueue(json("not json"))
        let client = makeClient(transport)
        do {
            _ = try await client.getMe()
            XCTFail("expected an error")
        } catch let error as GraphServiceError {
            XCTAssertEqual(error.code, "invalidResponse")
        } catch {
            XCTFail("unexpected error \(error)")
        }
    }

    // MARK: Retry and throttling

    func test429HonorsRetryAfterThenSucceeds() async throws {
        let transport = FakeTransport()
        transport.enqueue(json("{}", status: 429, headers: ["Retry-After": "7"]))
        transport.enqueue(json(meJSON))
        let sleeper = ScriptedSleeper()
        let throttled = LockedBox<[TimeInterval]>([])
        let tokens = FakeTokens()
        let client = makeClient(transport, tokens: tokens, sleeper: sleeper, onThrottled: { delay in throttled.mutate { $0.append(delay) } })

        let me = try await client.getMe()

        XCTAssertEqual(me.id, "u1")
        XCTAssertEqual(sleeper.durations, [7])
        XCTAssertEqual(throttled.value, [7])
        XCTAssertEqual(transport.requests.count, 2)
        XCTAssertEqual(tokens.calls.count, 1, "retries happen below the auth layer")
    }

    func testRetryAfterIsCapped() async throws {
        let transport = FakeTransport()
        transport.enqueue(json("{}", status: 429, headers: ["Retry-After": "99999"]))
        transport.enqueue(json(meJSON))
        let sleeper = ScriptedSleeper()
        _ = try await makeClient(transport, sleeper: sleeper).getMe()
        XCTAssertEqual(sleeper.durations, [300])
    }

    func test503ThenSuccessUsesBackoff() async throws {
        let transport = FakeTransport()
        transport.enqueue(json("{}", status: 503))
        transport.enqueue(json(meJSON))
        let sleeper = ScriptedSleeper()
        let client = makeClient(transport, sleeper: sleeper, random: 0.5)

        _ = try await client.getMe()

        // attempt 0: exp = 1 s, half = 0.5 s, plus 0.5 * 0.5 s of jitter.
        XCTAssertEqual(sleeper.durations.count, 1)
        XCTAssertEqual(sleeper.durations[0], 0.75, accuracy: 0.0001)
    }

    func testGivesUpAfterMaxAttempts() async {
        let transport = FakeTransport()
        for _ in 0..<5 { transport.enqueue(json("{}", status: 503)) }
        let sleeper = ScriptedSleeper()
        let client = makeClient(transport, sleeper: sleeper)
        do {
            _ = try await client.getMe()
            XCTFail("expected an error")
        } catch let error as GraphServiceError {
            XCTAssertEqual(error.statusCode, 503)
            XCTAssertTrue(error.isTransient)
            XCTAssertEqual(transport.requests.count, 5)
            XCTAssertEqual(sleeper.durations.count, 4)
        } catch {
            XCTFail("unexpected error \(error)")
        }
    }

    func testNetworkErrorOnGetIsRetried() async throws {
        let transport = FakeTransport()
        transport.enqueue(error: URLError(.notConnectedToInternet))
        transport.enqueue(json(meJSON))
        let sleeper = ScriptedSleeper()
        _ = try await makeClient(transport, sleeper: sleeper).getMe()
        XCTAssertEqual(transport.requests.count, 2)
        XCTAssertEqual(sleeper.durations.count, 1)
    }

    func testCancelledRequestIsNotRetried() async {
        let transport = FakeTransport()
        transport.enqueue(error: URLError(.cancelled))
        let client = makeClient(transport)
        do {
            _ = try await client.getMe()
            XCTFail("expected an error")
        } catch {
            XCTAssertEqual((error as? URLError)?.code, .cancelled)
            XCTAssertEqual(transport.requests.count, 1)
        }
    }

    func testRetryPolicyHelpers() {
        let policy = RetryPolicy()
        XCTAssertEqual(policy.computeBackoff(attempt: 0, randomUnit: 0), 0.5, accuracy: 0.0001)
        XCTAssertEqual(policy.computeBackoff(attempt: 3, randomUnit: 1), 8, accuracy: 0.0001)
        XCTAssertEqual(policy.computeBackoff(attempt: 20, randomUnit: 1), 60, accuracy: 0.0001)
        XCTAssertTrue(RetryPolicy.isSafeToRetry(method: "GET", status: 500))
        XCTAssertFalse(RetryPolicy.isSafeToRetry(method: "POST", status: 500))
        XCTAssertTrue(RetryPolicy.isSafeToRetry(method: "POST", status: 429))
        XCTAssertFalse(RetryPolicy.isSafeToRetry(method: "GET", status: 404))
        let now = Date(timeIntervalSince1970: 1_000_000)
        XCTAssertEqual(policy.retryAfter(headers: ["retry-after": "-5"], now: now), 0)
        XCTAssertNil(policy.retryAfter(headers: [:], now: now))
    }

    // MARK: 401 handling

    func test401WithClaimsAsksProviderWithClaimsAndSurfacesAuthenticationRequired() async {
        let challenge = #"{"access_token":{"nbf":{"essential":true,"value":"1700000000"}}}"#
        let transport = FakeTransport()
        transport.enqueue(json("{}", status: 401, headers: ["WWW-Authenticate": claimsHeader(json: challenge)]))
        let tokens = FakeTokens(throwOnClaims: true)
        let client = makeClient(transport, tokens: tokens)

        do {
            _ = try await client.getMe()
            XCTFail("expected AuthenticationRequiredError")
        } catch let error as AuthenticationRequiredError {
            XCTAssertEqual(error.claims, challenge)
        } catch {
            XCTFail("unexpected error \(error)")
        }
        XCTAssertEqual(tokens.calls, [
            FakeTokens.Call(claims: nil, forceRefresh: false),
            FakeTokens.Call(claims: challenge, forceRefresh: false),
        ])
        XCTAssertEqual(transport.requests.count, 1)
    }

    func test401WithClaimsRetriesOnceWithTheNewToken() async throws {
        let challenge = #"{"access_token":{"nbf":{"essential":true,"value":"1"}}}"#
        let transport = FakeTransport()
        transport.enqueue(json("{}", status: 401, headers: ["WWW-Authenticate": claimsHeader(json: challenge)]))
        transport.enqueue(json(meJSON))
        let tokens = FakeTokens()
        let client = makeClient(transport, tokens: tokens)

        _ = try await client.getMe()

        XCTAssertEqual(tokens.calls.last, FakeTokens.Call(claims: challenge, forceRefresh: false))
        XCTAssertEqual(transport.requests.map { $0.header("Authorization") }, ["Bearer token-1", "Bearer token-2"])
    }

    func test401WithoutClaimsForcesExactlyOneRefresh() async throws {
        let transport = FakeTransport()
        transport.enqueue(json("{}", status: 401, headers: ["WWW-Authenticate": "Bearer realm=\"\""]))
        transport.enqueue(json(meJSON))
        let tokens = FakeTokens()
        let client = makeClient(transport, tokens: tokens)

        _ = try await client.getMe()

        XCTAssertEqual(tokens.calls, [
            FakeTokens.Call(claims: nil, forceRefresh: false),
            FakeTokens.Call(claims: nil, forceRefresh: true),
        ])
        XCTAssertEqual(transport.requests.count, 2)
    }

    func testSecond401BecomesAuthenticationRequired() async {
        let transport = FakeTransport()
        transport.enqueue(json("{}", status: 401))
        transport.enqueue(json("{}", status: 401))
        let tokens = FakeTokens()
        let client = makeClient(transport, tokens: tokens)
        do {
            _ = try await client.getMe()
            XCTFail("expected AuthenticationRequiredError")
        } catch is AuthenticationRequiredError {
            XCTAssertEqual(tokens.calls.count, 2, "no third attempt")
            XCTAssertEqual(transport.requests.count, 2)
        } catch {
            XCTFail("unexpected error \(error)")
        }
    }

    func testExtractClaims() {
        let challenge = #"{"access_token":{"nbf":{"essential":true,"value":"1"}}}"#
        XCTAssertEqual(GraphClient.extractClaims(claimsHeader(json: challenge)), challenge)
        XCTAssertNil(GraphClient.extractClaims(nil))
        XCTAssertNil(GraphClient.extractClaims("Basic realm=\"x\""))
        XCTAssertNil(GraphClient.extractClaims("Bearer error=\"invalid_token\""))
        XCTAssertNil(GraphClient.extractClaims("Bearer insufficient_claims=\"abc\""), "not a claims parameter")
    }

    // MARK: Redirects

    func testTokenIsNeverSentToANonGraphHostOnRedirect() async throws {
        let transport = FakeTransport()
        transport.enqueue(HTTPResponse(status: 302, headers: ["Location": "https://contoso.sharepoint.com/file?sig=abc"]))
        transport.enqueue(HTTPResponse(status: 200, headers: ["Content-Type": "image/png; charset=binary"], body: Data([1, 2, 3])))
        let tokens = FakeTokens()
        let client = makeClient(transport, tokens: tokens)

        let result = try await client.getData("drives/d/items/i/content", maxBytes: 1024)

        XCTAssertEqual(result.data, Data([1, 2, 3]))
        XCTAssertEqual(result.contentType, "image/png")
        let requests = transport.requests
        XCTAssertEqual(requests.count, 2)
        XCTAssertEqual(requests[0].header("Authorization"), "Bearer token-1")
        XCTAssertEqual(requests[1].url.host, "contoso.sharepoint.com")
        XCTAssertNil(requests[1].header("Authorization"))
        XCTAssertEqual(tokens.calls.count, 1, "no token was requested for the storage host")
    }

    func testAuthorizationHeaderSetByCallerIsStrippedForNonGraphHost() async throws {
        let transport = FakeTransport()
        transport.enqueue(HTTPResponse(status: 200, body: Data([9])))
        let client = makeClient(transport)
        var request = HTTPRequest(url: URL(string: "https://example.com/x")!)
        request.setHeader("authorization", "Bearer leaked")
        _ = try await client.execute(request)
        XCTAssertNil(transport.requests[0].header("Authorization"))
    }

    func testHttpRedirectIsRejected() async {
        let transport = FakeTransport()
        transport.enqueue(HTTPResponse(status: 302, headers: ["Location": "http://evil.example/file"]))
        let client = makeClient(transport)
        do {
            _ = try await client.getData("drives/d/items/i/content", maxBytes: 1024)
            XCTFail("expected an error")
        } catch let error as GraphServiceError {
            XCTAssertEqual(error.code, "invalidRedirect")
            XCTAssertEqual(transport.requests.count, 1, "the insecure URL was never requested")
        } catch {
            XCTFail("unexpected error \(error)")
        }
    }

    func testRedirectWithCredentialsInUrlIsRejected() async {
        let transport = FakeTransport()
        transport.enqueue(HTTPResponse(status: 302, headers: ["Location": "https://user:secret@host.example/file"]))
        let client = makeClient(transport)
        do {
            _ = try await client.getData("x", maxBytes: 1024)
            XCTFail("expected an error")
        } catch let error as GraphServiceError {
            XCTAssertEqual(error.code, "invalidRedirect")
        } catch {
            XCTFail("unexpected error \(error)")
        }
    }

    func testTooManyRedirects() async {
        let transport = FakeTransport()
        for i in 0..<5 {
            transport.enqueue(HTTPResponse(status: 302, headers: ["Location": "https://files.example/hop\(i)"]))
        }
        let client = makeClient(transport)
        do {
            _ = try await client.getData("x", maxBytes: 1024)
            XCTFail("expected an error")
        } catch let error as GraphServiceError {
            XCTAssertEqual(error.code, "tooManyRedirects")
            XCTAssertEqual(transport.requests.count, GraphClient.maxContentRedirects + 1)
        } catch {
            XCTFail("unexpected error \(error)")
        }
    }

    func testContentOverTheLimitIsRejected() async {
        let transport = FakeTransport()
        transport.enqueue(HTTPResponse(status: 200, body: Data(repeating: 0, count: 10)))
        let client = makeClient(transport)
        do {
            _ = try await client.getData("x", maxBytes: 5)
            XCTFail("expected an error")
        } catch let error as GraphServiceError {
            XCTAssertEqual(error.code, "contentTooLarge")
        } catch {
            XCTFail("unexpected error \(error)")
        }
    }

    // MARK: Chats and paging

    func testListChatsUsesDesktopQueryAndFollowsNextLink() async throws {
        let nextLink = "https://graph.microsoft.com/v1.0/me/chats?$expand=members,lastMessagePreview&$skiptoken=abc"
        let transport = FakeTransport()
        transport.enqueue(json(#"{"@odata.nextLink":"\#(nextLink)","value":[{"id":"c1","chatType":"oneOnOne","topic":null,"lastUpdatedDateTime":"2025-01-02T03:04:05.1234567Z"}]}"#))
        transport.enqueue(json(#"{"value":[{"id":"c2","chatType":"group","topic":"Dự án"}]}"#))
        let client = makeClient(transport)

        let first = try await client.listChats()
        XCTAssertEqual(first.items.map(\.id), ["c1"])
        XCTAssertEqual(first.nextLink, nextLink)
        XCTAssertEqual(
            transport.requests[0].url.absoluteString,
            "https://graph.microsoft.com/v1.0/me/chats?$expand=members,lastMessagePreview&$orderby=lastMessagePreview/createdDateTime%20desc&$top=50")
        XCTAssertNotNil(first.items[0].lastUpdatedDateTime)

        let second = try await client.listChats(nextLink: first.nextLink)
        XCTAssertEqual(second.items.map(\.id), ["c2"])
        XCTAssertEqual(second.items[0].topic, "Dự án")
        XCTAssertNil(second.nextLink)
        XCTAssertEqual(transport.requests[1].url.absoluteString, nextLink)
    }

    func testTopIsClampedToFifty() async throws {
        let transport = FakeTransport()
        transport.enqueue(json(#"{"value":[]}"#))
        _ = try await makeClient(transport).listChats(top: 500)
        XCTAssertTrue(transport.requests[0].url.absoluteString.hasSuffix("$top=50"))
    }

    func testNextLinkToAnotherHostIsRefusedBeforeAnyRequest() async {
        let transport = FakeTransport()
        let tokens = FakeTokens()
        let client = makeClient(transport, tokens: tokens)
        for link in ["https://evil.example/v1.0/me/chats", "http://graph.microsoft.com/v1.0/me/chats", "https://graph.microsoft.com:8443/v1.0/me/chats"] {
            do {
                _ = try await client.listChats(nextLink: link)
                XCTFail("expected an error for \(link)")
            } catch let error as GraphServiceError {
                XCTAssertEqual(error.code, "invalidNextLink")
            } catch {
                XCTFail("unexpected error \(error)")
            }
        }
        XCTAssertTrue(transport.requests.isEmpty)
        XCTAssertTrue(tokens.calls.isEmpty)
    }

    func testIsGraphURL() {
        XCTAssertTrue(GraphClient.isGraphURL(URL(string: "https://graph.microsoft.com/v1.0/me")!))
        XCTAssertTrue(GraphClient.isGraphURL(URL(string: "https://GRAPH.microsoft.com/v1.0/me")!))
        XCTAssertFalse(GraphClient.isGraphURL(URL(string: "https://graph.microsoft.com.evil.example/v1.0/me")!))
        XCTAssertFalse(GraphClient.isGraphURL(URL(string: "https://user@graph.microsoft.com/v1.0/me")!))
        XCTAssertFalse(GraphClient.isGraphURL(URL(string: "http://graph.microsoft.com/v1.0/me")!))
    }

    func testGraphDateParsing() throws {
        let seven = try XCTUnwrap(GraphDate.parse("2025-01-02T03:04:05.1234567Z"))
        let plain = try XCTUnwrap(GraphDate.parse("2025-01-02T03:04:05Z"))
        XCTAssertEqual(seven.timeIntervalSince(plain), 0.1234567, accuracy: 0.0001)
        XCTAssertEqual(plain.timeIntervalSince1970, 1_735_787_045, accuracy: 0.5)
        XCTAssertNotNil(GraphDate.parse("2025-01-02T03:04:05.12+07:00"))
        XCTAssertNil(GraphDate.parse("yesterday"))
    }
}

/// Tiny thread-safe box for values captured by @Sendable closures in tests.
final class LockedBox<T>: @unchecked Sendable {
    private let lock = NSLock()
    private var stored: T

    init(_ value: T) {
        stored = value
    }

    var value: T {
        get { lock.lock(); defer { lock.unlock() }; return stored }
        set { lock.lock(); defer { lock.unlock() }; stored = newValue }
    }

    func mutate(_ change: (inout T) -> Void) {
        lock.lock(); defer { lock.unlock() }
        change(&stored)
    }
}
