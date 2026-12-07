using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using TeamsFast.Core.Abstractions;
using TeamsFast.Core.Models;

namespace TeamsFast.Storage;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, IgnoreReadOnlyProperties = true)]
[JsonSerializable(typeof(ChatSummary))]
[JsonSerializable(typeof(ChatMessageItem))]
[JsonSerializable(typeof(FolderRuleSet))]
internal sealed partial class StorageJsonContext : JsonSerializerContext
{
}

public sealed record ChatSyncState(DateTimeOffset? Cursor, bool HasMoreHistory, DateTimeOffset? OldestLoaded);

/// <summary>
/// Per-account local cache. One SQLite file per account (tenant/user isolation by directory).
/// Message bodies, previews and member lists are encrypted with <see cref="ICacheProtector"/>;
/// only ids and timestamps needed for ordering are stored in clear.
/// </summary>
public sealed class CacheDatabase : IAsyncDisposable
{
    private static readonly string[] Migrations =
    [
        // v1
        """
        CREATE TABLE IF NOT EXISTS chats (
            id TEXT PRIMARY KEY,
            last_message_at INTEGER,
            favorite INTEGER NOT NULL DEFAULT 0,
            sync_cursor INTEGER,
            oldest_loaded INTEGER,
            has_more INTEGER NOT NULL DEFAULT 1,
            payload BLOB NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_chats_last ON chats(last_message_at DESC);
        CREATE TABLE IF NOT EXISTS messages (
            chat_id TEXT NOT NULL,
            id TEXT NOT NULL,
            client_id TEXT,
            created_at INTEGER NOT NULL,
            modified_at INTEGER NOT NULL,
            state INTEGER NOT NULL DEFAULT 0,
            payload BLOB NOT NULL,
            PRIMARY KEY (chat_id, id)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ix_messages_chat_created ON messages(chat_id, created_at DESC);
        CREATE TABLE IF NOT EXISTS kv (
            key TEXT PRIMARY KEY,
            value TEXT
        );
        """,

        // v2: chat folders (TeamsFast-local). Names are encrypted in `payload`; the built-in Favorites folder has none.
        // Assignments are kept apart from `chats` so re-syncing or pruning chat rows never drops them. The legacy
        // `chats.favorite` flags move into Favorites and the column is no longer read.
        """
        CREATE TABLE IF NOT EXISTS folders (
            id TEXT PRIMARY KEY,
            sort_order INTEGER NOT NULL,
            collapsed INTEGER NOT NULL DEFAULT 0,
            payload BLOB
        );
        CREATE TABLE IF NOT EXISTS chat_folders (
            chat_id TEXT PRIMARY KEY,
            folder_id TEXT NOT NULL REFERENCES folders(id) ON DELETE CASCADE
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ix_chat_folders_folder ON chat_folders(folder_id);
        INSERT OR IGNORE INTO folders (id, sort_order, collapsed, payload) VALUES ('favorites', 0, 0, NULL);
        INSERT OR IGNORE INTO chat_folders (chat_id, folder_id) SELECT id, 'favorites' FROM chats WHERE favorite <> 0;
        UPDATE chats SET favorite = 0;
        """,

        // v3: folder auto-assign rules (Milestone G2), AES-GCM encrypted JSON: they hold title text and person ids/names.
        """
        ALTER TABLE folders ADD COLUMN rules BLOB;
        """,
    ];

    private readonly string _connectionString;
    private readonly ICacheProtector _protector;
    private readonly SqliteConnection? _keepAlive;

