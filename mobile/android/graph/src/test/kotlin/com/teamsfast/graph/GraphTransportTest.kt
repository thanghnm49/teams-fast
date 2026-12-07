package com.teamsfast.graph

import com.teamsfast.core.auth.AuthenticationRequiredException
import kotlinx.coroutines.test.runTest
import okhttp3.HttpUrl.Companion.toHttpUrl
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Before
import org.junit.Test

class GraphTransportTest {
    private lateinit var server: MockWebServer

    @Before fun setUp() { server = MockWebServer().also { it.start() } }
    @After fun tearDown() { server.shutdown() }

    private val meJson = """{"id":"u-me","displayName":"Trần Minh Đức","userPrincipalName":"duc@example.invalid"}"""

    @Test
    fun throttling_429_honors_retry_after_then_succeeds() = runTest {
        val env = TestEnv(server)
        server.enqueue(MockResponse().setResponseCode(429).addHeader("Retry-After", "7"))
        server.enqueue(MockResponse().setBody(meJson))
        val me = env.client.getMe()
        assertEquals("u-me", me.id)
        assertEquals(listOf(7000L), env.delays)
        assertEquals(2, server.requestCount)
    }

    @Test
    fun retry_after_is_capped_and_http_dates_are_understood() {
        val policy = RetryPolicy()
        val now = java.time.Instant.parse("2026-12-01T10:00:00Z")
        assertEquals(300_000L, policy.parseRetryAfter("99999", now))
        assertEquals(30_000L, policy.parseRetryAfter("Tue, 01 Dec 2026 10:00:30 GMT", now))
        assertEquals(0L, policy.parseRetryAfter("Tue, 01 Dec 2026 09:00:00 GMT", now))
        assertNull(policy.parseRetryAfter("soon", now))
        assertNull(policy.parseRetryAfter(null, now))
    }

    @Test
    fun service_unavailable_is_retried_with_backoff_then_succeeds() = runTest {
        val env = TestEnv(server)
        server.enqueue(MockResponse().setResponseCode(503))
        server.enqueue(MockResponse().setResponseCode(504))
        server.enqueue(MockResponse().setBody(meJson))
        assertEquals("u-me", env.client.getMe().id)
        assertEquals(2, env.delays.size)
        assertTrue("first backoff in [500,1000]: ${env.delays[0]}", env.delays[0] in 500..1000)
        assertTrue("second backoff in [1000,2000]: ${env.delays[1]}", env.delays[1] in 1000..2000)
    }

    @Test
    fun gives_up_after_max_attempts_with_graph_error_details() = runTest {
        val env = TestEnv(server)
        repeat(5) { server.enqueue(MockResponse().setResponseCode(503).setBody("""{"error":{"code":"serviceNotAvailable","message":"try later"}}""")) }
        try {
            env.client.getMe()
            fail("expected GraphServiceException")
        } catch (e: GraphServiceException) {
            assertEquals(503, e.statusCode)
            assertEquals("serviceNotAvailable", e.code)
            assertEquals("try later", e.message)
            assertTrue(e.isTransient)
        }
        assertEquals(5, server.requestCount)
        assertEquals(4, env.delays.size)
    }

    @Test
    fun non_transient_errors_are_not_retried() = runTest {
        val env = TestEnv(server)
        server.enqueue(MockResponse().setResponseCode(404).setBody("""{"error":{"code":"ResourceNotFound","message":"nope"}}"""))
        try {
            env.client.getMe()
            fail()
        } catch (e: GraphServiceException) {
            assertTrue(e.isNotFound)
        }
        assertEquals(1, server.requestCount)
        assertTrue(env.delays.isEmpty())
    }

    @Test
    fun network_error_on_get_is_retried() = runTest {
        val env = TestEnv(server)
        server.enqueue(MockResponse().setSocketPolicy(okhttp3.mockwebserver.SocketPolicy.DISCONNECT_AT_START))
        server.enqueue(MockResponse().setBody(meJson))
        assertEquals("u-me", env.client.getMe().id)
        assertEquals(1, env.delays.size)
    }

