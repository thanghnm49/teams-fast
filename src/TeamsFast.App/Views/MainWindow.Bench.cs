#if DEBUG
using System.Diagnostics;
using System.Globalization;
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

        var proc = Process.GetCurrentProcess();
        var cpuStart = proc.TotalProcessorTime;
        var wall = Stopwatch.StartNew();
        var msgLayout = new List<double>();
        var chatLayout = new List<double>();
        CompositionTarget.Rendering += OnRendering;
        try
        {
            // Scroll up through history (triggers incremental "load older" pages), then back down.
            for (var i = 0; i < 600; i++)
            {
                msgLayout.Add(Step(messages, -60));
                if (messages.VerticalOffset <= 0)
                {
                    TryLoadOlder(messages); // same path as a wheel-up at the top
                    await Task.Delay(150);
                }
                else
                {
                    await Task.Delay(16);
                }
            }

            for (var i = 0; i < 2000 && messages.VerticalOffset < messages.ScrollableHeight; i++)
            {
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
            $"cpu_ms={cpuMs:F0} wall_ms={wall.ElapsedMilliseconds} cpu_pct_one_core={100 * cpuMs / wall.ElapsedMilliseconds:F1} " +
            $"ws_mb={proc.WorkingSet64 / 1048576.0:F1} private_mb={proc.PrivateMemorySize64 / 1048576.0:F1} managed_mb={GC.GetTotalMemory(false) / 1048576.0:F1}");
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
#endif