    /// <param name="path">Database file path, or null for an in-memory cache (offline caching disabled by policy).</param>
    public CacheDatabase(string? path, ICacheProtector protector)
    {
        _protector = protector;
        if (path is null)
        {
            _connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = $"teamsfast-{Guid.NewGuid():N}",
                Mode = SqliteOpenMode.Memory,
                Cache = SqliteCacheMode.Shared,
            }.ToString();
            _keepAlive = new SqliteConnection(_connectionString);
            _keepAlive.Open();
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            _connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Private,
                Pooling = true,
            }.ToString();
        }
    }

    public int SchemaVersion => Migrations.Length;

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await ExecAsync(conn, "PRAGMA journal_mode=WAL;", ct).ConfigureAwait(false);
        var version = Convert.ToInt32(await ScalarAsync(conn, "PRAGMA user_version;", ct).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
        for (var v = version; v < Migrations.Length; v++)
        {
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            await ExecAsync(conn, Migrations[v], ct, tx).ConfigureAwait(false);
            await ExecAsync(conn, $"PRAGMA user_version={v + 1};", ct, tx).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        await PurgeLegacyPlaintextValuesAsync(conn, ct).ConfigureAwait(false);
    }

    // ---------------- Chats ----------------

    public async Task<IReadOnlyList<ChatSummary>> LoadChatsAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT c.payload, f.folder_id FROM chats c LEFT JOIN chat_folders f ON f.chat_id = c.id
            ORDER BY c.last_message_at DESC
            """;
        var list = new List<ChatSummary>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var chat = Decode(r.GetFieldValue<byte[]>(0), StorageJsonContext.Default.ChatSummary);
            if (chat is not null)
            {
                list.Add(chat with { FolderId = r.IsDBNull(1) ? null : r.GetString(1) });
            }
        }

        return list;
    }

    public async Task UpsertChatsAsync(IEnumerable<ChatSummary> chats, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO chats (id, last_message_at, payload) VALUES ($id, $at, $payload)
            ON CONFLICT(id) DO UPDATE SET last_message_at = excluded.last_message_at, payload = excluded.payload
            """;
        var pId = cmd.Parameters.Add("$id", SqliteType.Text);
        var pAt = cmd.Parameters.Add("$at", SqliteType.Integer);
        var pPayload = cmd.Parameters.Add("$payload", SqliteType.Blob);
        foreach (var c in chats)
        {
            pId.Value = c.Id;
            pAt.Value = (object?)c.LastMessageAt?.ToUnixTimeMilliseconds() ?? DBNull.Value;
            pPayload.Value = Encode(c, StorageJsonContext.Default.ChatSummary);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task<ChatSyncState> GetSyncStateAsync(string chatId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT sync_cursor, has_more, oldest_loaded FROM chats WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", chatId);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false))
        {
            return new ChatSyncState(null, true, null);
        }

        return new ChatSyncState(
            r.IsDBNull(0) ? null : DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(0)),
            r.GetInt32(1) != 0,
            r.IsDBNull(2) ? null : DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(2)));
    }

    public async Task SetSyncStateAsync(string chatId, ChatSyncState state, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE chats SET sync_cursor = $c, has_more = $h, oldest_loaded = $o WHERE id = $id";
        cmd.Parameters.AddWithValue("$c", (object?)state.Cursor?.ToUnixTimeMilliseconds() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$h", state.HasMoreHistory ? 1 : 0);
        cmd.Parameters.AddWithValue("$o", (object?)state.OldestLoaded?.ToUnixTimeMilliseconds() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$id", chatId);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    // ---------------- Folders ----------------

    /// <summary>All folders, Favorites included. A folder whose name cannot be decrypted (key rotated) is named "Folder".</summary>
    public async Task<IReadOnlyList<ChatFolder>> LoadFoldersAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, sort_order, collapsed, payload, rules FROM folders ORDER BY sort_order, id";
        var list = new List<ChatFolder>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var id = r.GetString(0);
            var name = id == ChatFolder.FavoritesId ? ChatFolder.FavoritesName
                : r.IsDBNull(3) ? null : DecodeText(r.GetFieldValue<byte[]>(3));
            var rules = r.IsDBNull(4) ? null : Decode(r.GetFieldValue<byte[]>(4), StorageJsonContext.Default.FolderRuleSet);
            list.Add(new ChatFolder(id, name ?? "Folder", r.GetInt32(1), r.GetInt32(2) != 0) { Rules = rules is { IsEmpty: false } ? rules : null });
        }

        return list;
    }

    /// <summary>Inserts or updates a folder (name, order, collapsed state, rules). The Favorites name is never stored.</summary>
    public async Task UpsertFolderAsync(ChatFolder folder, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO folders (id, sort_order, collapsed, payload, rules) VALUES ($id, $o, $c, $p, $r)
            ON CONFLICT(id) DO UPDATE SET sort_order = excluded.sort_order, collapsed = excluded.collapsed, payload = excluded.payload,
                rules = excluded.rules
            """;
        cmd.Parameters.Add("$r", SqliteType.Blob).Value = folder.Rules is { IsEmpty: false } rules
            ? Encode(rules, StorageJsonContext.Default.FolderRuleSet)
            : DBNull.Value;
        cmd.Parameters.AddWithValue("$id", folder.Id);
        cmd.Parameters.AddWithValue("$o", folder.SortOrder);
        cmd.Parameters.AddWithValue("$c", folder.IsCollapsed ? 1 : 0);
        cmd.Parameters.Add("$p", SqliteType.Blob).Value = folder.IsBuiltIn
            ? DBNull.Value
            : _protector.Protect(System.Text.Encoding.UTF8.GetBytes(folder.Name));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Writes the sort order of several folders in one transaction.</summary>
    public async Task SetFolderOrderAsync(IReadOnlyList<(string Id, int SortOrder)> order, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE folders SET sort_order = $o WHERE id = $id";
        var pId = cmd.Parameters.Add("$id", SqliteType.Text);
        var pO = cmd.Parameters.Add("$o", SqliteType.Integer);
        foreach (var (id, sortOrder) in order)
        {
            pId.Value = id;
            pO.Value = sortOrder;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Deletes a user folder; its chats return to Recent (assignments cascade). Favorites cannot be deleted.</summary>
    public async Task DeleteFolderAsync(string folderId, CancellationToken ct = default)
    {
        if (folderId == ChatFolder.FavoritesId)
        {
            throw new InvalidOperationException("The Favorites folder cannot be deleted.");
        }

        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM folders WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", folderId);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Moves a chat into a folder (a chat is in at most one), or back to Recent when <paramref name="folderId"/> is null.</summary>
    public async Task SetChatFolderAsync(string chatId, string? folderId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        if (folderId is null)
        {
            cmd.CommandText = "DELETE FROM chat_folders WHERE chat_id = $c";
        }
        else
        {
            cmd.CommandText = "INSERT INTO chat_folders (chat_id, folder_id) VALUES ($c, $f) ON CONFLICT(chat_id) DO UPDATE SET folder_id = excluded.folder_id";
            cmd.Parameters.AddWithValue("$f", folderId);
        }

        cmd.Parameters.AddWithValue("$c", chatId);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Chat id to folder id for every filed chat.</summary>
    public async Task<IReadOnlyDictionary<string, string>> LoadChatFoldersAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT chat_id, folder_id FROM chat_folders";
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            map[r.GetString(0)] = r.GetString(1);
        }

        return map;
    }

    // ---------------- Messages ----------------

    /// <summary>Newest-first page of cached messages, returned in chronological order.</summary>
    public async Task<IReadOnlyList<ChatMessageItem>> LoadMessagesAsync(string chatId, int limit, DateTimeOffset? before = null, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = before is null
            ? "SELECT payload FROM messages WHERE chat_id = $c ORDER BY created_at DESC LIMIT $n"
            : "SELECT payload FROM messages WHERE chat_id = $c AND created_at < $b ORDER BY created_at DESC LIMIT $n";
        cmd.Parameters.AddWithValue("$c", chatId);
        cmd.Parameters.AddWithValue("$n", limit);
        if (before is not null)
        {
            cmd.Parameters.AddWithValue("$b", before.Value.ToUnixTimeMilliseconds());
        }

        var list = new List<ChatMessageItem>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var m = Decode(r.GetFieldValue<byte[]>(0), StorageJsonContext.Default.ChatMessageItem);
            if (m is not null)
            {
                list.Add(m);
            }
        }

        list.Reverse();
        return list;
    }

    public async Task<ChatMessageItem?> GetMessageAsync(string chatId, string messageId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT payload FROM messages WHERE chat_id = $c AND id = $id";
        cmd.Parameters.AddWithValue("$c", chatId);
        cmd.Parameters.AddWithValue("$id", messageId);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is byte[] payload
            ? Decode(payload, StorageJsonContext.Default.ChatMessageItem)
            : null;
    }

    /// <summary>The cached copies of the given messages of one chat, by id (ids that are not cached are absent).</summary>
    public async Task<IReadOnlyDictionary<string, ChatMessageItem>> GetMessagesAsync(string chatId, IReadOnlyCollection<string> messageIds, CancellationToken ct = default)
    {
        var result = new Dictionary<string, ChatMessageItem>(StringComparer.Ordinal);
        if (messageIds.Count == 0)
        {
            return result;
        }

        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        foreach (var batch in messageIds.Distinct(StringComparer.Ordinal).Chunk(500))
        {
            await using var cmd = conn.CreateCommand();
            var names = new string[batch.Length];
            for (var i = 0; i < batch.Length; i++)
            {
                names[i] = "$i" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                cmd.Parameters.AddWithValue(names[i], batch[i]);
            }

            cmd.CommandText = "SELECT payload FROM messages WHERE chat_id = $c AND id IN (" + string.Join(',', names) + ")";
            cmd.Parameters.AddWithValue("$c", chatId);
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                if (Decode(r.GetFieldValue<byte[]>(0), StorageJsonContext.Default.ChatMessageItem) is { } m)
                {
                    result[m.Id] = m;
                }
            }
        }

        return result;
    }

    public async Task UpsertMessagesAsync(IEnumerable<ChatMessageItem> messages, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO messages (chat_id, id, client_id, created_at, modified_at, state, payload)
            VALUES ($c, $id, $cid, $cr, $mod, $st, $p)
            ON CONFLICT(chat_id, id) DO UPDATE SET
                client_id = excluded.client_id, created_at = excluded.created_at, modified_at = excluded.modified_at,
                state = excluded.state, payload = excluded.payload
            WHERE excluded.modified_at >= messages.modified_at OR excluded.state <> messages.state
            """;
        var pc = cmd.Parameters.Add("$c", SqliteType.Text);
        var pid = cmd.Parameters.Add("$id", SqliteType.Text);
        var pcid = cmd.Parameters.Add("$cid", SqliteType.Text);
        var pcr = cmd.Parameters.Add("$cr", SqliteType.Integer);
        var pmod = cmd.Parameters.Add("$mod", SqliteType.Integer);
        var pst = cmd.Parameters.Add("$st", SqliteType.Integer);
        var pp = cmd.Parameters.Add("$p", SqliteType.Blob);
        foreach (var m in messages)
        {
            pc.Value = m.ChatId;
            pid.Value = m.Id;
            pcid.Value = (object?)m.ClientId ?? DBNull.Value;
            pcr.Value = m.CreatedAt.ToUnixTimeMilliseconds();
            pmod.Value = m.LastModifiedAt.ToUnixTimeMilliseconds();
            pst.Value = (int)m.State;
            pp.Value = Encode(m, StorageJsonContext.Default.ChatMessageItem);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteMessageAsync(string chatId, string messageId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM messages WHERE chat_id = $c AND id = $id";
        cmd.Parameters.AddWithValue("$c", chatId);
        cmd.Parameters.AddWithValue("$id", messageId);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Local (pending/failed) messages, used for reconciliation after restart.</summary>
    public async Task<IReadOnlyList<ChatMessageItem>> LoadUnconfirmedAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT payload FROM messages WHERE state <> 0 ORDER BY created_at";
        var list = new List<ChatMessageItem>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var m = Decode(r.GetFieldValue<byte[]>(0), StorageJsonContext.Default.ChatMessageItem);
            if (m is not null)
            {
                list.Add(m);
            }
        }

        return list;
    }

    /// <summary>Keeps only the newest <paramref name="keep"/> confirmed messages of a chat (bounded cache).</summary>
    public async Task<int> PruneAsync(string chatId, int keep, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            DELETE FROM messages WHERE chat_id = $c AND state = 0 AND id NOT IN (
                SELECT id FROM messages WHERE chat_id = $c ORDER BY created_at DESC LIMIT $k)
            """;
        cmd.Parameters.AddWithValue("$c", chatId);
        cmd.Parameters.AddWithValue("$k", keep);
        var removed = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        if (removed > 0)
        {
            await using var upd = conn.CreateCommand();
            upd.CommandText = "UPDATE chats SET has_more = 1, oldest_loaded = (SELECT MIN(created_at) FROM messages WHERE chat_id = $c) WHERE id = $c";
            upd.Parameters.AddWithValue("$c", chatId);
            await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        return removed;
    }

    public async Task<int> CountMessagesAsync(string chatId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM messages WHERE chat_id = $c";
        cmd.Parameters.AddWithValue("$c", chatId);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
    }

    // ---------------- Key/value ----------------

    /// <summary>
    /// Reads an encrypted value. Values are AES-GCM protected like every other payload (profile, team and channel lists
    /// can contain names and e-mail addresses). Rows written in plaintext by builds before 0.2 are ignored (cache miss).
    /// </summary>
    public async Task<string?> GetValueAsync(string key, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM kv WHERE key = $k";
        cmd.Parameters.AddWithValue("$k", key);
        if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not byte[] blob)
        {
            return null;
        }

        return DecodeText(blob);
    }

    public async Task SetValueAsync(string key, string? value, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO kv(key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.Add("$v", SqliteType.Blob).Value = value is null
            ? DBNull.Value
            : _protector.Protect(System.Text.Encoding.UTF8.GetBytes(value));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Removes plaintext key/value rows left by builds that did not encrypt them.</summary>
    private static async Task PurgeLegacyPlaintextValuesAsync(SqliteConnection conn, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM kv WHERE typeof(value) = 'text'";
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Deletes an account's cache directory. Clears connection pools first so files are not locked.</summary>
    public static void DeleteAccountData(string accountDirectory)
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(accountDirectory))
        {
            Directory.Delete(accountDirectory, recursive: true);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_keepAlive is not null)
        {
            await _keepAlive.DisposeAsync().ConfigureAwait(false);
        }

        SqliteConnection.ClearAllPools();
    }

    /// <summary>
    /// Every public method opens its connection first, so this is the one place that moves the work off the caller's thread:
    /// Microsoft.Data.Sqlite's async APIs complete synchronously, so without this hop a call awaited from the dispatcher would run
    /// (and block it) there. Callers already on a thread-pool thread without a synchronization context are not moved.
    /// </summary>
    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        await default(PoolSwitch);
        ct.ThrowIfCancellationRequested();
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
        await pragma.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return conn;
    }

    /// <summary>Awaitable that resumes on the thread pool unless the caller is already there (never inline on a UI/sync context).</summary>
    private readonly struct PoolSwitch : System.Runtime.CompilerServices.ICriticalNotifyCompletion
    {
        public bool IsCompleted =>
            SynchronizationContext.Current is null && TaskScheduler.Current == TaskScheduler.Default && Thread.CurrentThread.IsThreadPoolThread;

        public PoolSwitch GetAwaiter() => this;

        public void GetResult()
        {
        }

        public void OnCompleted(Action continuation) => ThreadPool.QueueUserWorkItem(static c => c(), continuation, preferLocal: false);

        public void UnsafeOnCompleted(Action continuation) => ThreadPool.UnsafeQueueUserWorkItem(static c => c(), continuation, preferLocal: false);
    }

    private static async Task ExecAsync(SqliteConnection conn, string sql, CancellationToken ct, SqliteTransaction? tx = null)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<object?> ScalarAsync(SqliteConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
    }

    private byte[] Encode<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) =>
        _protector.Protect(JsonSerializer.SerializeToUtf8Bytes(value, type));

    private string? DecodeText(byte[] blob)
    {
        try
        {
            return System.Text.Encoding.UTF8.GetString(_protector.Unprotect(blob));
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    private T? Decode<T>(byte[] payload, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize(_protector.Unprotect(payload), type);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            // Key rotated or data corrupted: treat as cache miss; it will be re-synced from Graph.
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
