using System.Text.Json;
using Microsoft.Extensions.Logging;
using TeamsFast.Auth;
using TeamsFast.Core.Configuration;
using TeamsFast.Core.Models;
using TeamsFast.Graph;
using TeamsFast.Platform;
using TeamsFast.Storage;
using TeamsFast.Sync;

namespace TeamsFast.App.Services;

/// <summary>Per-account service graph: cache database, Graph client, sync engine, presence. Disposed on sign-out/switch.</summary>
public sealed class AppSession : IAsyncDisposable
{
    private readonly AesGcmCacheProtector _protector;

    private AppSession(AccountInfo account, CacheDatabase db, AesGcmCacheProtector protector, GraphClient graph, SyncEngine sync, ChannelService channels, PresenceTracker presence, CalendarService calendar, string directory)
    {
        Account = account;
        Database = db;
        _protector = protector;
        Graph = graph;
        Sync = sync;
        Channels = channels;
        Presence = presence;
        Calendar = calendar;
        Directory = directory;
    }

    public AccountInfo Account { get; }

    public CacheDatabase Database { get; }

    public GraphClient Graph { get; }

    public SyncEngine Sync { get; }

    public ChannelService Channels { get; }

    public PresenceTracker Presence { get; }

    /// <summary>Calendar agenda poller; started by the shell only when Calendars.Read is configured.</summary>
    public CalendarService Calendar { get; }

    public string Directory { get; }

    public UserProfile? Profile { get; private set; }

    /// <summary>Folder sync through OneDrive; null unless the user turned it on in Settings.</summary>
    public FolderSyncService? FolderSync { get; private set; }

    /// <summary>Starts "Sync folders through OneDrive" (idempotent). Only called when the user opted in.</summary>
    public FolderSyncService StartFolderSync(ILoggerFactory loggers)
    {
        if (FolderSync is null)
        {
            FolderSync = new FolderSyncService(Sync, new OneDriveFolderLayoutStore(Graph), loggers.CreateLogger<FolderSyncService>());
            FolderSync.Start();
        }

        return FolderSync;
    }

    /// <summary>Stops folder sync; nothing more is uploaded. The local layout and the OneDrive file are kept.</summary>
    public async Task StopFolderSyncAsync()
    {
        if (FolderSync is { } fs)
        {
            FolderSync = null;
            await fs.DisposeAsync().ConfigureAwait(false);
        }
    }

    public static Task<AppSession> CreateAsync(AccountInfo account, AuthService auth, AppConfig config, ILoggerFactory loggers) =>
        CreateAsync(account, auth, config.OfflineCache, loggers, null,
            new ChannelSyncOptions { CanListMembers = config.HasScope("ChannelMember.Read.All") });

    /// <param name="innerHandler">Transport override. Only used by the Debug-only development preview.</param>
    internal static async Task<AppSession> CreateAsync(AccountInfo account, Core.Abstractions.IAccessTokenProvider auth, bool offlineCache, ILoggerFactory loggers, HttpMessageHandler? innerHandler, ChannelSyncOptions? channelOptions = null)
    {
        var dir = AppPaths.AccountDirectory(account.AccountKey);
        System.IO.Directory.CreateDirectory(dir);
        var key = DpapiKeyStore.GetOrCreateKey(Path.Combine(dir, "cache.key"));
        var protector = new AesGcmCacheProtector(key);
        Array.Clear(key);
        var db = new CacheDatabase(offlineCache ? Path.Combine(dir, "cache.db") : null, protector);
        await db.InitializeAsync().ConfigureAwait(false);

        // Profile from cache for instant startup; refreshed from Graph in the background.
        UserProfile? profile = null;
        var cachedProfile = await db.GetValueAsync("me").ConfigureAwait(false);
        if (cachedProfile is not null)
        {
            try
            {
                profile = JsonSerializer.Deserialize(cachedProfile, AppJsonContext.Default.UserProfile);
            }
            catch (JsonException)
            {
            }
        }

        SyncEngine? sync = null;
        var http = GraphClient.CreateHttpClient(auth, loggers.CreateLogger("Graph"), new LateThrottleObserver(() => sync), innerHandler);
        var graph = new GraphClient(http, loggers.CreateLogger<GraphClient>());
        var identity = new SyncIdentity(
            profile?.Id ?? account.UserId,
            profile?.DisplayName ?? account.Username,
            account.TenantId);
        sync = new SyncEngine(graph, db, identity, new SyncOptions(), loggers.CreateLogger<SyncEngine>());
        var channels = new ChannelService(graph, db, identity, channelOptions ?? new ChannelSyncOptions(), loggers.CreateLogger<ChannelService>());
        var presence = new PresenceTracker(graph, loggers.CreateLogger<PresenceTracker>());
        var calendar = new CalendarService(graph, loggers.CreateLogger<CalendarService>());
        return new AppSession(account, db, protector, graph, sync, channels, presence, calendar, dir) { Profile = profile };
    }

    public async Task<UserProfile> RefreshProfileAsync(CancellationToken ct)
    {
        var me = GraphMapper.ToProfile(await Graph.GetMeAsync(ct).ConfigureAwait(false));
        Profile = me;
        await Database.SetValueAsync("me", JsonSerializer.Serialize(me, AppJsonContext.Default.UserProfile), ct).ConfigureAwait(false);
        return me;
    }

    public async ValueTask DisposeAsync()
    {
        await StopFolderSyncAsync().ConfigureAwait(false);
        await Calendar.DisposeAsync().ConfigureAwait(false);
        await Presence.DisposeAsync().ConfigureAwait(false);
        await Channels.DisposeAsync().ConfigureAwait(false);
        await Sync.DisposeAsync().ConfigureAwait(false);
        await Database.DisposeAsync().ConfigureAwait(false);
        _protector.Dispose();
    }

    private sealed class LateThrottleObserver(Func<SyncEngine?> sync) : Graph.Http.IThrottlingObserver
    {
        public void OnThrottled(TimeSpan delay) => sync()?.OnThrottled(delay);
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(UserProfile))]
internal sealed partial class AppJsonContext : System.Text.Json.Serialization.JsonSerializerContext
{
}
