import Foundation

/// What the view should do after a scroll event or a request to show the newest message.
public enum PinAction: String, Equatable, Sendable {
    case none = "None"
    /// Scroll the list to its end (and keep following it).
    case scrollToEnd = "ScrollToEnd"
}

/// Decides when a message list follows its newest message ("pinned to the bottom") and when it leaves the reader alone
/// (port of BottomPinTracker.cs; pure logic, no UIKit). Content that merely grows (an inline image finishing its download, a
/// self-sizing correction, the keyboard) must not unpin the list. Rules:
/// - Only a scroll the user caused (drag, deceleration) can unpin the list.
/// - While pinned, anything else that moves the view off the end (extent or viewport change) scrolls back to the end.
/// - The user's own messages always pin again; other people's messages scroll only a pinned list.
/// - While older history is being prepended the tracker stays out of the way (`beginAnchor` / `endAnchor`).
public struct BottomPinTracker: Equatable, Sendable {
    /// Distance from the end, in points, that still counts as "at the bottom".
    public static let bottomTolerance: Double = 32

    private var userIntent = false
    private var dragging = false

    /// True while the list follows its newest message.
    public private(set) var isPinned = true
    /// True between `beginAnchor` and `endAnchor` (older history is being added above the view).
    public private(set) var isAnchoring = false

    public init() {}

    /// A new conversation was attached: pinned, no anchor, no stale user intent.
    public mutating func reset() {
        isPinned = true
        isAnchoring = false
        userIntent = false
        dragging = false
    }

    /// The user did something that scrolls. One-shot: call `clearUserScrollIntent` once the input has been processed.
    public mutating func userScrollIntent() {
        userIntent = true
    }

    /// Drops a one-shot intent that produced no scroll.
    public mutating func clearUserScrollIntent() {
        userIntent = false
    }

    /// The user's finger is dragging the list (true) or lifted (false).
    public mutating func setDragging(_ value: Bool) {
        dragging = value
    }

    /// A scroll event of the list. Returns `.scrollToEnd` when the view drifted off the end of a pinned list.
    public mutating func onScroll(offset: Double, scrollableHeight: Double, verticalChange: Double, extentChange: Double, viewportChange: Double) -> PinAction {
        if isAnchoring { return .none }

        let atBottom = offset >= scrollableHeight - Self.bottomTolerance
        if userIntent || dragging {
            if verticalChange != 0 || dragging {
                isPinned = atBottom
            }
            return .none
        }

        if isPinned {
            let changed = verticalChange != 0 || extentChange != 0 || viewportChange != 0
            return changed && offset < scrollableHeight - 0.5 ? .scrollToEnd : .none
        }

        // Unpinned and nobody scrolled: content shrank or the view grew so that it is at the end again.
        if atBottom {
            isPinned = true
        }
        return .none
    }

    /// A message was added (or the conversation was just loaded). My own messages always pin the list again;
    /// other people's scroll it only while it is pinned.
    public mutating func requestEnd(fromMe: Bool) -> PinAction {
        if fromMe {
            isPinned = true
            isAnchoring = false
            return .scrollToEnd
        }
        return isPinned && !isAnchoring ? .scrollToEnd : .none
    }

    /// The "jump to latest" button.
    public mutating func jumpToLatest() -> PinAction {
        isPinned = true
        isAnchoring = false
        return .scrollToEnd
    }

    /// Older history is about to be prepended above the first visible message.
    public mutating func beginAnchor() {
        isAnchoring = true
    }

    /// History finished loading. Returns true when rows were added above the anchor and the view must restore its position;
    /// false (nothing added, load failed) cancels the anchor.
    public mutating func endAnchor(rowsAddedAbove: Int) -> Bool {
        let restore = isAnchoring && rowsAddedAbove > 0
        isAnchoring = false
        return restore
    }
}
