using ImageToolkit.Domain.Assistant;
using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text;

namespace ImageToolkit.Infrastructure.Assistant.Knowledge;

/// <summary>Offline, bounded source-event storage with deterministic SQL summaries.</summary>
public sealed class SqliteKnowledgeStore : IKnowledgeStore
{
    public const int MaximumTextCharacters = 4096;
    public const int MaximumTextUtf8Bytes = 8192;
    public const int MaximumEvents = 50000;
    public const int MaximumTexts = 5000;
    public const int MaximumConversationEvents = 2000;
    // Fixed stripes avoid an unbounded registry of directory locks. All instances
    // using the same canonical path serialize, including reads and maintenance.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly KnowledgeDirectory directory;
    private readonly Func<DateTimeOffset> clock;
    private readonly SemaphoreSlim gate;

    public SqliteKnowledgeStore(string directory, long quotaBytes = 5L * 1024 * 1024 * 1024,
        Func<string, long>? availableDiskBytes = null, Func<DateTimeOffset>? clock = null)
    {
        this.directory = new KnowledgeDirectory(directory, quotaBytes, availableDiskBytes);
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        gate = Gates[(uint)StringComparer.OrdinalIgnoreCase.GetHashCode(this.directory.Path) % Gates.Length];
    }

    public Task RecordAsync(KnowledgeKind kind, string text, CancellationToken cancellationToken) =>
        Serialized(() =>
        {
            if (!Enum.IsDefined(kind))
                throw new ArgumentOutOfRangeException(nameof(kind));
            var normalized = Normalize(text);
            using var connection = Open(create: true, cancellationToken)!;
            PrepareAppend(connection, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            using var transaction = connection.BeginTransaction();
            ExpireConversations(connection, transaction, cancellationToken);
            EnforceCountLimits(connection, transaction, kind, normalized, cancellationToken);
            Execute(connection, transaction, """
                INSERT INTO knowledge_texts(kind, normalized) VALUES($kind, $text)
                ON CONFLICT(kind, normalized) DO NOTHING;
                INSERT INTO knowledge_events(text_id, occurred_utc_ticks)
                SELECT id, $time FROM knowledge_texts WHERE kind = $kind AND normalized = $text;
                """, ("$kind", (int)kind), ("$text", normalized), ("$time", clock().UtcTicks));
            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
            return true;
        }, cancellationToken);

    public Task ReplacePreferencesAsync(IReadOnlyList<KnowledgeEntry> expectedPreferences,
        IReadOnlyList<string> preferences, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expectedPreferences);
        ArgumentNullException.ThrowIfNull(preferences);
        if (expectedPreferences.Count > MaximumTexts || preferences.Count > MaximumTexts ||
            expectedPreferences.Any(e => e is null || e.Kind != KnowledgeKind.Preference) ||
            expectedPreferences.Select(e => e.Id).Distinct(StringComparer.Ordinal).Count() != expectedPreferences.Count)
            throw new ArgumentException("明确偏好快照或新记录数量无效。");
        // Snapshot caller-owned collections before leaving its thread.
        var expected = expectedPreferences.OrderBy(e => e.Id, StringComparer.Ordinal).ToArray();
        var replacement = preferences.ToArray();
        return Serialized(() =>
        {
            // Validate every value before deleting anything. Do not silently truncate old or new text.
            var normalized = replacement.Select(Normalize).Distinct(StringComparer.Ordinal).ToArray();
            using var connection = Open(create: true, cancellationToken)!;
            // Unlike an ordinary append, replacing preferences must never expire/prune another kind.
            directory.RequireWriteSpace();
            SetPageLimit(connection);
            cancellationToken.ThrowIfCancellationRequested();
            using var transaction = connection.BeginTransaction();
            var current = new List<KnowledgeEntry>();
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    SELECT t.id, t.normalized, min(e.occurred_utc_ticks), max(e.occurred_utc_ticks), count(*)
                    FROM knowledge_texts t JOIN knowledge_events e ON e.text_id=t.id
                    WHERE t.kind=2 GROUP BY t.id;
                    """;
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var count = reader.GetInt64(4);
                    current.Add(new(reader.GetInt64(0).ToString(CultureInfo.InvariantCulture), KnowledgeKind.Preference,
                        $"明确偏好（记录 {count.ToString(CultureInfo.InvariantCulture)} 次）：{reader.GetString(1)}",
                        new DateTimeOffset(reader.GetInt64(2), TimeSpan.Zero),
                        new DateTimeOffset(reader.GetInt64(3), TimeSpan.Zero), count));
                }
            }
            if (!current.OrderBy(e => e.Id, StringComparer.Ordinal).SequenceEqual(expected))
                throw new InvalidOperationException("明确偏好已变化；请重新读取并确认后保存。");

            // Foreign-key cascade removes only preference events. knowledge_summary is a view,
            // so its derived values change atomically with this same transaction.
            Execute(connection, transaction, "DELETE FROM knowledge_texts WHERE kind=2;");
            if (Scalar(connection, transaction, "SELECT count(*) FROM knowledge_texts;") + normalized.Length > MaximumTexts ||
                Scalar(connection, transaction, "SELECT count(*) FROM knowledge_events;") + normalized.Length > MaximumEvents)
                throw new KnowledgeStorageException("知识记录数量已达上限；本次替换已回滚，不会清理反馈、习惯或对话。");
            foreach (var text in normalized)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Execute(connection, transaction, """
                    INSERT INTO knowledge_texts(kind, normalized) VALUES(2, $text);
                    INSERT INTO knowledge_events(text_id, occurred_utc_ticks)
                    SELECT id, $time FROM knowledge_texts WHERE kind=2 AND normalized=$text;
                    """, ("$text", text), ("$time", clock().UtcTicks));
            }
            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
            // No cancellable work after commit: cancellation/failure before commit rolls back all.
            return true;
        }, cancellationToken);
    }

    public Task<IReadOnlyList<KnowledgeEntry>> ReadAsync(string? query, int limit, CancellationToken cancellationToken) =>
        Serialized<IReadOnlyList<KnowledgeEntry>>(() =>
        {
            if (limit <= 0)
                return [];
            var needle = string.IsNullOrWhiteSpace(query) ? null : Normalize(query);
            using var connection = Open(create: false, cancellationToken);
            if (connection == null)
                return [];
            // SQLite's built-in lower()/NOCASE only folds ASCII. Keep the
            // existing Unicode OrdinalIgnoreCase contract inside SQL.
            connection.CreateFunction<string, string, bool>(
                "ordinal_contains",
                static (text, search) => text.Contains(search, StringComparison.OrdinalIgnoreCase),
                isDeterministic: true);
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT t.id, t.kind, t.normalized, min(e.occurred_utc_ticks) AS first_seen,
                    max(e.occurred_utc_ticks) AS last_seen, count(*)
                FROM knowledge_texts t JOIN knowledge_events e ON e.text_id=t.id
                WHERE (t.kind<>3 OR e.occurred_utc_ticks >= $cutoff)
                    AND ($query IS NULL OR ordinal_contains(t.normalized, $query))
                GROUP BY t.id ORDER BY last_seen DESC, t.id DESC LIMIT $limit;
                """;
            command.Parameters.AddWithValue("$cutoff", clock().AddDays(-30).UtcTicks);
            command.Parameters.AddWithValue("$query", (object?)needle ?? DBNull.Value);
            command.Parameters.AddWithValue("$limit", Math.Min(limit, MaximumTexts));
            using var reader = command.ExecuteReader();
            var entries = new List<KnowledgeEntry>();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var text = reader.GetString(2);
                var kind = (KnowledgeKind)reader.GetInt32(1);
                var count = reader.GetInt64(5);
                var label = kind switch
                {
                    KnowledgeKind.Habit => "习惯",
                    KnowledgeKind.Feedback => "用户反馈",
                    KnowledgeKind.Preference => "明确偏好",
                    _ => "对话记录"
                };
                entries.Add(new KnowledgeEntry(reader.GetInt64(0).ToString(CultureInfo.InvariantCulture), kind,
                    $"{label}（记录 {count.ToString(CultureInfo.InvariantCulture)} 次）：{text}",
                    new DateTimeOffset(reader.GetInt64(3), TimeSpan.Zero),
                    new DateTimeOffset(reader.GetInt64(4), TimeSpan.Zero), count));
            }
            return entries;
        }, cancellationToken);

