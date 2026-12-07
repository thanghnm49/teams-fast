package com.teamsfast.app.conversation

import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Button
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateListOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.TextRange
import androidx.compose.ui.text.input.TextFieldValue
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.teamsfast.core.model.ChatMember
import com.teamsfast.core.model.ChatMessage
import com.teamsfast.core.ui.MentionQuery

/**
 * The composer: multiline input, send, a chip for the message being replied to or edited, and the @mention picker.
 * [rowFor] gives the rendered text of a message (for edit mode).
 */
@Composable
fun Composer(
    state: ConversationState,
    candidates: (String) -> List<ChatMember>,
    onSend: (text: String, picked: List<Pair<String, String>>) -> Unit,
    onSubmitEdit: (text: String, picked: List<Pair<String, String>>) -> Unit,
    onCancelReply: () -> Unit,
    onCancelEdit: () -> Unit,
    editText: (ChatMessage) -> String,
) {
    var field by remember { mutableStateOf(TextFieldValue("")) }
    val picked = remember { mutableStateListOf<Pair<String, String>>() }
    val editing = state.editing

    LaunchedEffect(editing?.id) {
        if (editing != null) {
            val text = editText(editing)
            field = TextFieldValue(text, TextRange(text.length))
            picked.clear()
            picked.addAll(editing.mentions.mapNotNull { m -> m.userId?.let { it to m.text } })
        }
    }

    val caret = field.selection.start
    val mention = if (field.selection.collapsed) MentionQuery.at(field.text, caret) else null
    val people = if (mention != null) candidates(mention.query) else emptyList()

    Surface(tonalElevation = 2.dp, modifier = Modifier.fillMaxWidth()) {
        Column {
            HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant)
            if (people.isNotEmpty() && mention != null) {
                Column(Modifier.fillMaxWidth().testTag("mention-picker")) {
                    for (p in people) {
                        Text(
                            p.displayName,
                            style = MaterialTheme.typography.bodyLarge,
                            modifier = Modifier.fillMaxWidth().clickable {
                                val name = p.displayName
                                val id = p.userId ?: return@clickable
                                val inserted = "@$name "
                                val text = field.text.replaceRange(mention.start, caret, inserted)
                                field = TextFieldValue(text, TextRange(mention.start + inserted.length))
                                if (picked.none { it.first.equals(id, true) }) picked += id to name
                            }.padding(horizontal = 16.dp, vertical = 10.dp).semantics { contentDescription = "Mention ${p.displayName}" },
                        )
                    }
                    HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant)
                }
            }
            state.replyTo?.let { reply ->
                ContextChip("Replying to ${reply.senderName}: ${reply.preview}", "Cancel reply", onCancelReply)
            }
            if (editing != null) {
                ContextChip("Editing message", "Cancel edit") {
                    onCancelEdit()
                    field = TextFieldValue("")
                    picked.clear()
                }
            }
            Row(Modifier.fillMaxWidth().padding(horizontal = 8.dp, vertical = 6.dp), verticalAlignment = Alignment.Bottom, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                OutlinedTextField(
                    value = field,
                    onValueChange = { field = it },
                    modifier = Modifier.weight(1f).testTag("composer-input"),
                    placeholder = { Text("Message") },
                    minLines = 1,
                    maxLines = 6,
                    shape = RoundedCornerShape(20.dp),
                )
                Button(
                    onClick = {
                        val text = field.text
                        val pickedNow = picked.toList()
                        if (editing != null) onSubmitEdit(text, pickedNow) else onSend(text, pickedNow)
                        field = TextFieldValue("")
                        picked.clear()
                    },
                    enabled = field.text.isNotBlank(),
                    modifier = Modifier.testTag("send").semantics { contentDescription = if (editing != null) "Save edit" else "Send message" },
                ) { Text(if (editing != null) "Save" else "Send") }
            }
        }
    }
}

@Composable
private fun ContextChip(text: String, cancelLabel: String, onCancel: () -> Unit) {
    Row(
        Modifier.fillMaxWidth().background(MaterialTheme.colorScheme.secondaryContainer).padding(start = 16.dp, end = 4.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Text(text, Modifier.weight(1f), maxLines = 1, overflow = TextOverflow.Ellipsis, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSecondaryContainer)
        IconButton(onClick = onCancel, modifier = Modifier.semantics { contentDescription = cancelLabel }) { Text("✕") }
    }
}
