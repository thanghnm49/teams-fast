package com.teamsfast.app.newchat

import androidx.activity.compose.BackHandler
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material3.Button
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.FilterChip
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Text
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateListOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import com.teamsfast.app.conversation.AvatarCircle
import com.teamsfast.core.model.ChatSummary
import com.teamsfast.core.model.PersonResult
import com.teamsfast.sync.SyncEngine
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch

/** Pick one or more people (directory search), optionally a topic for a group, and start the chat. */
@OptIn(ExperimentalMaterial3Api::class, ExperimentalLayoutApi::class)
@Composable
fun NewChatScreen(engine: SyncEngine, onCreated: (ChatSummary) -> Unit, onBack: () -> Unit) {
    BackHandler(onBack = onBack)
    var query by remember { mutableStateOf("") }
    var topic by remember { mutableStateOf("") }
    var results by remember { mutableStateOf<List<PersonResult>>(emptyList()) }
    var searching by remember { mutableStateOf(false) }
    var error by remember { mutableStateOf<String?>(null) }
    var creating by remember { mutableStateOf(false) }
    val picked = remember { mutableStateListOf<PersonResult>() }
    val scope = rememberCoroutineScope()

    LaunchedEffect(query) {
        val q = query.trim()
        if (q.length < 2) {
            results = emptyList()
            searching = false
            return@LaunchedEffect
        }
        delay(SEARCH_DEBOUNCE_MILLIS)
        searching = true
        error = null
        try {
            results = engine.messages.searchPeople(q)
        } catch (e: CancellationException) {
            throw e
        } catch (_: Exception) {
            error = "Search failed. Check your connection."
        } finally {
            searching = false
        }
    }

    Scaffold(
        modifier = Modifier.fillMaxSize(),
        topBar = {
            TopAppBar(
                navigationIcon = {
                    IconButton(onClick = onBack, modifier = Modifier.semantics { contentDescription = "Back" }) { Text("←", style = MaterialTheme.typography.titleLarge) }
                },
                title = { Text("New chat") },
            )
        },
    ) { padding ->
        Column(Modifier.fillMaxSize().padding(padding).padding(horizontal = 16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
            if (picked.isNotEmpty()) {
                FlowRow(horizontalArrangement = Arrangement.spacedBy(6.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                    for (p in picked) {
                        FilterChip(
                            selected = true,
                            onClick = { picked.remove(p) },
                            label = { Text(p.displayName + "  ✕") },
                            modifier = Modifier.testTag("picked-chip").semantics { contentDescription = "Remove ${p.displayName}" },
                        )
                    }
                }
            }
            OutlinedTextField(
                value = query,
                onValueChange = { query = it },
                label = { Text("Search people by name or email") },
                singleLine = true,
                modifier = Modifier.fillMaxWidth().testTag("people-search"),
            )
            if (picked.size >= 2) {
                OutlinedTextField(
                    value = topic,
                    onValueChange = { topic = it },
                    label = { Text("Group name (optional)") },
                    singleLine = true,
                    modifier = Modifier.fillMaxWidth().testTag("topic"),
                )
            }
            error?.let { Text(it, color = MaterialTheme.colorScheme.error) }
            if (searching) Text("Searching…", style = MaterialTheme.typography.labelMedium)
            LazyColumn(Modifier.weight(1f).fillMaxWidth().testTag("people-results")) {
                items(results, key = { it.id }) { person ->
                    val selected = picked.any { it.id == person.id }
                    Row(
                        Modifier.fillMaxWidth().clickable { if (selected) picked.removeAll { it.id == person.id } else picked += person }.padding(vertical = 10.dp),
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.spacedBy(12.dp),
                    ) {
                        AvatarCircle(person.displayName, person.id, 40.dp)
                        Column(Modifier.weight(1f)) {
                            Text(person.displayName, style = MaterialTheme.typography.titleMedium)
                            val sub = listOfNotNull(person.jobTitle, person.mail).joinToString(" · ")
                            if (sub.isNotEmpty()) Text(sub, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                        }
                        Text(if (selected) "✓" else "", style = MaterialTheme.typography.titleLarge, color = MaterialTheme.colorScheme.primary)
                    }
                    HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant)
                }
            }
            Button(
                onClick = {
                    creating = true
                    error = null
                    scope.launch {
                        try {
                            onCreated(engine.messages.createChat(picked.map { it.id }, topic.trim().ifEmpty { null }))
                        } catch (e: CancellationException) {
                            throw e
                        } catch (_: Exception) {
                            error = "The chat could not be created."
                            creating = false
                        }
                    }
                },
                enabled = picked.isNotEmpty() && !creating,
                modifier = Modifier.fillMaxWidth().padding(bottom = 12.dp).testTag("create-chat"),
            ) { Text(if (picked.size >= 2) "Start group chat" else "Start chat") }
        }
    }
}

private const val SEARCH_DEBOUNCE_MILLIS = 300L
