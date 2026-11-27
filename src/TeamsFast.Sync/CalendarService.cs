using System.Net;
using Microsoft.Extensions.Logging;
using TeamsFast.Core.Abstractions;
using TeamsFast.Core.Models;
using TeamsFast.Graph;

namespace TeamsFast.Sync;

/// <summary>Result of one agenda refresh.</summary>
public enum CalendarStatus
{
    Ok = 0,

    /// <summary>403: Calendars.Read is not consented. Informational; polling stops until the next session.</summary>
    NotConsented = 1,

    /// <summary>Network, throttling or server error; the last events are kept and the next poll retries.</summary>
    Failed = 2,
}

/// <summary>
/// Read-only calendar agenda (today + 7 days) from GET /me/calendarView. Polls every <see cref="Interval"/> while the session
/// lives (the session exists only while signed in). Event subjects are never logged.
/// </summary>
public sealed class CalendarService : IAsyncDisposable
{
    private readonly GraphClient _graph;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly TimeZoneInfo _zone;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private Task? _loop;

    public CalendarService(GraphClient graph, ILogger<CalendarService> logger, TimeProvider? time = null, TimeZoneInfo? zone = null, TimeSpan? interval = null)
    {
        _graph = graph;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _zone = zone ?? TimeZoneInfo.Local;
        Interval = interval ?? TimeSpan.FromMinutes(5);
    }

    /// <summary>Raised after each refresh with the events of the window (on a background thread).</summary>
    public event EventHandler<IReadOnlyList<CalendarEvent>>? Updated;

    /// <summary>Raised when a refresh fails or the scope is missing.</summary>
    public event EventHandler<CalendarStatus>? StatusChanged;

    public TimeSpan Interval { get; }

    public IReadOnlyList<CalendarEvent> Events { get; private set; } = [];

    public CalendarStatus Status { get; private set; } = CalendarStatus.Ok;

    public void Start() => _loop ??= Task.Run(() => RunAsync(_cts.Token));

    /// <summary>Requests an immediate refresh (e.g. when the calendar view is opened).</summary>
    public void Refresh() => _wake.Release();

    /// <summary>One refresh; also used by tests.</summary>
    public async Task<CalendarStatus> RefreshOnceAsync(CancellationToken ct)
    {
        var (start, end) = CalendarAgenda.Window(_time.GetUtcNow(), _zone);
        try
        {
            var raw = await _graph.GetCalendarViewAsync(start, end, CalendarAgenda.PreferredZoneName(_zone), ct).ConfigureAwait(false);
            Events = raw.Select(e => GraphMapper.ToCalendarEvent(e, _zone)).OfType<CalendarEvent>().ToList();
            SetStatus(CalendarStatus.Ok);
            Updated?.Invoke(this, Events);
            _logger.LogDebug("Calendar refreshed: {Count} events", Events.Count);
        }
        catch (GraphServiceException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized && ex.Code is not "InvalidAuthenticationToken")
        {
            _logger.LogInformation("Calendar not available: {Status} {Code}", (int)ex.StatusCode, ex.Code);
            SetStatus(CalendarStatus.NotConsented);
        }
        catch (Exception ex) when (ex is GraphServiceException or HttpRequestException or AuthenticationRequiredException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogInformation("Calendar refresh failed: {Kind}", ex.GetType().Name);
            SetStatus(CalendarStatus.Failed);
        }

        return Status;
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        _cts.Dispose();
        _wake.Dispose();
    }

    private void SetStatus(CalendarStatus status)
    {
        if (Status != status || status != CalendarStatus.Ok)
        {
            Status = status;
            StatusChanged?.Invoke(this, status);
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (await RefreshOnceAsync(ct).ConfigureAwait(false) == CalendarStatus.NotConsented)
            {
                return;
            }

            await _wake.WaitAsync(Interval, _time, ct).ConfigureAwait(false);
        }
    }
}

internal static class SemaphoreTimeExtensions
{
    /// <summary>Waits for a release or the interval (measured with <paramref name="time"/>), whichever comes first.</summary>
    public static async Task WaitAsync(this SemaphoreSlim gate, TimeSpan interval, TimeProvider time, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var delay = Task.Delay(interval, time, linked.Token);
        var released = gate.WaitAsync(linked.Token);
        await Task.WhenAny(delay, released).ConfigureAwait(false);
        await linked.CancelAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
    }
}
