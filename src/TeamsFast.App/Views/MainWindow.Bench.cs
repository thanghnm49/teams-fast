#if DEBUG
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TeamsFast.App.Services;
using TeamsFast.App.ViewModels;

namespace TeamsFast.App.Views;

/// <summary>
/// DEVELOPMENT ONLY (Debug builds, <c>--dev-preview --bench-scroll</c>): drives the real message and chat lists
/// and measures layout cost per scroll step, frame intervals and CPU. Results feed BENCHMARKS.md.
/// </summary>
public partial class MainWindow
{
    private ScrollViewer? EnsureScrollViewer() => _messageScroller.ScrollViewer;

    internal async Task<string> RunScrollBenchmarkAsync()
    {
        await Task.Delay(2000); // let the first page, presence and avatars settle
        var messages = EnsureScrollViewer();
        var chats = VisualTreeHelperFind<ScrollViewer>(ChatList);
        if (messages is null || chats is null)
        {
            return "bench.scroll unavailable (no scroll viewer)";
        }

        var frames = new List<double>();
        var last = TimeSpan.Zero;
        void OnRendering(object? s, EventArgs e)
        {
            var t = ((RenderingEventArgs)e).RenderingTime;
            if (last != TimeSpan.Zero && t != last)
            {
                frames.Add((t - last).TotalMilliseconds);
            }

            last = t;
        }

        PerfCounters.Reset();
        var proc = Process.GetCurrentProcess();
        var cpuStart = proc.TotalProcessorTime;
        var wall = Stopwatch.StartNew();
        var msgLayout = new List<double>();
        var chatLayout = new List<double>();
        var prependFrames = 0;
        var prependOver33 = 0;
        var prependMax = 0.0;
        CompositionTarget.Rendering += OnRendering;
        try
        {
            // Scroll up through history (triggers incremental "load older" pages), then back down.
            for (var i = 0; i < 600; i++)
            {
                _messageScroller.NotifyUserScroll(); // programmatic steps stand in for the wheel: not content growth
                msgLayout.Add(Step(messages, -60));
                if (messages.VerticalOffset <= 0)
                {
                    var from = frames.Count;
                    TryLoadOlder(messages); // same path as a wheel-up at the top
                    await Task.Delay(150);
                    var window = frames.Skip(from).ToList(); // frames during the load and the anchored prepend
                    prependFrames += window.Count;
                    prependOver33 += window.Count(f => f > 33.4);
                    prependMax = Math.Max(prependMax, window.Count == 0 ? 0 : window.Max());
                }
                else
                {
                    await Task.Delay(16);
                }
            }

            for (var i = 0; i < 2000 && messages.VerticalOffset < messages.ScrollableHeight; i++)
            {
                _messageScroller.NotifyUserScroll();
                msgLayout.Add(Step(messages, 90));
                await Task.Delay(16);
            }

            for (var i = 0; i < 120; i++)
            {
                chatLayout.Add(Step(chats, i < 60 ? 40 : -40));
                await Task.Delay(16);
            }
        }
        finally
        {
            CompositionTarget.Rendering -= OnRendering;
        }

        proc.Refresh();
        var cpuMs = (proc.TotalProcessorTime - cpuStart).TotalMilliseconds;
        return string.Create(CultureInfo.InvariantCulture,
            $"bench.scroll messages_loaded={MessageList.Items.Count} msg_steps={msgLayout.Count} msg_layout_ms p50={P(msgLayout, 50):F2} p95={P(msgLayout, 95):F2} max={msgLayout.Max():F2} " +
            $"chat_steps={chatLayout.Count} chat_layout_ms p50={P(chatLayout, 50):F2} p95={P(chatLayout, 95):F2} max={chatLayout.Max():F2} " +
            $"frames={frames.Count} frame_ms p50={P(frames, 50):F1} p95={P(frames, 95):F1} over33ms={frames.Count(f => f > 33.4)} " +
            $"prepend_frames={prependFrames} prepend_over33ms={prependOver33} prepend_max_ms={prependMax:F1} " +
            $"cpu_ms={cpuMs:F0} wall_ms={wall.ElapsedMilliseconds} cpu_pct_one_core={100 * cpuMs / wall.ElapsedMilliseconds:F1} " +
            $"ws_mb={proc.WorkingSet64 / 1048576.0:F1} private_mb={proc.PrivateMemorySize64 / 1048576.0:F1} managed_mb={GC.GetTotalMemory(false) / 1048576.0:F1} | {PerfCounters.Snapshot()}");
    }

