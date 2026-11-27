using Microsoft.Extensions.Logging;
using TeamsFast.Core.Abstractions;
using TeamsFast.Core.Models;
using TeamsFast.Graph;

namespace TeamsFast.Sync;

/// <summary>Where the shared folder layout lives. Production: <see cref="OneDriveFolderLayoutStore"/>; tests use a fake.</summary>
public interface IFolderLayoutStore
{
    /// <summary>The file and its eTag, or null when no PC has uploaded one yet.</summary>
    Task<(byte[] Content, string? ETag)?> DownloadAsync(CancellationToken ct);

    /// <summary>
    /// Writes the file only if it still has <paramref name="eTag"/> (or, when null, does not exist yet).
    /// Throws <see cref="FolderLayoutConflictException"/> when another PC wrote it first. Returns the new eTag.
    /// </summary>
    Task<string?> UploadAsync(byte[] content, string? eTag, CancellationToken ct);
}

public sealed class FolderLayoutConflictException : Exception
{
    public FolderLayoutConflictException()
        : base("The folder layout was changed by another PC.")
    {
    }

    public FolderLayoutConflictException(string message)
        : base(message)
    {
    }

    public FolderLayoutConflictException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary><c>folders.json</c> in the app's OneDrive folder (<c>/me/drive/special/approot</c>) — Files.ReadWrite.</summary>
public sealed class OneDriveFolderLayoutStore(GraphClient graph) : IFolderLayoutStore
{
    public const string FileName = "folders.json";

    public Task<(byte[] Content, string? ETag)?> DownloadAsync(CancellationToken ct) => graph.GetAppFileAsync(FileName, ct);

    public async Task<string?> UploadAsync(byte[] content, string? eTag, CancellationToken ct)
    {
        try
        {
            return await graph.PutAppFileAsync(FileName, content, eTag, ct).ConfigureAwait(false);
        }
        catch (GraphServiceException ex) when (ex.StatusCode is System.Net.HttpStatusCode.PreconditionFailed or System.Net.HttpStatusCode.Conflict)
        {
            throw new FolderLayoutConflictException("The folder layout was changed by another PC.", ex);
        }
    }
}

public enum FolderSyncState
{
    Off,
    Syncing,
    UpToDate,

    /// <summary>Offline, throttled or a server error; retried on the next pull.</summary>
    Retrying,

    /// <summary>OneDrive refused access (no Files.ReadWrite consent, OneDrive not provisioned). Retried rarely.</summary>
    NoAccess,

    /// <summary>The file was written by a newer TeamsFast; this one reads it but does not overwrite it.</summary>
    NeedsUpdate,

