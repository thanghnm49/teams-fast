package com.teamsfast.app.conversation

import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.ExperimentalFoundationApi
import androidx.compose.foundation.background
import androidx.compose.foundation.combinedClickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.layout.IntrinsicSize
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.CustomAccessibilityAction
import androidx.compose.ui.semantics.clearAndSetSemantics
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.customActions
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import com.teamsfast.core.html.LinkInline
import com.teamsfast.core.html.ParagraphBlock
import com.teamsfast.core.model.ChatMessage
import com.teamsfast.core.model.MessageState
import com.teamsfast.core.model.PresenceInfo
import com.teamsfast.core.model.ReactionChip
import java.time.ZoneId
import java.time.format.DateTimeFormatter

/** What a message row can do. The screen wires these to the view model. */
interface MessageActions {
    fun onMenu(message: ChatMessage)
    fun onReact(message: ChatMessage, chip: ReactionChip)
    fun onReactors(chip: ReactionChip)
    fun onReply(message: ChatMessage)
    fun onRetry(message: ChatMessage)
    fun onDiscard(message: ChatMessage)
}

private val timeFormat: DateTimeFormatter = DateTimeFormatter.ofPattern("HH:mm")

@Composable
fun DateSeparator(label: String) {
    Box(Modifier.fillMaxWidth().padding(vertical = 8.dp), contentAlignment = Alignment.Center) {
        Text(
            label,
            style = MaterialTheme.typography.labelMedium,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
            modifier = Modifier.clip(RoundedCornerShape(12.dp)).background(MaterialTheme.colorScheme.surfaceVariant).padding(horizontal = 10.dp, vertical = 2.dp),
        )
    }
}

@Composable
fun AvatarCircle(name: String?, key: String?, size: Dp, presence: PresenceKind? = null) {
    Box(Modifier.size(size)) {
        Box(
            Modifier.size(size).clip(CircleShape).background(Color(Avatars.color(key ?: name))),
            contentAlignment = Alignment.Center,
        ) {
            Text(Avatars.initials(name), color = Color.White, style = MaterialTheme.typography.labelMedium, fontWeight = FontWeight.SemiBold)
        }
        if (presence != null && presence != PresenceKind.Unknown) PresenceDot(presence, Modifier.align(Alignment.BottomEnd))
    }
}

@Composable
fun PresenceDot(kind: PresenceKind, modifier: Modifier = Modifier) {
    Box(
        modifier.size(11.dp).clip(CircleShape).background(MaterialTheme.colorScheme.background).padding(1.5.dp).clip(CircleShape)
            .background(Color(PresenceUi.argb(kind))).testTag("presence-" + kind.name),
    )
}

