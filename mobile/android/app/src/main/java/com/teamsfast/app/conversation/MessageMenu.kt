package com.teamsfast.app.conversation

import android.content.ActivityNotFoundException
import android.content.Context
import android.content.Intent
import android.net.Uri
import androidx.browser.customtabs.CustomTabsIntent
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import androidx.compose.ui.window.Dialog
import com.teamsfast.core.html.SafeUri
import com.teamsfast.core.model.ChatMessage
import com.teamsfast.core.model.MessageKind
import com.teamsfast.core.model.MessageState
import com.teamsfast.core.model.ReactionChip

/** The quick reactions of the long-press menu (same set as the desktop hover bar). */
val QuickReactions = listOf("👍", "❤️", "😂", "😮", "😢", "🙏")

/** Which entries the long-press menu offers for a message. Pure, so it is unit tested. */
data class MenuOptions(val react: Boolean, val reply: Boolean, val copy: Boolean, val edit: Boolean, val delete: Boolean, val retry: Boolean, val discard: Boolean) {
    companion object {
        fun of(message: ChatMessage, mine: Boolean, hasText: Boolean): MenuOptions {
            val normal = message.kind == MessageKind.Message
            val confirmed = !message.isLocal && message.state == MessageState.Sent
            val live = confirmed && !message.isDeleted && normal
            return MenuOptions(
                react = live,
                reply = live,
                copy = hasText && !message.isDeleted,
                edit = live && mine,
                delete = live && mine,
                retry = message.state == MessageState.Failed,
                discard = message.isLocal && message.state != MessageState.Pending,
            )
        }
    }
}

@Composable
fun MessageMenu(
    options: MenuOptions,
    onDismiss: () -> Unit,
    onReact: (String) -> Unit,
    onReply: () -> Unit,
    onCopy: () -> Unit,
    onEdit: () -> Unit,
    onDelete: () -> Unit,
    onRetry: () -> Unit,
    onDiscard: () -> Unit,
) {
    Dialog(onDismissRequest = onDismiss) {
        Surface(shape = MaterialTheme.shapes.extraLarge, tonalElevation = 6.dp, modifier = Modifier.testTag("message-menu")) {
            Column(Modifier.padding(vertical = 8.dp)) {
                if (options.react) {
                    Row(Modifier.fillMaxWidth().padding(horizontal = 12.dp, vertical = 8.dp), horizontalArrangement = Arrangement.SpaceBetween) {
                        for (emoji in QuickReactions) {
                            Text(
                                emoji,
                                style = MaterialTheme.typography.headlineSmall,
                                modifier = Modifier.clickable { onReact(emoji) }.padding(6.dp).semantics { contentDescription = "React $emoji" },
                            )
                        }
                    }
                    HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant)
                }
                if (options.reply) Entry("Reply", onReply)
                if (options.copy) Entry("Copy text", onCopy)
                if (options.edit) Entry("Edit", onEdit)
                if (options.retry) Entry("Retry sending", onRetry)
                if (options.discard) Entry("Discard", onDiscard)
                if (options.delete) Entry("Delete", onDelete, destructive = true)
            }
        }
    }
}

@Composable
private fun Entry(label: String, onClick: () -> Unit, destructive: Boolean = false) {
    Text(
        label,
        style = MaterialTheme.typography.bodyLarge,
        color = if (destructive) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.onSurface,
        modifier = Modifier.fillMaxWidth().clickable(onClick = onClick).padding(horizontal = 24.dp, vertical = 14.dp),
    )
}

@Composable
fun ConfirmDelete(onConfirm: () -> Unit, onDismiss: () -> Unit) {
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text("Delete message?") },
        text = { Text("The message is removed for everyone in the chat.") },
        confirmButton = { TextButton(onClick = onConfirm) { Text("Delete") } },
        dismissButton = { TextButton(onClick = onDismiss) { Text("Cancel") } },
    )
}

@Composable
fun ReactorsDialog(chip: ReactionChip, onDismiss: () -> Unit) {
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text("${chip.emoji} ${chip.count}") },
        text = { Column { for (n in chip.names) Text(n, style = MaterialTheme.typography.bodyLarge, modifier = Modifier.padding(vertical = 2.dp)) } },
        confirmButton = { TextButton(onClick = onDismiss) { Text("Close") } },
    )
}

/** Opens a link that already passed the URL policy: Custom Tabs for web pages, the mail app for mailto. */
fun openLink(context: Context, uri: SafeUri) {
    try {
        if (uri.scheme == "mailto") {
            context.startActivity(Intent(Intent.ACTION_SENDTO, Uri.parse(uri.text)).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
        } else {
            val tab = CustomTabsIntent.Builder().setShowTitle(true).build()
            tab.intent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            tab.launchUrl(context, Uri.parse(uri.text))
        }
    } catch (_: ActivityNotFoundException) {
        // No browser or mail app: nothing to open.
    }
}
