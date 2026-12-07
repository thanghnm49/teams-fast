package com.teamsfast.app.conversation

import androidx.compose.foundation.background
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.IntrinsicSize
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.AnnotatedString
import androidx.compose.ui.text.LinkAnnotation
import androidx.compose.ui.text.SpanStyle
import androidx.compose.ui.text.TextLinkStyles
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.buildAnnotatedString
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextDecoration
import androidx.compose.ui.text.withLink
import androidx.compose.ui.text.withStyle
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import coil3.ImageLoader
import coil3.compose.AsyncImage
import coil3.request.ImageRequest
import com.teamsfast.app.images.ChatImageRequest
import com.teamsfast.app.images.ImageSizeMemo
import com.teamsfast.core.html.AttachmentRefBlock
import com.teamsfast.core.html.CodeBlock
import com.teamsfast.core.html.HeadingBlock
import com.teamsfast.core.html.ImageInline
import com.teamsfast.core.html.LineBreakInline
import com.teamsfast.core.html.LinkInline
import com.teamsfast.core.html.ListBlock
import com.teamsfast.core.html.MentionInline
import com.teamsfast.core.html.MessageBlock
import com.teamsfast.core.html.MessageInline
import com.teamsfast.core.html.ParagraphBlock
import com.teamsfast.core.html.QuoteBlock
import com.teamsfast.core.html.RuleBlock
import com.teamsfast.core.html.SafeUri
import com.teamsfast.core.html.TableBlock
import com.teamsfast.core.html.TextInline
import com.teamsfast.core.html.TextStyle as Flags
import com.teamsfast.core.model.MessageAttachment
import com.teamsfast.core.ui.InlineImageSizing

/** Link and image services of the body renderer. */
class BodyEnvironment(
    val imageLoader: ImageLoader?,
    /** Called only with URLs that passed [com.teamsfast.core.html.UrlPolicy.tryGetSafeLink]. */
    val onLink: (SafeUri) -> Unit,
    val maxImageWidth: Dp,
    val maxImageHeight: Dp = 320.dp,
)

/** Native rendering of a sanitized [com.teamsfast.core.html.MessageDocument]: only whitelisted constructs reach this code. */
@Composable
fun MessageBody(
    blocks: List<MessageBlock>,
    attachments: List<MessageAttachment>,
    env: BodyEnvironment,
    contentColor: Color,
    modifier: Modifier = Modifier,
    textStyle: TextStyle = MaterialTheme.typography.bodyLarge,
) {
    Column(modifier, verticalArrangement = Arrangement.spacedBy(4.dp)) {
        for (block in blocks) Block(block, attachments, env, contentColor, textStyle)
    }
}

@Composable
private fun Block(block: MessageBlock, attachments: List<MessageAttachment>, env: BodyEnvironment, color: Color, style: TextStyle) {
    when (block) {
        is ParagraphBlock -> Inlines(block.inlines, env, color, style)
        is HeadingBlock -> Inlines(
            block.inlines, env, color,
            style.copy(fontWeight = FontWeight.Bold, fontSize = when (block.level) { 1 -> 22.sp; 2 -> 20.sp; else -> 18.sp }),
        )
        is QuoteBlock -> Row(Modifier.height(IntrinsicSize.Min)) {
            Box(Modifier.width(3.dp).fillMaxHeight().background(color.copy(alpha = 0.45f)))
            Column(Modifier.padding(start = 8.dp), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                for (inner in block.blocks) Block(inner, attachments, env, color.copy(alpha = 0.85f), style)
            }
        }
        is CodeBlock -> Box(
            Modifier.fillMaxWidth().clip(RoundedCornerShape(6.dp)).background(color.copy(alpha = 0.10f)).horizontalScroll(rememberScrollState()).padding(8.dp),
        ) {
            Text(block.text, color = color, fontFamily = FontFamily.Monospace, fontSize = 13.sp, softWrap = false)
        }
        is ListBlock -> Column(verticalArrangement = Arrangement.spacedBy(2.dp)) {
            block.items.forEachIndexed { index, item ->
                Row {
                    Text(if (block.ordered) "${index + 1}." else "•", color = color, style = style, modifier = Modifier.width(24.dp))
                    Column(Modifier.weight(1f)) { for (inner in item) Block(inner, attachments, env, color, style) }
                }
            }
        }
        is TableBlock -> Column(Modifier.horizontalScroll(rememberScrollState())) {
            for (row in block.rows) {
                Row {
                    for (cell in row) Box(Modifier.width(110.dp).padding(2.dp)) { Inlines(cell, env, color, style) }
                }
            }
        }
        RuleBlock -> HorizontalDivider(color = color.copy(alpha = 0.4f), modifier = Modifier.padding(vertical = 4.dp))
        is AttachmentRefBlock -> {
            val attachment = attachments.firstOrNull { it.id == block.attachmentId }
            if (attachment != null && attachment.contentType != "messageReference") AttachmentChip(attachment, color)
        }
    }
}