    /// <summary>
    /// <c>--bench-scroll-hover</c>: scrolls the message list with real wheel input (<c>SendInput</c>) while the cursor rests over it, so the
    /// hover bar, mouse-over triggers and the real input path (wheel handlers, pin tracker, history paging) take part. Up until the history is
    /// exhausted or 700 notches, then back down to the newest message. Records frame intervals.
    /// </summary>
    internal async Task<string> RunHoverScrollBenchmarkAsync()
    {
        await Task.Delay(2000);
        if (EnsureScrollViewer() is not { } messages)
        {
            return "bench.scroll_hover unavailable (no scroll viewer)";
        }

        WindowState = WindowState.Normal;
        Topmost = true; // above whatever else is on screen, so the real wheel input lands on this window
        await Task.Delay(500);
        var center = MessageList.PointToScreen(new Point(MessageList.ActualWidth / 2, MessageList.ActualHeight / 2));
        var cursorSet = NativeBench.SetCursorPos((int)center.X, (int)center.Y);
        await Task.Delay(200);
        NativeBench.GetCursorPos(out var cursor);
        var sent = NativeBench.Wheel(0);

        var frames = new List<double>();
        var last = TimeSpan.Zero;
        void OnRendering(object? s, EventArgs e)
        {
            var t = ((RenderingEventArgs)e).RenderingTime;
            if (last != TimeSpan.Zero && t != last)
            {
                frames.Add((t - last).TotalMilliseconds);
            }

            last = t;
        }

        PerfCounters.Reset();
        var proc = Process.GetCurrentProcess();
        var cpuStart = proc.TotalProcessorTime;
        var wall = Stopwatch.StartNew();
        var notchesUp = 0;
        var notchesDown = 0;
        var idleAtTop = 0;
        var maxLoaded = 0;
        var probe = string.Empty;
        var wheelEvents = 0;
        MessageList.PreviewMouseWheel += (_, _) => wheelEvents++;
        CompositionTarget.Rendering += OnRendering;
        try
        {
            while (notchesUp < 700 && idleAtTop < 8)
            {
                EnsureHover();
                NativeBench.Wheel(120);
                notchesUp++;
                await Task.Delay(20);
                if (notchesUp == 10)
                {
                    probe = $"over={System.Windows.Input.Mouse.DirectlyOver?.GetType().Name} offset10={messages.VerticalOffset:F0} pinned={_messageScroller.IsPinned} wheel_events={wheelEvents}";
                }
                maxLoaded = Math.Max(maxLoaded, MessageList.Items.Count);
                idleAtTop = messages.VerticalOffset <= 0 && !(_conversation?.HasMoreHistory ?? false) ? idleAtTop + 1 : 0;
            }

            while (notchesDown < 1500 && messages.VerticalOffset < messages.ScrollableHeight - 1)
            {
                EnsureHover();
                NativeBench.Wheel(-120);
                notchesDown++;
                await Task.Delay(20);
            }
        }
        finally
        {
            CompositionTarget.Rendering -= OnRendering;
        }

        proc.Refresh();
        var cpuMs = (proc.TotalProcessorTime - cpuStart).TotalMilliseconds;
        var foreground = NativeBench.GetForegroundWindow() == new System.Windows.Interop.WindowInteropHelper(this).Handle;
        return string.Create(CultureInfo.InvariantCulture,
            $"bench.scroll_hover foreground={foreground} active={IsActive} state={WindowState} list_mouse_over={MessageList.IsMouseOver} cursor_set={cursorSet} cursor=({cursor.X},{cursor.Y}) want=({center.X:F0},{center.Y:F0}) sendinput={sent} probe=[{probe}] wheel_total={wheelEvents} notches_up={notchesUp} notches_down={notchesDown} max_loaded={maxLoaded} messages_loaded={MessageList.Items.Count} offset={messages.VerticalOffset:F0}/{messages.ScrollableHeight:F0} has_more={_conversation?.HasMoreHistory} " +
            $"frames={frames.Count} frame_ms p50={P(frames, 50):F1} p95={P(frames, 95):F1} p99={P(frames, 99):F1} max={(frames.Count == 0 ? 0 : frames.Max()):F1} over33ms={frames.Count(f => f > 33.4)} over50ms={frames.Count(f => f > 50)} " +
            $"cpu_ms={cpuMs:F0} wall_ms={wall.ElapsedMilliseconds} cpu_pct_one_core={100 * cpuMs / wall.ElapsedMilliseconds:F1} " +
            $"private_mb={proc.PrivateMemorySize64 / 1048576.0:F1} managed_mb={GC.GetTotalMemory(false) / 1048576.0:F1}");
    }

