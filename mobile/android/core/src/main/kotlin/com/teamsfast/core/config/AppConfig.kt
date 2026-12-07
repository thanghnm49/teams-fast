package com.teamsfast.core.config

import java.util.Locale
import java.util.UUID

/** Validated application configuration. No secrets: this is a public client. Mirrors desktop `AppConfig`. */
data class AppConfig(
    val clientId: String,
    val tenantId: String,
    val scopes: List<String> = DEFAULT_SCOPES,
) {
    fun hasScope(scope: String): Boolean = scopes.any { it.equals(scope, ignoreCase = true) }

    val hasCalendarAccess: Boolean get() = hasScope(CALENDAR_SCOPE)
    val hasChatFileAccess: Boolean get() = hasScope(CHAT_FILES_SCOPE) || hasScope(CHANNEL_FILES_SCOPE)
    val missingTeamsScopes: List<String> get() = TEAMS_READ_SCOPES.filterNot(::hasScope)
    val hasTeamsAccess: Boolean get() = missingTeamsScopes.isEmpty()

    companion object {
        const val CALENDAR_SCOPE = "Calendars.Read"
        const val CHAT_FILES_SCOPE = "Files.ReadWrite"
        const val CHANNEL_FILES_SCOPE = "Files.ReadWrite.All"
        const val APP_FOLDER_SCOPE = "Files.ReadWrite.AppFolder"

        /** Same delegated scopes as the desktop app. */
        val DEFAULT_SCOPES: List<String> = listOf(
            "User.Read", "User.ReadBasic.All", "Chat.ReadWrite", "Presence.Read.All", "Presence.ReadWrite",
            CALENDAR_SCOPE, CHAT_FILES_SCOPE,
        )

        val TEAMS_READ_SCOPES: List<String> = listOf("Team.ReadBasic.All", "Channel.ReadBasic.All", "ChannelMessage.Read.All")
        val TEAMS_OPTIONAL_SCOPES: List<String> = listOf("ChannelMessage.Send", "ChannelMessage.ReadWrite", "ChannelMember.Read.All")
    }
}

class ConfigurationException(message: String) : Exception(message)

/**
 * Builds an [AppConfig] from raw values (BuildConfig / local.properties on Android). Keys follow the desktop names:
 * AZURE_CLIENT_ID, AZURE_TENANT_ID, GRAPH_SCOPES. Multi-tenant authorities (common/organizations/consumers) are rejected.
 */
object AppConfigLoader {
    private val forbiddenTenants = setOf("common", "organizations", "consumers")
    private val domainRegex = Regex("^[A-Za-z0-9-]+(\\.[A-Za-z0-9-]+)+$")
    private val scopeRegex = Regex("^(https://graph\\.microsoft\\.com/)?[A-Za-z][A-Za-z0-9]*(\\.[A-Za-z0-9]+)*$")

    /** True when both ids are non-blank, i.e. the user has tried to configure the app (used to pick the Configuration screen). */
    fun isConfigured(clientId: String, tenantId: String): Boolean = clientId.isNotBlank() && tenantId.isNotBlank()

    fun fromValues(values: Map<String, String>): AppConfig {
        fun get(key: String): String = values.entries.firstOrNull { it.key.equals(key, ignoreCase = true) }?.value?.trim().orEmpty()

        val clientId = get("AZURE_CLIENT_ID")
        val clientGuid = parseGuid(clientId)
        if (clientGuid == null || clientGuid == ZERO_GUID) {
            throw ConfigurationException("AZURE_CLIENT_ID must be the application (client) ID GUID of your Entra ID app registration.")
        }

        val tenantId = get("AZURE_TENANT_ID")
        val tenantGuid = parseGuid(tenantId)
        if (tenantId.isEmpty() ||
            tenantGuid == ZERO_GUID ||
            tenantId.lowercase(Locale.ROOT) in forbiddenTenants ||
            (tenantGuid == null && !domainRegex.matches(tenantId))
        ) {
            throw ConfigurationException(
                "AZURE_TENANT_ID must be your directory (tenant) ID GUID or verified domain. Multi-tenant authorities are not allowed.",
            )
        }

        val raw = get("GRAPH_SCOPES")
        val scopes = if (raw.isEmpty()) {
            AppConfig.DEFAULT_SCOPES
        } else {
            raw.split(' ', ',', ';').map { it.trim() }.filter { it.isNotEmpty() && !isReserved(it) }
                .distinctBy { it.lowercase(Locale.ROOT) }
        }
        if (scopes.isEmpty()) throw ConfigurationException("GRAPH_SCOPES must contain at least one delegated Microsoft Graph scope.")
        for (s in scopes) {
            if (s.endsWith("/.default", ignoreCase = true) || !scopeRegex.matches(s)) {
                throw ConfigurationException("GRAPH_SCOPES contains an invalid delegated scope: '$s'.")
            }
        }

        return AppConfig(clientId = clientGuid.toString(), tenantId = tenantId, scopes = scopes)
    }

    private val ZERO_GUID = UUID(0, 0)

    private fun parseGuid(s: String): UUID? =
        if (Regex("^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$").matches(s)) UUID.fromString(s) else null

    private fun isReserved(s: String): Boolean =
        s.equals("openid", true) || s.equals("profile", true) || s.equals("offline_access", true)
}