    /// <summary>The account needs to sign in again.</summary>
    SignInRequired,
}

public sealed class FolderSyncOptions
{
    /// <summary>How often the shared layout is pulled when nothing changed locally.</summary>
    public TimeSpan PullInterval { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>Local edits are uploaded this long after the last one (renaming then moving three chats is one upload).</summary>
    public TimeSpan UploadDebounce { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Retry delay after a connectivity failure.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Retry delay after OneDrive refused access.</summary>
    public TimeSpan NoAccessDelay { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>Most download-merge-upload rounds when other PCs keep writing in between.</summary>
    public int MaxConflictRounds { get; init; } = 4;
}

/// <summary>
/// Opt-in folder sync across PCs ("Sync folders through OneDrive"). Pulls the shared layout at start and every few minutes,
/// merges it into the engine (last writer wins per folder field and per chat), and uploads the merged layout with If-Match
/// so a concurrent writer is never clobbered: on a conflict it downloads, merges and tries again. The local encrypted cache
/// stays the source of truth while offline; nothing is uploaded unless the service is started.
/// </summary>
public sealed class FolderSyncService : IAsyncDisposable
{
    private readonly SyncEngine _engine;
    private readonly IFolderLayoutStore _store;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly FolderSyncOptions _options;
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;
    private volatile bool _dirty;

    public FolderSyncService(SyncEngine engine, IFolderLayoutStore store, ILogger<FolderSyncService> logger, FolderSyncOptions? options = null, TimeProvider? time = null)
    {
        _engine = engine;
        _store = store;
        _logger = logger;
        _options = options ?? new FolderSyncOptions();
        _time = time ?? TimeProvider.System;
    }

    public event EventHandler? StatusChanged;

    public FolderSyncState State { get; private set; } = FolderSyncState.Off;

    public DateTimeOffset? LastSyncedAt { get; private set; }

    public void Start()
    {
        if (_loop is not null)
        {
            return;
        }

        _engine.LayoutChanged += OnLayoutChanged;
        SetState(FolderSyncState.Syncing);
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    /// <summary>Pulls (and pushes if needed) now, e.g. after the user turned sync on or signed in again.</summary>
    public void SyncNow() => _wake.Release();

    /// <summary>
    /// One round: download, merge into the engine, upload the merged layout if it differs from the file. Returns false when
    /// the file was written by a newer version (nothing uploaded). Exposed for tests; the loop calls it.
    /// </summary>
    public async Task<bool> SyncOnceAsync(CancellationToken ct)
    {
        _dirty = false;
        for (var round = 1; ; round++)
        {
            var remote = await _store.DownloadAsync(ct).ConfigureAwait(false);
            FolderLayout? remoteLayout = null;
            if (remote is { } r)
            {
                remoteLayout = FolderLayout.Deserialize(r.Content);
                if (remoteLayout is null)
                {
                    _logger.LogWarning("Folder sync: the shared folders.json is not a layout file; it will be replaced");
                }
                else if (remoteLayout.Version > FolderLayout.CurrentVersion)
                {
                    // Read what we understand, but never overwrite a newer format.
                    await _engine.MergeLayoutAsync(remoteLayout).ConfigureAwait(false);
                    return false;
                }
            }

            var merged = (await _engine.MergeLayoutAsync(remoteLayout ?? FolderLayout.Empty).ConfigureAwait(false)).Prune(_time.GetUtcNow());
            if (remoteLayout is not null && merged.ContentEquals(remoteLayout.Prune(_time.GetUtcNow())))
            {
                return true;
            }

            try
            {
                await _store.UploadAsync(merged.Serialize(), remote?.ETag, ct).ConfigureAwait(false);
                _logger.LogInformation("Folder sync: uploaded layout ({Folders} folders, {Assignments} assignments)", merged.Folders.Count, merged.Assignments.Count);
                return true;
            }
            catch (FolderLayoutConflictException) when (round < _options.MaxConflictRounds)
            {
                _logger.LogInformation("Folder sync: another PC wrote the layout first; merging again");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _engine.LayoutChanged -= OnLayoutChanged;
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
        State = FolderSyncState.Off;
    }

    private void OnLayoutChanged(object? sender, EventArgs e)
    {
        _dirty = true;
        try
        {
            _wake.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TimeSpan wait;
            try
            {
                SetState(FolderSyncState.Syncing);
                var ok = await SyncOnceAsync(ct).ConfigureAwait(false);
                LastSyncedAt = _time.GetUtcNow();
                SetState(ok ? FolderSyncState.UpToDate : FolderSyncState.NeedsUpdate, force: true);
                wait = _options.PullInterval;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (AuthenticationRequiredException)
            {
                SetState(FolderSyncState.SignInRequired);
                wait = _options.NoAccessDelay;
            }
            catch (GraphServiceException ex) when (ex.IsForbidden || ex.IsNotFound || ex.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                // 403 without consent for Files.ReadWrite; 404 when the user has no OneDrive yet.
                _logger.LogWarning("Folder sync: OneDrive refused access ({Status} {Code})", (int)ex.StatusCode, ex.Code);
                SetState(FolderSyncState.NoAccess);
                wait = _options.NoAccessDelay;
            }
            catch (Exception ex) when (ex is HttpRequestException or GraphServiceException or FolderLayoutConflictException or TaskCanceledException)
            {
                _logger.LogInformation("Folder sync paused ({Kind}); retrying", ex.GetType().Name);
                SetState(FolderSyncState.Retrying);
                wait = _options.RetryDelay;
            }

            try
            {
                // A local edit wakes the loop early; wait for the edits to settle before uploading.
                if (await _wake.WaitAsync(wait, ct).ConfigureAwait(false) && _dirty)
                {
                    while (await _wake.WaitAsync(_options.UploadDebounce, ct).ConfigureAwait(false))
                    {
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private void SetState(FolderSyncState state, bool force = false)
    {
        if (State == state && !force)
        {
            return;
        }

        State = state;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }
}