    @Test
    fun unauthorized_with_claims_throws_authentication_required_with_decoded_claims() = runTest {
        val claims = """{"access_token":{"nbf":{"essential":true,"value":"1700000000"}}}"""
        val tokens = RecordingTokens(throwOnClaims = true)
        val env = TestEnv(server, tokens)
        server.enqueue(
            MockResponse().setResponseCode(401)
                .addHeader("WWW-Authenticate", """Bearer realm="", authorization_uri="https://login.microsoftonline.com/common/oauth2/authorize", error="insufficient_claims", claims="${b64(claims)}""""),
        )
        try {
            env.client.getMe()
            fail("expected AuthenticationRequiredException")
        } catch (e: AuthenticationRequiredException) {
            assertEquals(claims, e.claims)
        }
        assertEquals(listOf<Pair<String?, Boolean>>(null to false, claims to false), tokens.calls)
        assertEquals(1, server.requestCount)
    }

    @Test
    fun repeated_unauthorized_after_claims_token_still_requires_authentication() = runTest {
        val claims = """{"access_token":{"nbf":{"essential":true,"value":"1"}}}"""
        val env = TestEnv(server)
        val challenge = """Bearer error="insufficient_claims", claims="${b64(claims)}""""
        server.enqueue(MockResponse().setResponseCode(401).addHeader("WWW-Authenticate", challenge))
        server.enqueue(MockResponse().setResponseCode(401).addHeader("WWW-Authenticate", challenge))
        try {
            env.client.getMe()
            fail()
        } catch (e: AuthenticationRequiredException) {
            assertEquals(claims, e.claims)
        }
    }

    @Test
    fun unauthorized_without_claims_forces_exactly_one_refresh() = runTest {
        val tokens = RecordingTokens()
        val env = TestEnv(server, tokens)
        server.enqueue(MockResponse().setResponseCode(401).addHeader("WWW-Authenticate", "Bearer error=\"invalid_token\""))
        server.enqueue(MockResponse().setBody(meJson))
        assertEquals("u-me", env.client.getMe().id)
        assertEquals(listOf<Pair<String?, Boolean>>(null to false, null to true), tokens.calls)
        assertEquals("Bearer token-1", server.takeRequest().getHeader("Authorization"))
        assertEquals("Bearer token-2", server.takeRequest().getHeader("Authorization"))
    }

    @Test
    fun a_second_unauthorized_without_claims_gives_up() = runTest {
        val tokens = RecordingTokens()
        val env = TestEnv(server, tokens)
        server.enqueue(MockResponse().setResponseCode(401))
        server.enqueue(MockResponse().setResponseCode(401))
        try {
            env.client.getMe()
            fail()
        } catch (e: AuthenticationRequiredException) {
            assertNull(e.claims)
        }
        assertEquals(2, tokens.calls.size)
        assertEquals(2, server.requestCount)
    }

    @Test
    fun token_is_not_sent_to_a_non_graph_host_on_redirect() = runTest {
        val storage = MockWebServer().also { it.start() }
        try {
            val tokens = RecordingTokens()
            // allowHttpRedirects only so the plain-http test servers can talk to each other; the host allow-list is the subject here.
            val env = TestEnv(server, tokens, allowHttpRedirects = true)
            server.enqueue(MockResponse().setResponseCode(302).addHeader("Location", storage.url("/blob/1").toString()))
            storage.enqueue(MockResponse().setBody(meJson))
            assertEquals("u-me", env.client.getMe().id)
            assertEquals("Bearer token-1", server.takeRequest().getHeader("Authorization"))
            val hop = storage.takeRequest()
            assertNull("token leaked to non-Graph host", hop.getHeader("Authorization"))
            assertEquals("/blob/1", hop.path)
            assertEquals(1, tokens.calls.size)
        } finally {
            storage.shutdown()
        }
    }

    @Test
    fun http_redirect_is_rejected_and_never_requested() = runTest {
        val other = MockWebServer().also { it.start() }
        try {
            val env = TestEnv(server)
            server.enqueue(MockResponse().setResponseCode(302).addHeader("Location", other.url("/x").toString()))
            try {
                env.client.getMe()
                fail("expected GraphServiceException")
            } catch (e: GraphServiceException) {
                assertEquals("invalidRedirect", e.code)
            }
            assertEquals(0, other.requestCount)
        } finally {
            other.shutdown()
        }
    }

    @Test
    fun redirect_loops_are_cut_off() = runTest {
        val env = TestEnv(server, allowHttpRedirects = true)
        repeat(5) { server.enqueue(MockResponse().setResponseCode(302).addHeader("Location", server.url("/loop").toString())) }
        try {
            env.client.getMe()
            fail()
        } catch (e: GraphServiceException) {
            assertEquals("tooManyRedirects", e.code)
        }
    }

    @Test
    fun claims_extraction_decodes_base64_and_tolerates_raw_json() {
        val json = """{"a":1}"""
        assertEquals(json, GraphTransport.extractClaims(listOf("""Bearer claims="${b64(json)}"""")))
        assertEquals("{x:1}", GraphTransport.extractClaims(listOf("""Bearer claims="{x:1}"""")))
        assertNull(GraphTransport.extractClaims(listOf("Basic realm=x", "Bearer error=\"invalid_token\"")))
        assertNull(GraphTransport.extractClaims(emptyList()))
    }

    @Test
    fun production_policy_only_matches_graph_over_https_on_the_default_port() {
        fun ok(u: String) = GraphEndpoint.isProductionGraphUrl(u.toHttpUrl())
        assertTrue(ok("https://graph.microsoft.com/v1.0/me"))
        assertTrue(ok("https://GRAPH.microsoft.com/v1.0/me"))
        assertTrue(!ok("http://graph.microsoft.com/v1.0/me"))
        assertTrue(!ok("https://graph.microsoft.com:8443/v1.0/me"))
        assertTrue(!ok("https://graph.microsoft.com.evil.test/v1.0/me"))
        assertTrue(!ok("https://user@graph.microsoft.com/v1.0/me"))
        assertTrue(!ok("https://example.test/v1.0/me"))
    }
}
