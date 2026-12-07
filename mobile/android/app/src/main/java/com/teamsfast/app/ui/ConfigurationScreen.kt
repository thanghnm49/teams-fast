package com.teamsfast.app.ui

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.unit.dp

/** Shown when the Entra ID app registration ids are missing or invalid (like the desktop configuration screen). */
@Composable
fun ConfigurationScreen(problem: String?, redirectUri: String) {
    Column(
        modifier = Modifier
            .fillMaxSize()
            .verticalScroll(rememberScrollState())
            .padding(24.dp)
            .testTag("configuration"),
        verticalArrangement = Arrangement.spacedBy(12.dp),
    ) {
        Text("TeamsFast needs configuring", style = MaterialTheme.typography.headlineSmall)
        Text(problem ?: "No Entra ID app registration is configured for this build.", style = MaterialTheme.typography.bodyLarge)
        Text("1. Register an app in Microsoft Entra ID (single tenant, public client) with the delegated Microsoft Graph permissions listed in GRAPH_API_MATRIX.md.")
        Text("2. Under Authentication add a \"Mobile and desktop applications\" platform with this redirect URI:")
        Text(redirectUri, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.primary)
        Text("3. Put the application (client) ID and directory (tenant) ID in mobile/android/local.properties and rebuild:")
        Text(
            "teamsfast.clientId=<application id>\nteamsfast.tenantId=<directory id or domain>",
            style = MaterialTheme.typography.bodyMedium,
        )
        Text(
            "The redirect URI depends on the signing key. Print it with: .\\gradlew.bat :app:printMsalRedirectUri",
            style = MaterialTheme.typography.bodySmall,
        )
        Text(
            "Multi-tenant authorities (common, organizations, consumers) are not allowed.",
            style = MaterialTheme.typography.bodySmall,
        )
    }
}
