package com.teamsfast.app.ui

import android.app.Activity
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LocalLifecycleOwner
import androidx.lifecycle.repeatOnLifecycle
import com.teamsfast.app.conversation.ConversationScreen
import com.teamsfast.app.conversation.ConversationViewModel
import com.teamsfast.app.newchat.NewChatScreen
import com.teamsfast.app.session.SessionState
import com.teamsfast.app.session.SessionViewModel
import com.teamsfast.sync.SyncEngine

/** Home (chat list) -> Conversation / New chat. The chat list keeps syncing underneath, so unread state stays live. */
@Composable
fun SignedInRoot(viewModel: SessionViewModel, state: SessionState.SignedIn, activity: Activity) {
    val engine by viewModel.engine.collectAsState()
    val images by viewModel.imageLoader.collectAsState()
    val current = engine
    if (current == null) {
        HomeScreen(viewModel, state, activity, onOpenChat = {}, onNewChat = {})
        return
    }
    // A new engine (account switch, sign-out and back in) starts again at the chat list.
    key(current) {
        SyncWhileStarted(current)
        var openChat by rememberSaveable { mutableStateOf<String?>(null) }
        var newChat by rememberSaveable { mutableStateOf(false) }
        val chatId = openChat
        when {
            newChat -> NewChatScreen(current, onCreated = { chat -> newChat = false; openChat = chat.id }, onBack = { newChat = false })
            chatId != null -> {
                val conversation = remember(current, chatId) { ConversationViewModel(current, chatId) }
                DisposableEffect(conversation) { onDispose { conversation.close() } }
                ConversationScreen(conversation, current, images, onBack = { openChat = null })
            }
            else -> HomeScreen(viewModel, state, activity, onOpenChat = { openChat = it }, onNewChat = { newChat = true })
        }
    }
}

/** Runs the chat list polling loop only while the app is visible: no background work. */
@Composable
private fun SyncWhileStarted(engine: SyncEngine) {
    val lifecycle = LocalLifecycleOwner.current.lifecycle
    LaunchedEffect(engine, lifecycle) {
        lifecycle.repeatOnLifecycle(Lifecycle.State.STARTED) { engine.run() }
    }
}