@OptIn(ExperimentalFoundationApi::class, ExperimentalLayoutApi::class)
@Composable
fun MessageItem(
    item: UiRow,
    presence: Map<String, PresenceInfo>,
    env: BodyEnvironment,
    actions: MessageActions,
    maxBubbleWidth: Dp,
    zone: ZoneId = ZoneId.systemDefault(),
) {
    val row = item.row
    val message = row.message
    val render = item.render
    Column(Modifier.fillMaxWidth()) {
        row.dateLabel?.let { DateSeparator(it) }
        if (row.isSystem) {
            Text(
                render.plainText,
                modifier = Modifier.fillMaxWidth().padding(vertical = 4.dp, horizontal = 24.dp),
                textAlign = TextAlign.Center,
                style = MaterialTheme.typography.labelMedium,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
            return@Column
        }

        val mine = row.isMine
        val time = remember(message.createdAt) { timeFormat.format(message.createdAt.atZone(zone)) }
        val bubbleColor = if (mine) MaterialTheme.colorScheme.primaryContainer else MaterialTheme.colorScheme.surfaceVariant
        val contentColor = if (mine) MaterialTheme.colorScheme.onPrimaryContainer else MaterialTheme.colorScheme.onSurfaceVariant
        val description = describe(item, time)
        val links = remember(render) { collectLinks(render) }

        Row(
            Modifier.fillMaxWidth().padding(top = if (row.showHeader) 6.dp else 1.dp),
            horizontalArrangement = if (mine) Arrangement.End else Arrangement.Start,
            verticalAlignment = Alignment.Top,
        ) {
            if (!mine) {
                Box(Modifier.width(36.dp)) {
                    if (row.showHeader) AvatarCircle(item.senderName, message.fromUserId, 30.dp, PresenceUi.kind(message.fromUserId?.let { presence[it.lowercase()] }).takeIf { it != PresenceKind.Unknown })
                }
            }
            Column(horizontalAlignment = if (mine) Alignment.End else Alignment.Start) {
                if (row.showHeader && !mine) {
                    Text(item.senderName, style = MaterialTheme.typography.labelLarge, fontWeight = FontWeight.SemiBold, maxLines = 1, overflow = TextOverflow.Ellipsis, modifier = Modifier.padding(start = 4.dp, bottom = 2.dp).width(maxBubbleWidth))
                }
                Surface(
                    color = bubbleColor,
                    contentColor = contentColor,
                    shape = RoundedCornerShape(topStart = 14.dp, topEnd = 14.dp, bottomStart = if (mine) 14.dp else 4.dp, bottomEnd = if (mine) 4.dp else 14.dp),
                    modifier = Modifier
                        .widthIn(max = maxBubbleWidth)
                        .testTag("bubble")
                        .combinedClickable(
                            onClick = { if (message.state == MessageState.Failed) actions.onRetry(message) },
                            onLongClick = { actions.onMenu(message) },
                            onLongClickLabel = "Message options",
                        )
                        .clearAndSetSemantics {
                            contentDescription = description
                            customActions = buildList {
                                if (message.canInteract) {
                                    add(CustomAccessibilityAction("Reply") { actions.onReply(message); true })
                                }
                                add(CustomAccessibilityAction("Message options") { actions.onMenu(message); true })
                                for (link in links.take(3)) add(CustomAccessibilityAction("Open link ${link.target.host.orEmpty()}") { env.onLink(link.target); true })
                                for (chip in render.chips) {
                                    add(CustomAccessibilityAction("Toggle reaction ${chip.emoji}") { if (!chip.isCustom) actions.onReact(message, chip); true })
                                }
                            }
                        },
                ) {
                    Column(Modifier.padding(horizontal = 10.dp, vertical = 6.dp)) {
                        render.quote?.let { QuoteHeader(it, contentColor) }
                        MessageBody(
                            blocks = render.document.blocks,
                            attachments = render.attachments,
                            env = env,
                            contentColor = if (message.isDeleted) contentColor.copy(alpha = 0.65f) else contentColor,
                        )
                        for (a in render.attachments.filter { it.name != null && render.document.blocks.none { b -> b is com.teamsfast.core.html.AttachmentRefBlock && b.attachmentId == it.id } }) {
                            AttachmentChip(a, contentColor)
                        }
                        Footer(message, time, contentColor, actions)
                    }
                }
                if (render.chips.isNotEmpty()) {
                    FlowRow(Modifier.padding(top = 2.dp).width(maxBubbleWidth), horizontalArrangement = Arrangement.spacedBy(4.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                        for (chip in render.chips) ReactionPill(chip, actions, message)
                    }
                }
            }
        }
    }
}

@Composable
private fun QuoteHeader(q: QuotedMessage, color: Color) {
    Row(Modifier.padding(bottom = 4.dp).height(IntrinsicSize.Min)) {
        Box(Modifier.width(3.dp).fillMaxHeight().background(color.copy(alpha = 0.5f)))
        Column(Modifier.padding(start = 6.dp)) {
            q.sender?.let { Text(it, style = MaterialTheme.typography.labelMedium, fontWeight = FontWeight.SemiBold, maxLines = 1, overflow = TextOverflow.Ellipsis) }
            Text(q.preview, style = MaterialTheme.typography.bodySmall, maxLines = 3, overflow = TextOverflow.Ellipsis)
        }
    }
}

@Composable
private fun Footer(message: ChatMessage, time: String, color: Color, actions: MessageActions) {
    Row(Modifier.padding(top = 2.dp), horizontalArrangement = Arrangement.spacedBy(6.dp), verticalAlignment = Alignment.CenterVertically) {
        val label = buildString {
            if (message.lastEditedAt != null && !message.isDeleted) append("edited · ")
            when (message.state) {
                MessageState.Pending -> append("Sending…")
                MessageState.Failed -> append("Failed · ")
                MessageState.Sent -> append(time)
            }
        }
        Text(label, style = MaterialTheme.typography.labelSmall, color = color.copy(alpha = 0.7f), fontStyle = if (message.lastEditedAt != null) FontStyle.Italic else FontStyle.Normal)
        if (message.state == MessageState.Failed) {
            TextButton(onClick = { actions.onRetry(message) }, contentPadding = androidx.compose.foundation.layout.PaddingValues(horizontal = 6.dp, vertical = 0.dp), modifier = Modifier.height(24.dp)) { Text("Retry", style = MaterialTheme.typography.labelSmall) }
            TextButton(onClick = { actions.onDiscard(message) }, contentPadding = androidx.compose.foundation.layout.PaddingValues(horizontal = 6.dp, vertical = 0.dp), modifier = Modifier.height(24.dp)) { Text("Discard", style = MaterialTheme.typography.labelSmall) }
        }
    }
}

@OptIn(ExperimentalFoundationApi::class)
@Composable
private fun ReactionPill(chip: ReactionChip, actions: MessageActions, message: ChatMessage) {
    val label = buildString {
        append(chip.emoji).append(' ').append(chip.count)
        if (chip.isMine) append(" · You")
    }
    Surface(
        shape = RoundedCornerShape(12.dp),
        color = if (chip.isMine) MaterialTheme.colorScheme.secondaryContainer else MaterialTheme.colorScheme.surface,
        border = BorderStroke(1.dp, if (chip.isMine) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.outlineVariant),
        modifier = Modifier.testTag("reaction-pill").combinedClickable(
            onClick = { if (!chip.isCustom) actions.onReact(message, chip) },
            onLongClick = { actions.onReactors(chip) },
            onClickLabel = if (chip.isCustom) null else "Toggle reaction",
            onLongClickLabel = "Show who reacted",
        ).semantics { contentDescription = chip.accessibleName },
    ) {
        Text(label, style = MaterialTheme.typography.labelMedium, modifier = Modifier.padding(horizontal = 8.dp, vertical = 3.dp))
    }
}

/** The text TalkBack reads for a bubble. Pure, so it is unit tested. */
internal fun describe(item: UiRow, time: String): String {
    val m = item.row.message
    val who = if (item.row.isMine) "You" else item.senderName
    val body = when {
        m.isDeleted -> MessageRender.DELETED_TEXT
        else -> item.render.plainText.ifBlank { "Attachment" }
    }
    return buildString {
        append(who).append(", ").append(time).append(". ")
        item.render.quote?.let { append("Reply to ").append(it.sender ?: "a message").append(": ").append(it.preview).append(". ") }
        append(body)
        if (m.lastEditedAt != null && !m.isDeleted) append(". Edited")
        when (m.state) {
            MessageState.Pending -> append(". Sending")
            MessageState.Failed -> append(". Failed to send")
            MessageState.Sent -> Unit
        }
        if (item.render.chips.isNotEmpty()) append(". Reactions: ").append(item.render.chips.joinToString("; ") { it.accessibleName })
    }
}

private fun collectLinks(render: MessageRender): List<LinkInline> {
    val out = ArrayList<LinkInline>()
    fun walk(blocks: List<com.teamsfast.core.html.MessageBlock>) {
        for (b in blocks) when (b) {
            is ParagraphBlock -> b.inlines.filterIsInstanceTo(out)
            is com.teamsfast.core.html.HeadingBlock -> b.inlines.filterIsInstanceTo(out)
            is com.teamsfast.core.html.QuoteBlock -> walk(b.blocks)
            is com.teamsfast.core.html.ListBlock -> b.items.forEach { walk(it) }
            else -> Unit
        }
    }
    walk(render.document.blocks)
    return out
}

