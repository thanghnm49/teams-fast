using Microsoft.Extensions.Logging;
using TeamsFast.Core.Models;
using TeamsFast.Graph;

namespace TeamsFast.Sync;

/// <summary>
/// Batches presence lookups (getPresencesByUserId, max 650 ids) for users currently visible in the UI.
/// Polls only while the window is in the foreground; there is no presence push without the relay.
/// </summary>
public sealed class PresenceTracker : IAsyncDisposable
{
    private readonly GraphClient _graph;
    private readonly ILogger _logger;
    private readonly TimeSpan _interval;
    private readonly HashSet<string> _watched = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PresenceInfo> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private Task? _loop;

    public PresenceTracker(GraphClient graph, ILogger<PresenceTracker> logger, TimeSpan? interval = null)
    {
        _graph = graph;
        _logger = logger;
        _interval = interval ?? TimeSpan.FromSeconds(60);
    }

    public event EventHandler<IReadOnlyList<PresenceInfo>>? PresenceUpdated;

    public bool IsForeground { get; set; } = true;

    public bool Enabled { get; set; } = true;

    public void Start() => _loop ??= Task.Run(() => RunAsync(_cts.Token));

    public void Watch(IEnumerable<string> userIds)
    {
        var added = false;
        lock (_gate)
        {
            foreach (var id in userIds)
            {
                if (!string.IsNullOrEmpty(id) && _watched.Add(id))
                {
                    added = true;
                }
            }
        }

        if (added)
        {
            _wake.Release();
        }
    }

    public PresenceInfo? Get(string userId)
    {
        lock (_gate)
        {
            return _cache.GetValueOrDefault(userId);
        }
    }

    public void Refresh() => _wake.Release();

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

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (Enabled && IsForeground)
                {
                    string[] ids;
                    lock (_gate)
                    {
                        ids = [.. _watched];
                    }

                    if (ids.Length > 0)
                    {
                        var result = await _graph.GetPresencesAsync(ids, ct).ConfigureAwait(false);
                        var list = result
                            .Where(p => p.Id is not null)
                            .Select(p => new PresenceInfo(p.Id!, p.Availability ?? "PresenceUnknown", p.Activity ?? "PresenceUnknown"))
                            .ToList();
                        lock (_gate)
                        {
                            foreach (var p in list)
                            {
                                _cache[p.UserId] = p;
                            }
                        }

                        PresenceUpdated?.Invoke(this, list);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (GraphServiceException ex) when (ex.IsForbidden)
            {
                _logger.LogWarning("Presence.Read.All not granted; presence disabled.");
                Enabled = false;
            }
            catch (Exception ex) when (ex is HttpRequestException or GraphServiceException or Core.Abstractions.AuthenticationRequiredException or TaskCanceledException)
            {
                _logger.LogDebug("Presence refresh failed: {Kind}", ex.GetType().Name);
            }

            try
            {
                await _wake.WaitAsync(_interval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
