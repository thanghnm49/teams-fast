using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using TeamsFast.Core.Abstractions;
using TeamsFast.Core.Models;

namespace TeamsFast.Storage;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, IgnoreReadOnlyProperties = true)]
[JsonSerializable(typeof(ChatSummary))]
[JsonSerializable(typeof(ChatMessageItem))]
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
        cmd.CommandText = "SELECT payload, favorite FROM chats ORDER BY last_message_at DESC";
        var list = new List<ChatSummary>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var chat = Decode(r.GetFieldValue<byte[]>(0), StorageJsonContext.Default.ChatSummary);
            if (chat is not null)
            {
                list.Add(chat with { IsFavorite = r.GetInt32(1) != 0 });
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

    public async Task SetFavoriteAsync(string chatId, bool favorite, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE chats SET favorite = $f WHERE id = $id";
        cmd.Parameters.AddWithValue("$f", favorite ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", chatId);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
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

        try
        {
            return System.Text.Encoding.UTF8.GetString(_protector.Unprotect(blob));
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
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

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
        await pragma.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return conn;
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
