namespace TeamsFast.Core.Ui;

/// <summary>When an open chat counts as read: someone else's message is only "seen" while the window is in front and the list shows its end.</summary>
public static class ReadMarkPolicy
{
    /// <summary>How long to wait after the last incoming message before telling the server (one call per burst).</summary>
    public static readonly TimeSpan Debounce = TimeSpan.FromSeconds(1);

    public static bool ShouldMarkRead(bool windowForeground, bool pinnedToBottom, bool hasUnseenFromOthers) =>
        windowForeground && pinnedToBottom && hasUnseenFromOthers;
}
