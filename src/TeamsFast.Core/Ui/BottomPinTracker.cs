namespace TeamsFast.Core.Ui;

/// <summary>What the view should do after a scroll event or a request to show the newest message.</summary>
public enum PinAction
{
    None = 0,

    /// <summary>Scroll the list to its end (and keep following it).</summary>
    ScrollToEnd = 1,
}

/// <summary>
/// Decides when a message list follows its newest message ("pinned to the bottom") and when it leaves the reader alone.
/// Pure logic, no WPF. The old rule recomputed "at the bottom" on every scroll event, so content that merely grew (an inline image
/// finishing its download, a virtualization height correction) unpinned the list and every later message was ignored.
/// Rules:
/// - Only a scroll the user caused (wheel, keys, scrollbar drag or click) can unpin the list.
/// - While pinned, anything else that moves the view off the end (extent or viewport change) scrolls back to the end.
/// - The user's own messages always pin again; other people's messages scroll only a pinned list.
/// - While older history is being prepended the tracker stays out of the way (<see cref="BeginAnchor"/> / <see cref="EndAnchor"/>).
/// </summary>
public sealed class BottomPinTracker
{
    /// <summary>Distance from the end, in device-independent pixels, that still counts as "at the bottom".</summary>
    public const double BottomTolerance = 32;

    private bool _userIntent;
    private bool _dragging;

    /// <summary>True while the list follows its newest message.</summary>
    public bool IsPinned { get; private set; } = true;

    /// <summary>True between <see cref="BeginAnchor"/> and <see cref="EndAnchor"/> (older history is being added above the view).</summary>
    public bool IsAnchoring { get; private set; }

    /// <summary>A new conversation was attached: pinned, no anchor, no stale user intent.</summary>
    public void Reset()
    {
        IsPinned = true;
        IsAnchoring = false;
        _userIntent = false;
        _dragging = false;
    }

    /// <summary>The user did something that scrolls (wheel, key, scrollbar click). One-shot: call <see cref="ClearUserScrollIntent"/> once the input has been processed.</summary>
    public void OnUserScrollIntent() => _userIntent = true;

    /// <summary>Drops a one-shot intent that produced no scroll (wheel at the end of the list).</summary>
    public void ClearUserScrollIntent() => _userIntent = false;

    /// <summary>The scrollbar thumb is being dragged (true) or was released (false).</summary>
    public void SetDragging(bool dragging) => _dragging = dragging;

    /// <summary>
    /// A ScrollChanged event of the list's own scroll viewer. Returns <see cref="PinAction.ScrollToEnd"/> when the view drifted off the end of a pinned list.
    /// </summary>
    public PinAction OnScroll(double offset, double scrollableHeight, double verticalChange, double extentChange, double viewportChange)
    {
        if (IsAnchoring)
        {
            return PinAction.None;
        }

        var atBottom = offset >= scrollableHeight - BottomTolerance;
        if (_userIntent || _dragging)
        {
            if (verticalChange != 0 || _dragging)
            {
                IsPinned = atBottom;
            }

            return PinAction.None;
        }

        if (IsPinned)
        {
            var changed = verticalChange != 0 || extentChange != 0 || viewportChange != 0;
            return changed && offset < scrollableHeight - 0.5 ? PinAction.ScrollToEnd : PinAction.None;
        }

        // Unpinned and nobody scrolled: content shrank or the window grew so that the view is at the end again.
        if (atBottom)
        {
            IsPinned = true;
        }

        return PinAction.None;
    }

    /// <summary>
    /// A message was added (or the conversation was just loaded). My own messages always pin the list again;
    /// other people's scroll it only while it is pinned.
    /// </summary>
    public PinAction RequestEnd(bool fromMe)
    {
        if (fromMe)
        {
            IsPinned = true;
            IsAnchoring = false;
            return PinAction.ScrollToEnd;
        }

        return IsPinned && !IsAnchoring ? PinAction.ScrollToEnd : PinAction.None;
    }

    /// <summary>The "jump to latest" button or Ctrl+End.</summary>
    public PinAction JumpToLatest()
    {
        IsPinned = true;
        IsAnchoring = false;
        return PinAction.ScrollToEnd;
    }

    /// <summary>Older history is about to be prepended above the first visible message.</summary>
    public void BeginAnchor() => IsAnchoring = true;

    /// <summary>
    /// History finished loading. Returns true when rows were added above the anchor and the view must restore its position;
    /// false (nothing added, load failed) cancels the anchor.
    /// </summary>
    public bool EndAnchor(int rowsAddedAbove)
    {
        var restore = IsAnchoring && rowsAddedAbove > 0;
        IsAnchoring = false;
        return restore;
    }
}