@Composable
fun AttachmentChip(attachment: MessageAttachment, color: Color) {
    val name = attachment.name ?: "Attachment"
    Text(
        "📎 $name",
        color = color,
        style = MaterialTheme.typography.bodyMedium,
        modifier = Modifier.clip(RoundedCornerShape(6.dp)).background(color.copy(alpha = 0.10f)).padding(horizontal = 8.dp, vertical = 4.dp)
            .semantics { contentDescription = "Attachment $name" },
    )
}

private sealed interface Segment {
    class Text(val inlines: List<MessageInline>) : Segment
    class Image(val image: ImageInline) : Segment
}

/** Text runs and inline images, in order: an image is a block of its own inside the paragraph. */
private fun split(inlines: List<MessageInline>): List<Segment> {
    val out = ArrayList<Segment>()
    var run = ArrayList<MessageInline>()
    for (i in inlines) {
        if (i is ImageInline) {
            if (run.isNotEmpty()) out += Segment.Text(run)
            run = ArrayList()
            out += Segment.Image(i)
        } else run += i
    }
    if (run.isNotEmpty()) out += Segment.Text(run)
    return out
}

@Composable
private fun Inlines(inlines: List<MessageInline>, env: BodyEnvironment, color: Color, style: TextStyle) {
    val segments = remember(inlines) { split(inlines) }
    val linkColor = MaterialTheme.colorScheme.primary
    val mentionColor = MaterialTheme.colorScheme.primary
    Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
        for (segment in segments) {
            when (segment) {
                is Segment.Text -> {
                    val text = remember(segment, color, linkColor) { annotate(segment.inlines, color, linkColor, mentionColor, env.onLink) }
                    if (text.isNotEmpty()) Text(text, color = color, style = style)
                }
                is Segment.Image -> InlineImage(segment.image, env)
            }
        }
    }
}

/** Builds the styled text of a run of inlines. Links go through [onLink], which is only given policy-checked URLs. */
fun annotate(inlines: List<MessageInline>, color: Color, linkColor: Color, mentionColor: Color, onLink: (SafeUri) -> Unit): AnnotatedString = buildAnnotatedString {
    for (inline in inlines) {
        when (inline) {
            is TextInline -> withStyle(spanOf(inline.style, color)) { append(inline.text) }
            is LinkInline -> {
                val link = LinkAnnotation.Clickable(
                    tag = inline.target.text,
                    styles = TextLinkStyles(SpanStyle(color = linkColor, textDecoration = TextDecoration.Underline)),
                    linkInteractionListener = { onLink(inline.target) },
                )
                withLink(link) { withStyle(spanOf(inline.style, color).copy(color = linkColor)) { append(inline.text) } }
            }
            is MentionInline -> withStyle(SpanStyle(fontWeight = FontWeight.Bold, color = mentionColor, background = mentionColor.copy(alpha = 0.14f))) {
                append("@")
                append(inline.text)
            }
            LineBreakInline -> append('\n')
            is ImageInline -> Unit
        }
    }
}

private fun spanOf(flags: Int, color: Color): SpanStyle {
    if (flags == Flags.NONE) return SpanStyle()
    val decorations = ArrayList<TextDecoration>(2)
    if (Flags.has(flags, Flags.UNDERLINE)) decorations += TextDecoration.Underline
    if (Flags.has(flags, Flags.STRIKE)) decorations += TextDecoration.LineThrough
    return SpanStyle(
        fontWeight = if (Flags.has(flags, Flags.BOLD)) FontWeight.Bold else null,
        fontStyle = if (Flags.has(flags, Flags.ITALIC)) FontStyle.Italic else null,
        textDecoration = if (decorations.isEmpty()) null else TextDecoration.combine(decorations),
        fontFamily = if (Flags.has(flags, Flags.CODE)) FontFamily.Monospace else null,
        background = if (Flags.has(flags, Flags.CODE)) color.copy(alpha = 0.12f) else Color.Unspecified,
    )
}

@Composable
private fun InlineImage(image: ImageInline, env: BodyEnvironment) {
    val url = image.source.text
    var remembered by remember(url) { mutableStateOf(ImageSizeMemo.get(url)) }
    val size = InlineImageSizing.placeholder(image.width, image.height, remembered, env.maxImageWidth.value.toDouble(), env.maxImageHeight.value.toDouble())
    val context = LocalContext.current
    val description = image.alt?.takeIf { it.isNotBlank() } ?: "Image"
    val loader = env.imageLoader
    if (loader == null) {
        Text("[$description]", style = MaterialTheme.typography.bodyMedium)
        return
    }
    var failed by remember(url) { mutableStateOf(false) }
    if (failed) {
        Text("[$description – could not load]", style = MaterialTheme.typography.bodyMedium)
        return
    }
    AsyncImage(
        model = ImageRequest.Builder(context).data(ChatImageRequest(url, image.requiresAuthentication)).build(),
        imageLoader = loader,
        contentDescription = description,
        contentScale = ContentScale.Fit,
        alignment = Alignment.CenterStart,
        modifier = Modifier.size(width = size.width.dp, height = size.height.dp).clip(RoundedCornerShape(6.dp)),
        onSuccess = { state ->
            val w = state.result.image.width
            val h = state.result.image.height
            if (image.width == null || image.height == null) {
                ImageSizeMemo.put(url, w, h)
                remembered = w to h
            }
        },
        onError = { failed = true },
    )
}
