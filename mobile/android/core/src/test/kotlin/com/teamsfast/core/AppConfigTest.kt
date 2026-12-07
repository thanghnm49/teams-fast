package com.teamsfast.core

import com.teamsfast.core.config.AppConfig
import com.teamsfast.core.config.AppConfigLoader
import com.teamsfast.core.config.ConfigurationException
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Test

class AppConfigTest {
    private val client = "11111111-2222-3333-4444-555555555555"
    private val tenant = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"

    private fun values(vararg p: Pair<String, String>) = mapOf("AZURE_CLIENT_ID" to client, "AZURE_TENANT_ID" to tenant) + p

    private fun assertRejected(map: Map<String, String>) {
        try {
            AppConfigLoader.fromValues(map)
            fail("expected ConfigurationException for $map")
        } catch (_: ConfigurationException) {
        }
    }

    @Test
    fun defaults_match_desktop_scopes() {
        val cfg = AppConfigLoader.fromValues(values())
        assertEquals(client, cfg.clientId)
        assertEquals(tenant, cfg.tenantId)
        assertEquals(
            listOf("User.Read", "User.ReadBasic.All", "Chat.ReadWrite", "Presence.Read.All", "Presence.ReadWrite", "Calendars.Read", "Files.ReadWrite"),
            cfg.scopes,
        )
        assertTrue(cfg.hasCalendarAccess)
        assertTrue(cfg.hasChatFileAccess)
        assertFalse(cfg.hasTeamsAccess)
    }

    @Test
    fun domain_tenant_is_accepted_and_multi_tenant_authorities_are_rejected() {
        assertEquals("contoso.onmicrosoft.com", AppConfigLoader.fromValues(values("AZURE_TENANT_ID" to "contoso.onmicrosoft.com")).tenantId)
        for (t in listOf("common", "Organizations", "consumers", "", "not a tenant", "00000000-0000-0000-0000-000000000000")) {
            assertRejected(values("AZURE_TENANT_ID" to t))
        }
    }

    @Test
    fun client_id_must_be_a_non_empty_guid() {
        assertRejected(values("AZURE_CLIENT_ID" to ""))
        assertRejected(values("AZURE_CLIENT_ID" to "not-a-guid"))
        assertRejected(values("AZURE_CLIENT_ID" to "00000000-0000-0000-0000-000000000000"))
    }

    @Test
    fun scopes_are_parsed_deduplicated_and_validated() {
        val cfg = AppConfigLoader.fromValues(
            values("GRAPH_SCOPES" to "User.Read, user.read;Chat.ReadWrite openid offline_access Team.ReadBasic.All Channel.ReadBasic.All ChannelMessage.Read.All"),
        )
        assertEquals(listOf("User.Read", "Chat.ReadWrite", "Team.ReadBasic.All", "Channel.ReadBasic.All", "ChannelMessage.Read.All"), cfg.scopes)
        assertTrue(cfg.hasTeamsAccess)
        assertRejected(values("GRAPH_SCOPES" to "https://graph.microsoft.com/.default"))
        assertRejected(values("GRAPH_SCOPES" to "bad scope!"))
        assertRejected(values("GRAPH_SCOPES" to "openid profile"))
    }

    @Test
    fun is_configured_needs_both_ids() {
        assertFalse(AppConfigLoader.isConfigured("", tenant))
        assertFalse(AppConfigLoader.isConfigured(client, "  "))
        assertTrue(AppConfigLoader.isConfigured(client, tenant))
        assertEquals(7, AppConfig.DEFAULT_SCOPES.size)
    }
}
