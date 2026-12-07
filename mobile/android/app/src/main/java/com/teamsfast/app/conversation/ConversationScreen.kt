package com.teamsfast.app.conversation

import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import androidx.activity.compose.BackHandler
import androidx.compose.foundation.gestures.scrollBy
import androidx.compose.foundation.interaction.DragInteraction
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.consumeWindowInsets
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.LazyListState
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.ExtendedFloatingActionButton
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
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.setValue
import androidx.compose.runtime.snapshotFlow
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.input.nestedscroll.NestedScrollConnection
import androidx.compose.ui.input.nestedscroll.NestedScrollSource
import androidx.compose.ui.input.nestedscroll.nestedScroll
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LocalLifecycleOwner
import androidx.lifecycle.repeatOnLifecycle
import coil3.ImageLoader
import com.teamsfast.core.model.ChatMessage
import com.teamsfast.core.model.ReactionChip
import com.teamsfast.core.ui.BottomPinTracker
import com.teamsfast.core.ui.PinAction
import com.teamsfast.sync.SyncEngine
import kotlinx.coroutines.awaitCancellation
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.launch

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun ConversationScreen(vm: ConversationViewModel, engine: SyncEngine, imageLoader: ImageLoader?, onBack: () -> Unit) {
    val context = LocalContext.current
    val state by vm.state.collectAsState()
    val chat by vm.chat.collectAsState()
    val presence by vm.presence.collectAsState()
    val snackbar = remember { SnackbarHostState() }
    val lifecycle = LocalLifecycleOwner.current.lifecycle

    BackHandler(onBack = onBack)

    // Polling and presence run only while the screen is visible: no background work.
    LaunchedEffect(vm, engine, lifecycle) {
        lifecycle.repeatOnLifecycle(Lifecycle.State.STARTED) {
            vm.setForeground(true)
            try {
                coroutineScope {
                    launch { engine.messages.runOpenChat(vm.chatId) }
                    launch { engine.messages.presence.run() }
                    awaitCancellation()
                }
            } finally {
                vm.setForeground(false)
            }
        }
    }
    LaunchedEffect(vm) { vm.notices.collect { snackbar.showSnackbar(it) } }

    var menuFor by remember { mutableStateOf<String?>(null) }
    var confirmDelete by remember { mutableStateOf<ChatMessage?>(null) }
    var reactors by remember { mutableStateOf<ReactionChip?>(null) }

    val actions = remember(vm) {
        object : MessageActions {
            override fun onMenu(message: ChatMessage) { menuFor = message.id }
            override fun onReact(message: ChatMessage, chip: ReactionChip) = vm.toggleReaction(vm.current(message.id) ?: message, chip.reactionType)
            override fun onReactors(chip: ReactionChip) { reactors = chip }
            override fun onReply(message: ChatMessage) = vm.startReply(message)
            override fun onRetry(message: ChatMessage) = vm.retry(message)
            override fun onDiscard(message: ChatMessage) = vm.discard(message)
        }
    }

    val peer = chat?.peer(vm.myUserId)
    val peerPresence = PresenceUi.kind(peer?.userId?.let { presence[it.lowercase()] })
    val title = chat?.displayTitle(vm.myUserId) ?: "Chat"

    Scaffold(
        modifier = Modifier.fillMaxSize(),
        snackbarHost = { SnackbarHost(snackbar) },
        topBar = {
            TopAppBar(
                navigationIcon = {
                    IconButton(onClick = onBack, modifier = Modifier.semantics { contentDescription = "Back to chats" }.testTag("back")) { Text("←", style = MaterialTheme.typography.titleLarge) }
                },
                title = {
                    Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                        AvatarCircle(title, peer?.userId ?: chat?.id, 34.dp, peerPresence.takeIf { it != PresenceKind.Unknown })
                        Column {
                            Text(title, maxLines = 1, overflow = TextOverflow.Ellipsis, style = MaterialTheme.typography.titleMedium)
                            val sub = when {
                                peer != null && peerPresence != PresenceKind.Unknown -> PresenceUi.label(peerPresence)
                                (chat?.members?.size ?: 0) > 2 -> "${chat?.members?.size} members"
                                else -> null
                            }
                            if (sub != null) Text(sub, style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                        }
                    }
                },
            )
        },
    ) { padding ->
        Column(Modifier.fillMaxSize().padding(padding).consumeWindowInsets(padding).imePadding()) {
            Box(Modifier.weight(1f).testTag("message-list-area")) {
                MessageListView(vm, state, presence, imageLoader, actions, context)
            }
            Composer(
                state = state,
                candidates = vm::mentionCandidates,
                onSend = { text, picked -> vm.send(text, picked) },
                onSubmitEdit = { text, picked -> vm.submitEdit(text, picked) },
                onCancelReply = vm::cancelReply,
                onCancelEdit = vm::cancelEdit,
                editText = { m -> MessageRender.build(m, vm.myUserId, null).plainText },
            )
        }
    }

    val target = menuFor?.let { vm.current(it) }
    if (target != null) {
        val mine = target.isFrom(vm.myUserId)
        val text = MessageRender.build(target, vm.myUserId, null).plainText
        val options = MenuOptions.of(target, mine, text.isNotBlank())
        MessageMenu(
            options = options,
            onDismiss = { menuFor = null },
            onReact = { emoji -> menuFor = null; vm.toggleReaction(target, emoji) },
            onReply = { menuFor = null; vm.startReply(target) },
            onCopy = {
                menuFor = null
                (context.getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager).setPrimaryClip(ClipData.newPlainText("message", text))
            },
            onEdit = { menuFor = null; vm.startEdit(target) },
            onDelete = { menuFor = null; confirmDelete = target },
            onRetry = { menuFor = null; vm.retry(target) },
            onDiscard = { menuFor = null; vm.discard(target) },
        )
    } else if (menuFor != null) menuFor = null

    confirmDelete?.let { m ->
        ConfirmDelete(onConfirm = { confirmDelete = null; vm.delete(m) }, onDismiss = { confirmDelete = null })
    }
    reactors?.let { ReactorsDialog(it) { reactors = null } }
}

