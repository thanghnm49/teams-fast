package com.teamsfast.app.ui

import android.app.Activity
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material3.Button
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Scaffold
import androidx.compose.material3.SnackbarHost
import androidx.compose.material3.SnackbarHostState
import androidx.compose.material3.Text
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.teamsfast.app.session.SessionState
import com.teamsfast.app.session.SessionViewModel
import com.teamsfast.sync.ConnectionState
import java.time.Instant
import java.time.ZoneId

/** Home: the cached/synced chat list; a tap opens the conversation, the plus button starts a new chat. */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun HomeScreen(viewModel: SessionViewModel, state: SessionState.SignedIn, activity: Activity, onOpenChat: (String) -> Unit, onNewChat: () -> Unit) {
    val engine by viewModel.engine.collectAsState()
    val accounts by viewModel.accounts.collectAsState()
    val notice by viewModel.notice.collectAsState()
    val snackbar = remember { SnackbarHostState() }
    LaunchedEffect(notice) {
        notice?.let {
            snackbar.showSnackbar(it)
            viewModel.clearNotice()
        }
    }

    val current = engine

    val chats by (current?.chats ?: remember { kotlinx.coroutines.flow.MutableStateFlow(emptyList()) }).collectAsState()
    val displayName by (current?.displayName ?: remember { kotlinx.coroutines.flow.MutableStateFlow<String?>(null) }).collectAsState()
    val connection by (current?.connection ?: remember { kotlinx.coroutines.flow.MutableStateFlow(ConnectionState.Unknown) }).collectAsState()
    val challenge by (current?.authChallenge ?: remember { kotlinx.coroutines.flow.MutableStateFlow(null) }).collectAsState()

    var menuOpen by remember { mutableStateOf(false) }
    val title = displayName ?: state.account.displayName ?: state.account.username

    Scaffold(
        modifier = Modifier.fillMaxSize(),
        snackbarHost = { SnackbarHost(snackbar) },
        topBar = {
            TopAppBar(
                title = {
                    Column {
                        Text(title, maxLines = 1, overflow = TextOverflow.Ellipsis)
                        Text(state.account.username, style = MaterialTheme.typography.labelSmall, maxLines = 1, overflow = TextOverflow.Ellipsis)
                    }
                },
                actions = {
                    IconButton(onClick = onNewChat, modifier = Modifier.testTag("new-chat").semantics { contentDescription = "New chat" }) { Text("＋", style = MaterialTheme.typography.titleLarge) }
                    Box {
                        IconButton(onClick = { menuOpen = true }, modifier = Modifier.testTag("overflow")) { Text("⋮", style = MaterialTheme.typography.titleLarge) }
                        DropdownMenu(expanded = menuOpen, onDismissRequest = { menuOpen = false }) {
                            DropdownMenuItem(text = { Text("Refresh") }, onClick = { menuOpen = false; viewModel.refresh() })
                            if (!state.synthetic) {
                                accounts.filter { it.homeAccountId != state.account.homeAccountId }.forEach { other ->
                                    DropdownMenuItem(
                                        text = { Text("Switch to ${other.displayName ?: other.username}") },
                                        onClick = { menuOpen = false; viewModel.switchAccount(activity, other) },
                                    )
                                }
                                DropdownMenuItem(text = { Text("Add account") }, onClick = { menuOpen = false; viewModel.signIn(activity, selectAccount = true) })
                            }
                            DropdownMenuItem(
                                text = { Text(if (state.synthetic) "Reset preview data" else "Sign out") },
                                onClick = { menuOpen = false; viewModel.signOut() },
                            )
                        }
                    }
                },
            )
        },
    ) { padding ->
        Column(Modifier.fillMaxSize().padding(padding)) {
            if (state.synthetic) {
                Banner("Synthetic data – dev preview, not real Teams chats", MaterialTheme.colorScheme.tertiaryContainer, MaterialTheme.colorScheme.onTertiaryContainer)
            }
            if (challenge != null) {
                Row(
                    Modifier.fillMaxWidth().background(MaterialTheme.colorScheme.errorContainer).padding(horizontal = 16.dp, vertical = 8.dp),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.SpaceBetween,
                ) {
                    Text("Sign-in needs to be renewed.", color = MaterialTheme.colorScheme.onErrorContainer)
                    Button(onClick = { viewModel.renewSignIn(activity) }) { Text("Sign in again") }
                }
            } else when (connection) {
                ConnectionState.Offline -> Banner("Offline – showing cached chats", MaterialTheme.colorScheme.surfaceVariant, MaterialTheme.colorScheme.onSurfaceVariant)
                ConnectionState.Throttled -> Banner("Microsoft Graph is throttling requests – retrying", MaterialTheme.colorScheme.surfaceVariant, MaterialTheme.colorScheme.onSurfaceVariant)
                else -> Unit
            }

            val rows = remember(chats) { ChatRows.from(chats, current?.myUserId.orEmpty(), Instant.now(), ZoneId.systemDefault()) }
            if (rows.isEmpty()) {
                Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) {
                    Text(if (connection == ConnectionState.Online) "No chats yet." else "Loading chats…", style = MaterialTheme.typography.bodyLarge)
                }
            } else {
                LazyColumn(Modifier.fillMaxSize().testTag("chat-list")) {
                    items(rows, key = { it.id }) { row ->
                        ChatListItem(row, onClick = { onOpenChat(row.id) })
                        HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant)
                    }
                }
            }
        }
    }
}

@Composable
private fun Banner(text: String, container: androidx.compose.ui.graphics.Color, content: androidx.compose.ui.graphics.Color) {
    Text(
        text,
        modifier = Modifier.fillMaxWidth().background(container).padding(horizontal = 16.dp, vertical = 6.dp),
        color = content,
        style = MaterialTheme.typography.labelMedium,
    )
}

@Composable
private fun ChatListItem(row: ChatRow, onClick: () -> Unit) {
    Row(
        modifier = Modifier.fillMaxWidth().clickable(onClick = onClick).padding(horizontal = 16.dp, vertical = 12.dp)
            .semantics(mergeDescendants = true) { contentDescription = (if (row.unread) "Unread. " else "") + row.title + ". " + row.preview + ". " + row.time },
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Box(
            Modifier.size(10.dp).clip(CircleShape).background(if (row.unread) MaterialTheme.colorScheme.primary else androidx.compose.ui.graphics.Color.Transparent)
                .testTag(if (row.unread) "unread-dot" else "read-dot"),
        )
        Column(Modifier.weight(1f).padding(horizontal = 12.dp)) {
            Text(
                row.title,
                style = MaterialTheme.typography.titleMedium,
                fontWeight = if (row.unread) FontWeight.Bold else FontWeight.Normal,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis,
            )
            Text(
                row.preview,
                style = MaterialTheme.typography.bodyMedium,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                fontWeight = if (row.unread) FontWeight.Medium else FontWeight.Normal,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis,
            )
        }
        Text(
            row.time,
            style = MaterialTheme.typography.labelMedium,
            color = if (row.unread) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.onSurfaceVariant,
        )
    }
}

