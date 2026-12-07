import Foundation

/// When an open chat counts as read: someone else's message is only "seen" while the app is in front and the list shows its end.
public enum ReadMarkPolicy {
    /// How long to wait after the last incoming message before telling the server (one call per burst).
    public static let debounce: TimeInterval = 1
    public static let debounceMilliseconds = 1000

    public static func shouldMarkRead(windowForeground: Bool, pinnedToBottom: Bool, hasUnseenFromOthers: Bool) -> Bool {
        windowForeground && pinnedToBottom && hasUnseenFromOthers
    }
}