/** What the pin tracker needs to know about the list at one moment (all sizes in px, converted when fed to the tracker). */
private data class ListMetrics(
    val firstKey: Any?,
    val firstOffset: Int,
    val total: Int,
    val lastSize: Int,
    val viewport: Int,
    val remainingPx: Int,
    val scrolling: Boolean,
)

private fun LazyListState.metrics(): ListMetrics {
    val info = layoutInfo
    val total = info.totalItemsCount
    val last = info.visibleItemsInfo.lastOrNull()
    val first = info.visibleItemsInfo.firstOrNull()
    val remaining = when {
        last == null -> 0
        last.index < total - 1 -> FAR
        else -> (last.offset + last.size - (info.viewportEndOffset - info.afterContentPadding)).coerceAtLeast(0)
    }
    return ListMetrics(first?.key, first?.offset ?: 0, total, last?.size ?: 0, info.viewportEndOffset - info.viewportStartOffset, remaining, isScrollInProgress)
}

private const val FAR = 1_000_000

private suspend fun LazyListState.scrollToEnd() {
    val n = layoutInfo.totalItemsCount
    if (n == 0) return
    scrollToItem(n - 1)
    scrollBy(FAR.toFloat())
}

@Composable
private fun MessageListView(
    vm: ConversationViewModel,
    state: ConversationState,
    presence: Map<String, com.teamsfast.core.model.PresenceInfo>,
    imageLoader: ImageLoader?,
    actions: MessageActions,
    context: Context,
) {
    val listState = rememberLazyListState()
    val tracker = remember(vm) { BottomPinTracker() }
    var pinned by remember(vm) { mutableStateOf(true) }
    val density = LocalDensity.current
    val scope = rememberCoroutineScopeCompat()
    val current by rememberUpdatedState(state)

    fun publishPin() {
        if (tracker.isPinned != pinned) {
            pinned = tracker.isPinned
            vm.onPinnedChanged(pinned)
        }
    }

    val connection = remember(tracker) {
        object : NestedScrollConnection {
            override fun onPreScroll(available: Offset, source: NestedScrollSource): Offset {
                if (source == NestedScrollSource.UserInput) tracker.onUserScrollIntent()
                return Offset.Zero
            }
        }
    }

    // Touch drags unpin; programmatic scrolls never do.
    LaunchedEffect(listState, tracker) {
        listState.interactionSource.interactions.collect { i ->
            when (i) {
                is DragInteraction.Start -> tracker.setDragging(true)
                is DragInteraction.Stop, is DragInteraction.Cancel -> tracker.setDragging(false)
            }
        }
    }

    // Pinning: the tracker decides from scroll position, content growth and viewport changes (keyboard, images, new rows).
    LaunchedEffect(listState, tracker) {
        var previous: ListMetrics? = null
        snapshotFlow { listState.metrics() }.collect { m ->
            val p = previous
            previous = m
            val moved = p != null && (p.firstKey != m.firstKey || p.firstOffset != m.firstOffset)
            val extent = if (p == null) 0 else (m.total - p.total) + (m.lastSize - p.lastSize)
            val viewport = if (p == null) 0 else m.viewport - p.viewport
            val action = tracker.onScroll(
                offset = 0.0,
                scrollableHeight = with(density) { m.remainingPx.toDp().value.toDouble() },
                verticalChange = if (moved) 1.0 else 0.0,
                extentChange = extent.toDouble(),
                viewportChange = viewport.toDouble(),
            )
            if (!m.scrolling) tracker.clearUserScrollIntent()
            publishPin()
            if (action == PinAction.ScrollToEnd) listState.scrollToEnd()
        }
    }

    // New messages: mine always scroll, others only while pinned, else they are counted for the "new messages" button.
    LaunchedEffect(vm, tracker) {
        vm.events.collect { e ->
            when (e) {
                is ConversationEvent.Added -> {
                    val action = tracker.requestEnd(e.fromMe)
                    publishPin()
                    if (action == PinAction.ScrollToEnd) listState.scrollToEnd() else if (e.fromOthers > 0) vm.addNewCount(e.fromOthers)
                }
            }
        }
    }

    // Older history when the reader reaches the top; the list keeps the first visible message in place (keyed rows).
    LaunchedEffect(listState, tracker) {
        snapshotFlow { listState.firstVisibleItemIndex }.collect { index ->
            val s = current
            if (index <= LOAD_OLDER_AT && s.hasMoreHistory && !s.loadingOlder && !s.loading && s.rows.isNotEmpty()) {
                tracker.beginAnchor()
                val added = vm.loadOlder()
                tracker.endAnchor(added)
            }
        }
    }

    BoxWithConstraints(Modifier.fillMaxSize().nestedScroll(connection)) {
        val maxBubble = maxWidth * 0.8f
        val env = remember(imageLoader, maxBubble) {
            BodyEnvironment(imageLoader, onLink = { openLink(context, it) }, maxImageWidth = maxBubble - 20.dp)
        }
        if (state.loading) {
            CircularProgressIndicator(Modifier.align(Alignment.Center))
        } else if (state.rows.isEmpty()) {
            Text("No messages yet. Say hello!", Modifier.align(Alignment.Center), style = MaterialTheme.typography.bodyLarge)
        }
        LazyColumn(
            state = listState,
            modifier = Modifier.fillMaxSize().testTag("message-list"),
            contentPadding = PaddingValues(horizontal = 8.dp, vertical = 8.dp),
        ) {
            if (state.loadingOlder) {
                item(key = "loading-older") {
                    Box(Modifier.fillMaxWidth().padding(8.dp), contentAlignment = Alignment.Center) { CircularProgressIndicator(Modifier.size(24.dp), strokeWidth = 2.dp) }
                }
            }
            items(state.rows, key = { it.id }) { item ->
                MessageItem(item, presence, env, actions, maxBubble)
            }
        }
        if (!pinned) {
            val label = if (state.newCount > 0) "${state.newCount} new" else "Latest"
            ExtendedFloatingActionButton(
                onClick = {
                    tracker.jumpToLatest()
                    publishPin()
                    scope.launch { listState.scrollToEnd() }
                },
                modifier = Modifier.align(Alignment.BottomEnd).padding(12.dp).testTag("jump-to-latest").semantics {
                    contentDescription = if (state.newCount > 0) "${state.newCount} new messages, jump to latest" else "Jump to latest message"
                },
            ) { Text("↓ $label") }
        }
    }
}

@Composable
private fun rememberCoroutineScopeCompat() = androidx.compose.runtime.rememberCoroutineScope()

private const val LOAD_OLDER_AT = 3

