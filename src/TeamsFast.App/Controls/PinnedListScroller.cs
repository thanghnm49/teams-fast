using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TeamsFast.Core.Ui;

namespace TeamsFast.App.Controls;

/// <summary>
/// Keeps a message list at its newest message while the user is at the bottom, and leaves it alone otherwise.
/// The decisions live in <see cref="BottomPinTracker"/> (tested); this class only feeds it WPF events (scroll changes of the list's own
/// scroll viewer, wheel/key/scrollbar input) and performs the scrolling. One instance per list.
/// </summary>
public sealed class PinnedListScroller
{
    private readonly ListBox _list;
    private readonly BottomPinTracker _tracker = new();
    private ScrollViewer? _scroll;
    private bool _endQueued;

    public PinnedListScroller(ListBox list)
    {
        _list = list;
        list.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnScrollChanged));
        list.AddHandler(UIElement.PreviewMouseWheelEvent, new MouseWheelEventHandler((_, _) => NotifyUserScroll()), true);
        list.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler(OnKeyDown), true);
        list.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler(OnMouseDown), true);
        list.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, _) => _tracker.SetDragging(true)));
        list.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => _tracker.SetDragging(false)));
    }

    /// <summary>Raised after the pin state may have changed (argument: pinned).</summary>
    public event Action<bool>? PinnedChanged;

    /// <summary>Raised for every scroll event of the list's own scroll viewer (not the nested ones of code blocks).</summary>
    public event Action<ScrollViewer, ScrollChangedEventArgs>? Scrolled;

    public bool IsPinned => _tracker.IsPinned;

    public bool IsAnchoring => _tracker.IsAnchoring;

    public ScrollViewer? ScrollViewer => _scroll ??= FindFirst<ScrollViewer>(_list);

    /// <summary>A different conversation is shown: pinned again, no anchor, no stale input state.</summary>
    public void Reset()
    {
        _tracker.Reset();
        PinnedChanged?.Invoke(true);
    }

    /// <summary>The view model announced a new message (or the first load).</summary>
    public void RequestEnd(bool fromMe)
    {
        var action = _tracker.RequestEnd(fromMe);
        PinnedChanged?.Invoke(_tracker.IsPinned);
        if (action == PinAction.ScrollToEnd)
        {
            QueueScrollToEnd();
        }
    }

    /// <summary>"Jump to latest" button or Ctrl+End.</summary>
    public void JumpToLatest()
    {
        _tracker.JumpToLatest();
        PinnedChanged?.Invoke(true);
        QueueScrollToEnd();
    }

    /// <summary>Wheel, key or scrollbar input happened (also used by the benchmark driver, whose programmatic scrolls stand in for the user).</summary>
    public void NotifyUserScroll()
    {
        _tracker.OnUserScrollIntent();

        // The scroll caused by this input is reported during the next layout pass, long before Background priority.
        _list.Dispatcher.BeginInvoke(DispatcherPriority.Background, _tracker.ClearUserScrollIntent);
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End or Key.Left or Key.Right)
        {
            NotifyUserScroll();
        }
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        for (var d = e.OriginalSource as DependencyObject; d is not null && !ReferenceEquals(d, _list); d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
        {
            if (d is ScrollBar)
            {
                NotifyUserScroll();
                return;
            }
        }
    }

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // ScrollChanged bubbles from nested scroll viewers too (code blocks): only the list's own one counts.
        if (e.OriginalSource is not ScrollViewer sv || !ReferenceEquals(sv, ScrollViewer))
        {
            return;
        }

        var action = _tracker.OnScroll(sv.VerticalOffset, sv.ScrollableHeight, e.VerticalChange, e.ExtentHeightChange, e.ViewportHeightChange);
        PinnedChanged?.Invoke(_tracker.IsPinned);
        if (action == PinAction.ScrollToEnd)
        {
            QueueScrollToEnd();
        }

        Scrolled?.Invoke(sv, e);
    }

    private void QueueScrollToEnd()
    {
        if (_endQueued)
        {
            return;
        }

        _endQueued = true;
        _list.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _endQueued = false;
            if (_tracker.IsPinned && _list.Items.Count > 0)
            {
                _list.ScrollIntoView(_list.Items[^1]);
                ScrollViewer?.ScrollToEnd();
            }
        });
    }

    /// <summary>
    /// Runs <paramref name="load"/>, which adds older messages above the first one in view, and keeps that message where it was on screen.
    /// If nothing was added the anchor is simply dropped.
    /// </summary>
    public async Task RunAnchoredAsync(Func<Task> load)
    {
        var anchor = CaptureAnchor();
        _tracker.BeginAnchor();
        var added = 0;
        try
        {
            await load();
            added = anchor is null ? 0 : Math.Max(0, _list.Items.IndexOf(anchor.Item));
            if (added > 0)
            {
                await _list.Dispatcher.InvokeAsync(
                    () =>
                    {
                        using var perf = Services.PerfCounters.Measure("history.anchor_restore");
                        Restore(anchor!);
                    },
                    DispatcherPriority.Loaded);
            }
        }
        finally
        {
            _tracker.EndAnchor(added);
        }
    }

    private sealed record Anchor(object Item, double Top);

    private Anchor? CaptureAnchor()
    {
        if (ScrollViewer is not { ScrollableHeight: > 0 } sv || FindFirst<VirtualizingStackPanel>(sv) is not { } panel)
        {
            return null;
        }

        Anchor? best = null;
        var bestIndex = int.MaxValue;
        foreach (UIElement child in panel.Children)
        {
            var index = _list.ItemContainerGenerator.IndexFromContainer(child);
            if (index < 0 || index >= bestIndex || child is not FrameworkElement fe)
            {
                continue;
            }

            var top = fe.TranslatePoint(default, sv).Y;
            if (top + fe.ActualHeight > 0)
            {
                bestIndex = index;
                best = new Anchor(_list.Items[index], top);
            }
        }

        return best;
    }

    private void Restore(Anchor anchor)
    {
        if (ScrollViewer is not { } sv)
        {
            return;
        }

        for (var pass = 0; pass < 3; pass++)
        {
            Services.PerfCounters.Increment("history.restore_pass");
            var index = _list.Items.IndexOf(anchor.Item);
            if (index < 0)
            {
                return;
            }

            var container = _list.ItemContainerGenerator.ContainerFromIndex(index) as FrameworkElement;
            if (container is null)
            {
                _list.ScrollIntoView(anchor.Item);
                _list.UpdateLayout();
                container = _list.ItemContainerGenerator.ContainerFromIndex(index) as FrameworkElement;
                if (container is null)
                {
                    return;
                }
            }

            var delta = container.TranslatePoint(default, sv).Y - anchor.Top;
            Services.PerfCounters.Record("history.restore_delta_px", Math.Abs(delta));
            if (Math.Abs(delta) < 1)
            {
                return;
            }

            using (Services.PerfCounters.Measure("history.restore_layout"))
            {
                sv.ScrollToVerticalOffset(sv.VerticalOffset + delta);
                _list.UpdateLayout();
            }
        }
    }

    private static T? FindFirst<T>(DependencyObject root)
        where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T t)
            {
                return t;
            }

            if (FindFirst<T>(child) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