    public Task<KnowledgeUsage> GetUsageAsync(CancellationToken cancellationToken) =>
        Serialized(() =>
        {
            using var connection = Open(create: false, cancellationToken);
            var count = connection == null ? 0 : checked((int)Scalar(connection, null, "SELECT count(*) FROM knowledge_texts;"));
            var (used, _) = directory.Measure();
            var notice = used >= directory.QuotaBytes * 4 / 5 ? "已进入加强整理区间；明确偏好不会自动删除。" :
                used >= directory.QuotaBytes * 3 / 5 ? "已进入整理区间；将优先回收旧对话与非明确偏好。" : null;
            return new KnowledgeUsage(used, directory.QuotaBytes, count, notice);
        }, cancellationToken);

    public Task ClearAsync(KnowledgeDeleteFilter filter, CancellationToken cancellationToken) =>
        Serialized(() =>
        {
            ArgumentNullException.ThrowIfNull(filter);
            if (filter.Kind.HasValue && !Enum.IsDefined(filter.Kind.Value))
                throw new ArgumentOutOfRangeException(nameof(filter));
            if (filter.FromInclusive.HasValue && filter.ToExclusive.HasValue && filter.FromInclusive >= filter.ToExclusive)
                throw new ArgumentException("删除起始时间必须早于结束时间。", nameof(filter));
            using var connection = Open(create: false, cancellationToken);
            if (connection == null)
                return true;
            directory.RequireWriteSpace(growth: 0);
            SetPageLimit(connection);
            cancellationToken.ThrowIfCancellationRequested();
            using (var transaction = connection.BeginTransaction())
            {
                Execute(connection, transaction, """
                    DELETE FROM knowledge_events
                    WHERE ($from IS NULL OR occurred_utc_ticks >= $from)
                      AND ($to IS NULL OR occurred_utc_ticks < $to)
                      AND ($kind IS NULL OR text_id IN (SELECT id FROM knowledge_texts WHERE kind = $kind));
                    """, ("$from", (object?)filter.FromInclusive?.UtcTicks ?? DBNull.Value),
                    ("$to", (object?)filter.ToExclusive?.UtcTicks ?? DBNull.Value),
                    ("$kind", filter.Kind.HasValue ? (object)(int)filter.Kind.Value : DBNull.Value));
                RemoveOrphans(connection, transaction);
                cancellationToken.ThrowIfCancellationRequested();
                transaction.Commit();
            }
            // The delete is committed. Never report cancellation after that commit.
            // Page reclamation is optional and may be retried by CompactAsync.
            ReclaimAfterCommit(connection);
            return true;
        }, cancellationToken);

