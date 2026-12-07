package com.teamsfast.core.ui

/** What the view should do after a scroll event or a request to show the newest message. */
enum class PinAction { None, ScrollToEnd }

/**
 * Decides when a message list follows its newest message ("pinned to the bottom") and when it leaves the reader alone.
 * Pure logic, port of the desktop `BottomPinTracker`. Rules:
 * - Only a scroll the user caused (touch drag/fling) can unpin the list.
 * - While pinned, anything else that moves the view off the end (extent or viewport change) scrolls back to the end.
 * - The user's own messages always pin again; other people's messages scroll only a pinned list.
 * - While older history is being prepended the tracker stays out of the way ([beginAnchor] / [endAnchor]).
 */
class BottomPinTracker {
    private var userIntent = false
    private var dragging = false

    /** True while the list follows its newest message. */
    var isPinned: Boolean = true
        private set

    /** True between [beginAnchor] and [endAnchor] (older history is being added above the view). */
    var isAnchoring: Boolean = false
        private set

    /** A new conversation was attached: pinned, no anchor, no stale user intent. */
    fun reset() {
        isPinned = true
        isAnchoring = false
        userIntent = false
        dragging = false
    }

    /** The user did something that scrolls. One-shot: call [clearUserScrollIntent] once the input has been processed. */
    fun onUserScrollIntent() {
        userIntent = true
    }

    /** Drops a one-shot intent that produced no scroll. */
    fun clearUserScrollIntent() {
        userIntent = false
    }

    /** A drag is in progress (true) or ended (false). */
    fun setDragging(value: Boolean) {
        dragging = value
    }

    /** A scroll event of the list. Returns [PinAction.ScrollToEnd] when the view drifted off the end of a pinned list. */
    fun onScroll(offset: Double, scrollableHeight: Double, verticalChange: Double, extentChange: Double, viewportChange: Double): PinAction {
        if (isAnchoring) return PinAction.None

        val atBottom = offset >= scrollableHeight - BOTTOM_TOLERANCE
        if (userIntent || dragging) {
            if (verticalChange != 0.0 || dragging) isPinned = atBottom
            return PinAction.None
        }

        if (isPinned) {
            val changed = verticalChange != 0.0 || extentChange != 0.0 || viewportChange != 0.0
            return if (changed && offset < scrollableHeight - 0.5) PinAction.ScrollToEnd else PinAction.None
        }

        // Unpinned and nobody scrolled: content shrank or the window grew so that the view is at the end again.
        if (atBottom) isPinned = true
        return PinAction.None
    }

    /** A message was added (or the conversation was just loaded). My own messages always pin; other people's scroll only a pinned list. */
    fun requestEnd(fromMe: Boolean): PinAction {
        if (fromMe) {
            isPinned = true
            isAnchoring = false
            return PinAction.ScrollToEnd
        }
        return if (isPinned && !isAnchoring) PinAction.ScrollToEnd else PinAction.None
    }

    /** The "jump to latest" button. */
    fun jumpToLatest(): PinAction {
        isPinned = true
        isAnchoring = false
        return PinAction.ScrollToEnd
    }

    /** Older history is about to be prepended above the first visible message. */
    fun beginAnchor() {
        isAnchoring = true
    }

    /** History finished loading. True when rows were added above the anchor and the view must restore its position. */
    fun endAnchor(rowsAddedAbove: Int): Boolean {
        val restore = isAnchoring && rowsAddedAbove > 0
        isAnchoring = false
        return restore
    }

    companion object {
        /** Distance from the end, in device-independent pixels, that still counts as "at the bottom". */
        const val BOTTOM_TOLERANCE = 32.0
    }
}
