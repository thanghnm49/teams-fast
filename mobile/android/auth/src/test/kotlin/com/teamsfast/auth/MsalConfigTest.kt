package com.teamsfast.auth

import com.teamsfast.core.config.AppConfigLoader
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Test

class MsalConfigTest {
    private val cfg = AppConfigLoader.fromValues(mapOf("AZURE_CLIENT_ID" to "11111111-2222-3333-4444-555555555555", "AZURE_TENANT_ID" to "contoso.onmicrosoft.com"))

    @Test
    fun redirect_uri_url_encodes_the_signature_hash() {
        assertEquals("msauth://com.teamsfast.app/ab%2Bc%2Fd%3D", MsalConfig.redirectUri("com.teamsfast.app", "ab+c/d="))
    }

    @Test
    fun generated_config_is_valid_single_tenant_multiple_account_json() {
        val json = Json.parseToJsonElement(MsalConfig.toJson(cfg, MsalConfig.redirectUri("com.teamsfast.app", "x+y=")))
        val o = json.jsonObject
        assertEquals("11111111-2222-3333-4444-555555555555", o.getValue("client_id").jsonPrimitive.content)
        assertEquals("MULTIPLE", o.getValue("account_mode").jsonPrimitive.content)
        assertEquals("msauth://com.teamsfast.app/x%2By%3D", o.getValue("redirect_uri").jsonPrimitive.content)
        assertEquals("CP1", o.getValue("client_capabilities").jsonPrimitive.content)
        val audience = o.getValue("authorities").jsonArray[0].jsonObject.getValue("audience").jsonObject
        assertEquals("AzureADMyOrg", audience.getValue("type").jsonPrimitive.content)
        assertEquals("contoso.onmicrosoft.com", audience.getValue("tenant_id").jsonPrimitive.content)
    }
}
