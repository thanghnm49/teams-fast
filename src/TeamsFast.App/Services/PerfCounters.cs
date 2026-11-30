using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace TeamsFast.App.Services;

/// <summary>
/// Cheap named timings (count, total, max) for UI-thread hot paths such as applying a chat-list poll. Read by the Debug
/// benchmarks and written to the log as <c>perf</c> lines; no content, ids or names are recorded.
/// </summary>
internal static class PerfCounters
{
    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, (int Count, double TotalMs, double MaxMs)> Timings = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, int> Counts = new(StringComparer.Ordinal);

    public static Scope Measure(string name) => new(name, Stopwatch.GetTimestamp());

    public static void Increment(string name)
    {
        lock (Gate)
        {
            Counts[name] = Counts.GetValueOrDefault(name) + 1;
        }
    }

    public static void Record(string name, double ms)
    {
        lock (Gate)
        {
            var (count, total, max) = Timings.GetValueOrDefault(name);
            Timings[name] = (count + 1, total + ms, Math.Max(max, ms));
        }
    }

    public static void Reset()
    {
        lock (Gate)
        {
            Timings.Clear();
            Counts.Clear();
        }
    }

    /// <summary>"sidebar.apply n=12 avg=0.41 max=1.20 …" for the log.</summary>
    public static string Snapshot()
    {
        lock (Gate)
        {
            var timings = Timings.OrderBy(t => t.Key, StringComparer.Ordinal)
                .Select(t => string.Create(CultureInfo.InvariantCulture, $"{t.Key} n={t.Value.Count} avg_ms={t.Value.TotalMs / t.Value.Count:F2} max_ms={t.Value.MaxMs:F2}"));
            var counts = Counts.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => string.Create(CultureInfo.InvariantCulture, $"{c.Key}={c.Value}"));
            return string.Join(" | ", timings.Concat(counts));
        }
    }

    public readonly struct Scope(string name, long start) : IDisposable
    {
        public void Dispose() => Record(name, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }
}

/// <summary>
/// Counts live instances of view models that should die with their conversation (Debug benchmarks: after switching through
/// 30 chats and a full GC only the open conversation should be alive). Weak references only; no effect on lifetime.
/// </summary>
internal static class LiveObjects
{
    private static readonly ConditionalWeakTable<object, string> Tracked = [];

    [Conditional("DEBUG")]
    public static void Track(object instance, string kind) => Tracked.AddOrUpdate(instance, kind);

    /// <summary>Live tracked instances per kind, after a full blocking GC.</summary>
    public static IReadOnlyDictionary<string, int> CountAfterGc()
    {
        for (var i = 0; i < 3; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }

        return Tracked.GroupBy(p => p.Value, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
    }
}