    public Task CompactAsync(CancellationToken cancellationToken) =>
        Serialized(() =>
        {
            using var connection = Open(create: false, cancellationToken);
            if (connection == null)
                return true;
            directory.RequireWriteSpace(growth: 0);
            SetPageLimit(connection);
            cancellationToken.ThrowIfCancellationRequested();
            using (var transaction = connection.BeginTransaction())
            {
                ExpireConversations(connection, transaction, cancellationToken);
                var used = directory.Measure().Used;
                if (used >= directory.QuotaBytes * 3 / 5)
                    PruneNonPreferences(connection, transaction, used >= directory.QuotaBytes * 4 / 5 ? 2048 : 512);
                RemoveOrphans(connection, transaction);
                cancellationToken.ThrowIfCancellationRequested();
                transaction.Commit();
            }
            ReclaimAfterCommit(connection);
            return true;
        }, cancellationToken);

    private async Task<T> Serialized<T>(Func<T> action, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Microsoft.Data.Sqlite executes synchronously. Keep filesystem and SQL
            // off the WPF thread while preserving one serialization/commit boundary.
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                try { return action(); }
                catch (SqliteException ex) when (ex.SqliteErrorCode is 11 or 26)
                {
                    throw new KnowledgeStorageException("知识库 SQLite 文件损坏，已保留原文件；请关闭助手后备份并人工恢复。", ex);
                }
                catch (SqliteException ex)
                {
                    throw new KnowledgeStorageException("知识库暂时无法写入或读取（容量、锁或存储错误）；原文件不会自动删除。", ex);
                }
                catch (IOException ex) when (ex is not KnowledgeStorageException)
                {
                    throw new KnowledgeStorageException("知识库文件操作失败，原文件已保留，请检查目录与磁盘。", ex);
                }
                catch (UnauthorizedAccessException ex)
                {
                    throw new KnowledgeStorageException("没有知识库目录访问权限，请选择本地可写目录。", ex);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    private SqliteConnection? Open(bool create, CancellationToken cancellationToken)
    {
        directory.Measure();
        var exists = File.Exists(directory.DatabasePath);
        if (!exists && !create)
            return null;
        if (File.Exists(directory.DatabasePath + "-wal") || File.Exists(directory.DatabasePath + "-shm"))
            throw new KnowledgeStorageException("知识库存在异常 WAL 文件，已保留全部文件，请关闭助手后人工检查。");
        if (File.Exists(directory.DatabasePath + "-journal"))
        {
            // Opening SQLite may itself recover a hot rollback journal.
            directory.RequireWriteSpace(growth: 0);
            cancellationToken.ThrowIfCancellationRequested();
        }
        if (!exists)
        {
            directory.RequireWriteSpace();
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(directory.Path);
            directory.Measure();
        }
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = directory.DatabasePath,
            Mode = exists ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            Cache = SqliteCacheMode.Private,
            DefaultTimeout = 2
        }.ToString());
        try
        {
            connection.Open();
            Execute(connection, null, "PRAGMA foreign_keys=ON; PRAGMA temp_store=MEMORY; PRAGMA cache_size=-2048;");
            var emptyInitialization = exists && Scalar(connection, null, "PRAGMA user_version;") == 0 &&
                Scalar(connection, null, "SELECT count(*) FROM sqlite_schema;") == 0;
            if (emptyInitialization && !create)
            {
                connection.Dispose();
                return null;
            }
            if (!exists || emptyInitialization)
            {
                directory.RequireWriteSpace();
                cancellationToken.ThrowIfCancellationRequested();
                SetPageLimit(connection);
                Execute(connection, null, """
                    PRAGMA page_size=4096;
                    PRAGMA auto_vacuum=INCREMENTAL;
                    PRAGMA journal_mode=DELETE;
                    PRAGMA synchronous=FULL;
                    PRAGMA secure_delete=ON;
                    """);
                cancellationToken.ThrowIfCancellationRequested();
                using var transaction = connection.BeginTransaction();
                Execute(connection, transaction, Schema);
                cancellationToken.ThrowIfCancellationRequested();
                transaction.Commit();
            }
            else
            {
                if (Scalar(connection, null, "PRAGMA user_version;") != 1 ||
                    Scalar(connection, null, "PRAGMA auto_vacuum;") != 2 ||
                    Scalar(connection, null, "PRAGMA page_size;") != KnowledgeDirectory.PageSize)
                    throw new KnowledgeStorageException("知识库结构版本或回收模式不受支持；已保留原文件，禁止自动覆盖。");
                using var mode = connection.CreateCommand();
                mode.CommandText = "PRAGMA journal_mode;";
                if (!string.Equals(Convert.ToString(mode.ExecuteScalar(), CultureInfo.InvariantCulture), "delete", StringComparison.OrdinalIgnoreCase))
                    throw new KnowledgeStorageException("知识库日志模式异常；已保留原文件，请关闭助手后人工检查。");
                Execute(connection, null, "PRAGMA synchronous=FULL; PRAGMA secure_delete=ON;");
            }
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    private void PrepareAppend(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var usage = directory.Measure();
        if (usage.Used >= directory.QuotaBytes * 3 / 5 || !directory.HasWriteSpace(KnowledgeDirectory.GrowthBudget))
        {
            // Never try to clean when even a rollback journal cannot fit. Foreign
            // files are included in quota but may not be deleted to make room.
            directory.RequireWriteSpace(growth: 0);
            SetPageLimit(connection);
            cancellationToken.ThrowIfCancellationRequested();
            using (var transaction = connection.BeginTransaction())
            {
                ExpireConversations(connection, transaction, cancellationToken);
                PruneNonPreferences(connection, transaction, usage.Used >= directory.QuotaBytes * 4 / 5 ? 2048 : 512);
                RemoveOrphans(connection, transaction);
                cancellationToken.ThrowIfCancellationRequested();
                transaction.Commit();
            }
            ReclaimAfterCommit(connection);
        }
        directory.RequireWriteSpace();
        cancellationToken.ThrowIfCancellationRequested();
        SetPageLimit(connection);
    }

    private void SetPageLimit(SqliteConnection connection)
    {
        var pages = directory.MaximumPages();
        if (Scalar(connection, null, "PRAGMA page_count;") > pages)
            throw new KnowledgeStorageException("知识库缺少安全日志余量，请先释放目录空间；不会删除原文件。");
        Execute(connection, null, $"PRAGMA max_page_count={pages.ToString(CultureInfo.InvariantCulture)};");
    }

    private void ExpireConversations(SqliteConnection connection, SqliteTransaction transaction, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Execute(connection, transaction, """
            DELETE FROM knowledge_events WHERE text_id IN (SELECT id FROM knowledge_texts WHERE kind=3)
                AND occurred_utc_ticks < $cutoff;
            """, ("$cutoff", clock().AddDays(-30).UtcTicks));
        RemoveOrphans(connection, transaction);
    }

    private static void EnforceCountLimits(SqliteConnection connection, SqliteTransaction transaction,
        KnowledgeKind kind, string text, CancellationToken token)
    {
        var newText = Scalar(connection, transaction,
            "SELECT count(*) FROM knowledge_texts WHERE kind=$kind AND normalized=$text;",
            ("$kind", (int)kind), ("$text", text)) == 0;
        if (kind == KnowledgeKind.Conversation)
            Execute(connection, transaction, """
                DELETE FROM knowledge_events WHERE id IN (
                    SELECT e.id FROM knowledge_events e JOIN knowledge_texts t ON t.id=e.text_id
                    WHERE t.kind=3 ORDER BY e.occurred_utc_ticks, e.id
                    LIMIT max(0, (SELECT count(*) FROM knowledge_events e JOIN knowledge_texts t ON t.id=e.text_id WHERE t.kind=3) - $limit + 1));
                """, ("$limit", MaximumConversationEvents));
        if (Scalar(connection, transaction, "SELECT count(*) FROM knowledge_events;") >= MaximumEvents ||
            (newText && Scalar(connection, transaction, "SELECT count(*) FROM knowledge_texts;") >= MaximumTexts))
            PruneNonPreferences(connection, transaction, 512);
        RemoveOrphans(connection, transaction);
        token.ThrowIfCancellationRequested();
        if (Scalar(connection, transaction, "SELECT count(*) FROM knowledge_events;") >= MaximumEvents ||
            (newText && Scalar(connection, transaction, "SELECT count(*) FROM knowledge_texts;") >= MaximumTexts))
            throw new KnowledgeStorageException("知识记录数量已达上限，有限清理不足；明确偏好不会自动删除，请手动清理后重试。");
    }

    private static void PruneNonPreferences(SqliteConnection connection, SqliteTransaction transaction, int count) =>
        Execute(connection, transaction, """
            DELETE FROM knowledge_events WHERE id IN (
                SELECT e.id FROM knowledge_events e JOIN knowledge_texts t ON t.id=e.text_id
                WHERE t.kind<>2 ORDER BY CASE WHEN t.kind=3 THEN 0 ELSE 1 END, e.occurred_utc_ticks, e.id LIMIT $count);
            """, ("$count", count));

    private static void RemoveOrphans(SqliteConnection connection, SqliteTransaction transaction) =>
        Execute(connection, transaction, "DELETE FROM knowledge_texts WHERE NOT EXISTS (SELECT 1 FROM knowledge_events WHERE text_id=knowledge_texts.id);");

    private void ReclaimAfterCommit(SqliteConnection connection)
    {
        try
        {
            directory.RequireWriteSpace(growth: 0);
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA incremental_vacuum;";
            using var reader = command.ExecuteReader();
            // Each row advances incremental vacuum; ExecuteNonQuery need not drain it.
            while (reader.Read()) { }
        }
        catch (KnowledgeStorageException) { /* Logical deletion already committed; retry compaction after freeing space. */ }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6 or 13) { }
    }

    private static string Normalize(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > MaximumTextCharacters || StrictUtf8.GetByteCount(text) > MaximumTextUtf8Bytes)
            throw new ArgumentException("单条知识过长（最多 4096 字符且 UTF-8 不超过 8192 字节），请缩短；不会自动截断。", nameof(text));
        var normalized = string.Join(" ", text.Normalize(NormalizationForm.FormC).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (normalized.Length == 0)
            throw new ArgumentException("知识文本不能为空。", nameof(text));
        return normalized;
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        command.ExecuteNonQuery();
    }

    private static long Scalar(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private const string Schema = """
        CREATE TABLE knowledge_texts(
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            kind INTEGER NOT NULL CHECK(kind BETWEEN 0 AND 3),
            normalized TEXT NOT NULL CHECK(length(normalized) BETWEEN 1 AND 4096 AND length(CAST(normalized AS BLOB))<=8192),
            UNIQUE(kind, normalized)
        );
        CREATE TABLE knowledge_events(
            id INTEGER PRIMARY KEY,
            text_id INTEGER NOT NULL REFERENCES knowledge_texts(id) ON DELETE CASCADE,
            occurred_utc_ticks INTEGER NOT NULL
        );
        CREATE INDEX ix_knowledge_events_text_time ON knowledge_events(text_id, occurred_utc_ticks);
        CREATE INDEX ix_knowledge_events_time ON knowledge_events(occurred_utc_ticks);
        CREATE VIEW knowledge_summary AS
            SELECT t.id, t.kind, t.normalized, count(*) AS event_count,
                min(e.occurred_utc_ticks) AS first_seen, max(e.occurred_utc_ticks) AS last_seen
            FROM knowledge_texts t JOIN knowledge_events e ON e.text_id=t.id
            GROUP BY t.id;
        PRAGMA user_version=1;
        """;
}
