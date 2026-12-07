package com.teamsfast.auth

import com.teamsfast.core.config.AppConfig
import java.net.URLEncoder

/** Builds the MSAL Android configuration at runtime from the validated [AppConfig] (no tenant ids in the repository). */
object MsalConfig {
    /** `msauth://<package>/<URL-encoded base64 signature hash>`: the redirect URI to register under "Mobile and desktop applications". */
    fun redirectUri(packageName: String, signatureHash: String): String =
        "msauth://$packageName/" + URLEncoder.encode(signatureHash, "UTF-8")

    /**
     * Single-tenant, multiple-account mode, system browser (Custom Tabs) with PKCE, no broker. "CP1" declares Continuous Access
     * Evaluation support so Graph may return claims challenges (same as the desktop client's `WithClientCapabilities(["cp1"])`).
     */
    fun toJson(config: AppConfig, redirectUri: String): String = buildString {
        append("{\n")
        append("  \"client_id\": ").append(quote(config.clientId)).append(",\n")
        append("  \"authorization_user_agent\": \"DEFAULT\",\n")
        append("  \"redirect_uri\": ").append(quote(redirectUri)).append(",\n")
        append("  \"account_mode\": \"MULTIPLE\",\n")
        append("  \"broker_redirect_uri_registered\": false,\n")
        append("  \"client_capabilities\": \"CP1\",\n")
        append("  \"authorities\": [{\"type\": \"AAD\", \"audience\": {\"type\": \"AzureADMyOrg\", \"tenant_id\": ")
            .append(quote(config.tenantId)).append("}}]\n")
        append("}\n")
    }

    private fun quote(s: String): String = "\"" + s.replace("\\", "\\\\").replace("\"", "\\\"") + "\""
}
