package com.teamsfast.core.ui

/** When an open chat counts as read: someone else's message is only "seen" while the app is in front and the list shows its end. */
object ReadMarkPolicy {
    /** How long to wait after the last incoming message before telling the server (one call per burst). */
    const val DEBOUNCE_MILLIS = 1_000L

    fun shouldMarkRead(windowForeground: Boolean, pinnedToBottom: Boolean, hasUnseenFromOthers: Boolean): Boolean =
        windowForeground && pinnedToBottom && hasUnseenFromOthers
}