    /// <summary>
    /// <c>--bench-chats=N</c>: opens N chats one after another (each scrolled to the top once so history pages load), returns to
    /// the first, then reports switch times, the sidebar counters and how many message view models survive a full GC. Only the
    /// open conversation should still be alive; anything more is a leak.
    /// </summary>
    internal async Task<string> RunChatSwitchBenchmarkAsync(int count)
    {
        await Task.Delay(2000);
        PerfCounters.Reset();
        var chats = _shell.SidebarItems.OfType<ChatListItemViewModel>().Take(count).ToList();
        if (chats.Count == 0)
        {
            return "bench.chats unavailable (no chats in the sidebar)";
        }

        var before = GC.GetTotalMemory(forceFullCollection: true);
        var switches = new List<double>();
        foreach (var chat in chats.Append(chats[0]))
        {
            var sw = Stopwatch.StartNew();
            _shell.SelectedChat = chat;
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            switches.Add(sw.Elapsed.TotalMilliseconds);
            if (EnsureScrollViewer() is { } sv)
            {
                for (var i = 0; i < 6; i++)
                {
                    sv.ScrollToTop();
                    TryLoadOlder(sv);
                    await Task.Delay(120);
                }

                sv.ScrollToEnd();
            }

            await Task.Delay(150);
        }

        await Task.Delay(500);
        var live = LiveObjects.CountAfterGc();
        var after = GC.GetTotalMemory(forceFullCollection: false);
        var proc = Process.GetCurrentProcess();
        proc.Refresh();
        return string.Create(CultureInfo.InvariantCulture,
            $"bench.chats opened={chats.Count} switches={switches.Count} switch_ms p50={P(switches, 50):F1} p95={P(switches, 95):F1} max={switches.Max():F1} " +
            $"open_messages={MessageList.Items.Count} live_streams={live.GetValueOrDefault("MessageStream")} live_message_vms={live.GetValueOrDefault("MessageViewModel")} " +
            $"managed_mb_before={before / 1048576.0:F1} managed_mb_after_gc={after / 1048576.0:F1} private_mb={proc.PrivateMemorySize64 / 1048576.0:F1} " +
            $"images={ImageCache.Current?.DescribeUsage() ?? "n/a"} | {PerfCounters.Snapshot()}");
    }

    /// <summary>
    /// <c>--dev-team --bench-threads=N</c>: opens N threads of the open channel one after another, then reports how many
    /// message streams survive a full GC (the channel and the last thread should; earlier threads should not).
    /// </summary>
    internal async Task<string> RunThreadSwitchBenchmarkAsync(int count)
    {
        await Task.Delay(2000);
        if (_shell.Conversation is not ChannelViewModel channel)
        {
            return "bench.threads unavailable (no channel open)";
        }

        var roots = channel.Messages.Where(m => !m.IsSystem).TakeLast(count).ToList();
        var switches = new List<double>();
        foreach (var root in roots)
        {
            var sw = Stopwatch.StartNew();
            channel.OpenThread(root);
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            switches.Add(sw.Elapsed.TotalMilliseconds);
            await Task.Delay(400);
        }

        var live = LiveObjects.CountAfterGc();
        return string.Create(CultureInfo.InvariantCulture,
            $"bench.threads opened={roots.Count} switch_ms p50={P(switches, 50):F1} max={(switches.Count == 0 ? 0 : switches.Max()):F1} " +
            $"live_streams={live.GetValueOrDefault("MessageStream")} live_message_vms={live.GetValueOrDefault("MessageViewModel")} " +
            $"channel_messages={channel.Messages.Count} thread_messages={channel.Thread?.Messages.Count ?? 0}");
    }

    /// <summary>Something else on the machine may minimize the window or move the cursor mid-run: put both back.</summary>
    private void EnsureHover()
    {
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
            Topmost = true;
        }

        if (!MessageList.IsMouseOver)
        {
            var c = MessageList.PointToScreen(new Point(MessageList.ActualWidth / 2, MessageList.ActualHeight / 2));
            NativeBench.SetCursorPos((int)c.X, (int)c.Y);
        }
    }

    private static double Step(ScrollViewer sv, double delta)
    {
        var sw = Stopwatch.StartNew();
        sv.ScrollToVerticalOffset(Math.Clamp(sv.VerticalOffset + delta, 0, sv.ScrollableHeight));
        sv.UpdateLayout();
        return sw.Elapsed.TotalMilliseconds;
    }

    private static double P(List<double> values, int percentile)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        var sorted = values.Order().ToList();
        return sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(percentile / 100.0 * sorted.Count) - 1)];
    }
}

internal static partial class NativeBench
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public uint Type;
        public uint Padding;
        public int Dx;
        public int Dy;
        public int MouseData;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    private const uint InputMouse = 0;
    private const uint MouseEventWheel = 0x0800;

    public static uint Wheel(int delta)
    {
        var input = new MouseInput { Type = InputMouse, MouseData = delta, Flags = MouseEventWheel };
        return SendInput(1, ref input, Marshal.SizeOf<MouseInput>());
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CursorPoint
    {
        public int X;
        public int Y;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetCursorPos(out CursorPoint point);

    [LibraryImport("user32.dll")]
    private static partial uint SendInput(uint count, ref MouseInput inputs, int size);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetCursorPos(int x, int y);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetForegroundWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    public static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll", EntryPoint = "keybd_event")]
    public static partial void KeyEvent(byte vk, byte scan, uint flags, nuint extra = 0);
}
#endif
