using ImageToolkit.Domain.Assistant;
using ImageToolkit.Infrastructure.Assistant.Knowledge;
using Microsoft.Data.Sqlite;

namespace ImageToolkit.Infrastructure.Tests;

public sealed class AssistantKnowledgeStoreTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "AssistantKnowledgeTests", Guid.NewGuid().ToString("N"));
    private DateTimeOffset now = new(2026, 9, 8, 12, 0, 0, TimeSpan.Zero);
    private long freeBytes = long.MaxValue;

    private SqliteKnowledgeStore Store(long quota = 8 * 1024 * 1024) =>
        new(directory, quotaBytes: quota, availableDiskBytes: _ => freeBytes, clock: () => now);

    [Theory]
    [InlineData(KnowledgeKind.Habit)]
    [InlineData(KnowledgeKind.Feedback)]
    [InlineData(KnowledgeKind.Preference)]
    [InlineData(KnowledgeKind.Conversation)]
    public async Task NormalizedDuplicatesKeepIndependentSourceDates(KnowledgeKind kind)
    {
        var store = Store();
        var first = now;
        await store.RecordAsync(kind, "  中文   cafe\u0301  ", default);
        now = now.AddHours(1);
        await store.RecordAsync(kind, "中文 café", default);
        var entry = Assert.Single(await store.ReadAsync("café", 10, default));
        Assert.Equal(2, entry.Count);
        Assert.Equal(first, entry.FirstSeen);
        Assert.Equal(now, entry.LastSeen);
        Assert.Equal(kind, entry.Kind);
        Assert.Contains("中文 café", entry.Text);
        Assert.Contains("2", entry.Text);
        Assert.Equal(entry, Assert.Single(await Store().ReadAsync(null, 10, default)));
    }

    [Fact]
    public async Task DateDeletionRebuildsCountFirstLastAndRemovesEmptySummary()
    {
        var store = Store();
        var first = now;
        for (var i = 0; i < 4; i++)
        {
            now = first.AddDays(i);
            await store.RecordAsync(KnowledgeKind.Habit, "质量=90", default);
        }
        await store.ClearAsync(new(FromInclusive: first.AddDays(1), ToExclusive: first.AddDays(3)), default);
        var entry = Assert.Single(await store.ReadAsync(null, 10, default));
        Assert.Equal(2, entry.Count);
        Assert.Equal(first, entry.FirstSeen);
        Assert.Equal(first.AddDays(3), entry.LastSeen);
        await store.ClearAsync(new(ToExclusive: first.AddDays(1)), default);
        entry = Assert.Single(await store.ReadAsync(null, 10, default));
        Assert.Equal(1, entry.Count);
        Assert.Equal(first.AddDays(3), entry.FirstSeen);
        await store.ClearAsync(new(FromInclusive: first.AddDays(3)), default);
        Assert.Empty(await Store().ReadAsync(null, 10, default));
    }

    [Fact]
    public async Task KindFilterOnlyDeletesSelectedKind()
    {
        var store = Store();
        foreach (var kind in Enum.GetValues<KnowledgeKind>())
            await store.RecordAsync(kind, "保留透明背景", default);
        await store.ClearAsync(new(KnowledgeKind.Feedback), default);
        var entries = await store.ReadAsync(null, 20, default);
        Assert.Equal(3, entries.Count);
        Assert.DoesNotContain(entries, e => e.Kind == KnowledgeKind.Feedback);
    }

    [Fact]
    public async Task SearchTreatsUnicodeAndSqlWildcardsAsLiteralText()
    {
        var store = Store();
        await store.RecordAsync(KnowledgeKind.Feedback, "中文🖼 喜欢 100%_清晰 ' OR 1=1 --", default);
        await store.RecordAsync(KnowledgeKind.Habit, "其他设置", default);
        Assert.Single(await store.ReadAsync("🖼", 10, default));
        Assert.Single(await store.ReadAsync("%_", 10, default));
        Assert.Single(await store.ReadAsync("' OR 1=1 --", 10, default));
        Assert.Empty(await store.ReadAsync("不存在", 10, default));
        Assert.Single(await store.ReadAsync(null, 1, default));
    }

    [Fact]
    public async Task SearchPreservesUnicodeOrdinalCaseMatchingAndAppliesLimitAfterFiltering()
    {
        var store = Store();
        await store.RecordAsync(KnowledgeKind.Preference, "CAFÉ 输出偏好", default);
        now = now.AddMinutes(1);
        await store.RecordAsync(KnowledgeKind.Habit, "不相关记录", default);
        var entry = Assert.Single(await store.ReadAsync("café", 1, default));
        Assert.Contains("CAFÉ", entry.Text);
        Assert.Empty(await store.ReadAsync("İ", 1, default));
    }

    [Fact]
    public async Task OversizeIsRejectedRatherThanTruncated()
    {
        var store = Store();
        await Assert.ThrowsAsync<ArgumentException>(() => store.RecordAsync(KnowledgeKind.Feedback, new string('中', 4097), default));
        await Assert.ThrowsAsync<ArgumentException>(() => store.RecordAsync(KnowledgeKind.Feedback, new string('中', 3000), default));
        await Assert.ThrowsAsync<ArgumentException>(() => store.RecordAsync(KnowledgeKind.Habit, " \t\n ", default));
        Assert.Empty(await store.ReadAsync(null, 10, default));
    }

    [Fact]
    public async Task LowDiskRefusesWriteWithoutLosingExistingPreference()
    {
        var store = Store();
        await store.RecordAsync(KnowledgeKind.Preference, "不改变颜色", default);
        freeBytes = 0;
        var ex = await Assert.ThrowsAsync<KnowledgeStorageException>(() => store.RecordAsync(KnowledgeKind.Habit, "质量=80", default));
        Assert.Contains("磁盘", ex.Message);
        Assert.Single(await store.ReadAsync(null, 10, default));
    }

    [Fact]
    public async Task DirectoryQuotaIncludesUnrelatedNestedFilesAndDoesNotDeleteThem()
    {
        var store = Store(1024 * 1024);
        await store.RecordAsync(KnowledgeKind.Preference, "永远保留", default);
        var nested = Path.Combine(directory, "other");
        Directory.CreateDirectory(nested);
        var unrelated = Path.Combine(nested, "keep.bin");
        await File.WriteAllBytesAsync(unrelated, new byte[950 * 1024]);
        await Assert.ThrowsAsync<KnowledgeStorageException>(() => store.RecordAsync(KnowledgeKind.Habit, "新内容", default));
        Assert.True(File.Exists(unrelated));
        Assert.Single(await store.ReadAsync(null, 10, default));
        Assert.True((await store.GetUsageAsync(default)).UsedBytes >= 950 * 1024);
    }

    [Fact]
    public async Task TinyQuotaFailsBeforeCreatingDatabase()
    {
        var store = Store(4096);
        await Assert.ThrowsAsync<KnowledgeStorageException>(() => store.RecordAsync(KnowledgeKind.Habit, "设置", default));
        Assert.Empty(Directory.Exists(directory) ? Directory.GetFiles(directory) : []);
    }

    [Fact]
    public async Task CancelledOperationsDoNotMutateOrResurrectData()
    {
        var store = Store();
        await store.RecordAsync(KnowledgeKind.Habit, "保留", default);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.RecordAsync(KnowledgeKind.Habit, "取消", cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.ClearAsync(new(), cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.CompactAsync(cts.Token));
        Assert.Single(await store.ReadAsync(null, 10, default));
        await store.ClearAsync(new(), default);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.RecordAsync(KnowledgeKind.Habit, "取消", cts.Token));
        await store.CompactAsync(default);
        Assert.Empty(await Store().ReadAsync(null, 10, default));
    }

    [Fact]
    public async Task ParallelInstancesSerializeAndClearLeavesNoDerivedRows()
    {
        var stores = new[] { Store(), Store() };
        await Task.WhenAll(Enumerable.Range(0, 80).Select(i => Task.Run(() =>
            stores[i % 2].RecordAsync(KnowledgeKind.Habit, "并发记录", default))));
        Assert.Equal(80, Assert.Single(await Store().ReadAsync(null, 10, default)).Count);
        await Task.WhenAll(stores[0].ClearAsync(new(), default), stores[1].CompactAsync(default));
        Assert.Empty(await Store().ReadAsync(null, 10, default));
    }

    [Fact]
    public async Task ClearReclaimsPagesAndDeleteJournalLeavesNoSidecars()
    {
        var store = Store();
        for (var i = 0; i < 180; i++)
            await store.RecordAsync(KnowledgeKind.Feedback, $"{i} {new string('文', 1800)}", default);
        var before = await store.GetUsageAsync(default);
        await store.ClearAsync(new(), default);
        await store.CompactAsync(default);
        var after = await store.GetUsageAsync(default);
        Assert.Equal(0, after.EntryCount);
        Assert.True(after.UsedBytes < before.UsedBytes / 2, $"{before.UsedBytes} -> {after.UsedBytes}");
        Assert.DoesNotContain(Directory.GetFiles(directory), p => p.EndsWith("-wal") || p.EndsWith("-journal") || p.EndsWith("-shm"));
    }

    [Fact]
    public async Task CorruptDatabaseIsPreservedAndReported()
    {
        await Store().RecordAsync(KnowledgeKind.Preference, "内容", default);
        var database = Assert.Single(Directory.GetFiles(directory, "*.db"));
        byte[] corrupt = [0x42, 0x61, 0x64, 0x21, 0x00, 0x19];
        await File.WriteAllBytesAsync(database, corrupt);
        var ex = await Assert.ThrowsAsync<KnowledgeStorageException>(() => Store().ReadAsync(null, 10, default));
        Assert.Contains("损坏", ex.Message);
        Assert.Equal(corrupt, await File.ReadAllBytesAsync(database));
    }

    [Fact]
    public async Task MaintenanceExpiresConversationButNotExplicitPreference()
    {
        var store = Store();
        await store.RecordAsync(KnowledgeKind.Conversation, "旧对话", default);
        await store.RecordAsync(KnowledgeKind.Preference, "明确偏好", default);
        now = now.AddDays(31);
        await store.CompactAsync(default);
        Assert.Equal(KnowledgeKind.Preference, Assert.Single(await store.ReadAsync(null, 10, default)).Kind);
    }

    [Fact]
    public async Task CancellationDuringWritePreparationDoesNotCommit()
    {
        await Store().RecordAsync(KnowledgeKind.Preference, "原偏好", default);
        using var cts = new CancellationTokenSource();
        var store = new SqliteKnowledgeStore(directory, availableDiskBytes: _ =>
        {
            cts.Cancel();
            return long.MaxValue;
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.RecordAsync(KnowledgeKind.Habit, "不得写入", cts.Token));
        Assert.Single(await Store().ReadAsync(null, 10, default));
    }

    [Fact]
    public async Task ExpiredConversationIsNotReturnedEvenBeforeMaintenance()
    {
        var store = Store();
        await store.RecordAsync(KnowledgeKind.Conversation, "同一句话", default);
        now = now.AddDays(29);
        await store.RecordAsync(KnowledgeKind.Conversation, "同一句话", default);
        now = now.AddDays(2);
        var entry = Assert.Single(await store.ReadAsync(null, 10, default));
        Assert.Equal(1, entry.Count);
        Assert.Equal(now.AddDays(-2), entry.FirstSeen);
    }

    [Fact]
    public async Task SmallQuotaPrunesNonPreferencesAndPreservesPreference()
    {
        var store = Store(1024 * 1024);
        await store.RecordAsync(KnowledgeKind.Preference, "明确偏好必须保留", default);
        for (var i = 0; i < 90; i++)
            await store.RecordAsync(KnowledgeKind.Feedback, $"{i} {new string('文', 1500)}", default);
        var entries = await store.ReadAsync(null, 1000, default);
        Assert.Contains(entries, e => e.Kind == KnowledgeKind.Preference);
        Assert.InRange(entries.Count, 2, 90);
        Assert.True((await store.GetUsageAsync(default)).UsedBytes <= 1024 * 1024);
    }

    [Fact]
    public async Task EventCeilingDoesNotSilentlyDropExplicitPreferences()
    {
        var store = Store(32 * 1024 * 1024);
        await store.RecordAsync(KnowledgeKind.Preference, "明确偏好", default);
        SeedEvents(SqliteKnowledgeStore.MaximumEvents - 1);
        var ex = await Assert.ThrowsAsync<KnowledgeStorageException>(() => store.RecordAsync(KnowledgeKind.Preference, "明确偏好", default));
        Assert.Contains("数量", ex.Message);
        Assert.Equal(SqliteKnowledgeStore.MaximumEvents, Assert.Single(await store.ReadAsync(null, 10, default)).Count);
    }

    [Fact]
    public async Task EventCeilingPrunesNonPreferencesWithinBoundedBatch()
    {
        var store = Store(32 * 1024 * 1024);
        await store.RecordAsync(KnowledgeKind.Habit, "设置", default);
        SeedEvents(SqliteKnowledgeStore.MaximumEvents - 1);
        await store.RecordAsync(KnowledgeKind.Habit, "设置", default);
        Assert.Equal(SqliteKnowledgeStore.MaximumEvents - 511, Assert.Single(await store.ReadAsync(null, 10, default)).Count);
    }

    [Fact]
    public async Task TextCeilingPreservesExplicitPreferencesAndFailsFriendly()
    {
        var store = Store(32 * 1024 * 1024);
        await store.RecordAsync(KnowledgeKind.Preference, "第一条", default);
        using (var connection = RawConnection())
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                WITH RECURSIVE seq(n) AS (VALUES(1) UNION ALL SELECT n+1 FROM seq WHERE n<$count)
                INSERT INTO knowledge_texts(kind, normalized) SELECT 2, '偏好' || n FROM seq;
                INSERT INTO knowledge_events(text_id, occurred_utc_ticks)
                SELECT id, $time FROM knowledge_texts WHERE id<>1;
                """;
            command.Parameters.AddWithValue("$count", SqliteKnowledgeStore.MaximumTexts - 1);
            command.Parameters.AddWithValue("$time", now.UtcTicks);
            command.ExecuteNonQuery();
        }
        await Assert.ThrowsAsync<KnowledgeStorageException>(() => store.RecordAsync(KnowledgeKind.Preference, "超出文本数", default));
        Assert.Equal(SqliteKnowledgeStore.MaximumTexts, (await store.GetUsageAsync(default)).EntryCount);
    }

    [Fact]
    public async Task ConversationEventCeilingKeepsLatestSourceDates()
    {
        var store = Store();
        await store.RecordAsync(KnowledgeKind.Conversation, "对话", default);
        SeedEvents(SqliteKnowledgeStore.MaximumConversationEvents - 1);
        now = now.AddSeconds(1);
        await store.RecordAsync(KnowledgeKind.Conversation, "对话", default);
        var entry = Assert.Single(await store.ReadAsync(null, 10, default));
        Assert.Equal(SqliteKnowledgeStore.MaximumConversationEvents, entry.Count);
        Assert.Equal(now, entry.LastSeen);
    }

    [Fact]
    public async Task WaitingCancelledAppendCannotRunAfterClear()
    {
        await Store().RecordAsync(KnowledgeKind.Preference, "偏好", default);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var blocker = new SqliteKnowledgeStore(directory, availableDiskBytes: _ =>
        {
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
            return long.MaxValue;
        });
        var clearing = blocker.ClearAsync(new(), default);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        using var cts = new CancellationTokenSource();
        var writing = Store().RecordAsync(KnowledgeKind.Habit, "不得复活", cts.Token);
        try
        {
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writing);
        }
        finally { release.Set(); }
        await clearing;
        Assert.Empty(await Store().ReadAsync(null, 10, default));
    }

    [Fact]
    public async Task ClearIsSourceAndSummaryAtomicAndSecureDeleteRemovesText()
    {
        var store = Store();
        const string marker = "unique-forgotten-feedback-832789173892739";
        await store.RecordAsync(KnowledgeKind.Feedback, marker, default);
        await store.ClearAsync(new(), default);
        using (var connection = RawConnection())
        {
            using var command = connection.CreateCommand();
            foreach (var table in new[] { "knowledge_events", "knowledge_texts", "knowledge_summary" })
            {
                command.CommandText = $"SELECT count(*) FROM {table};";
                Assert.Equal(0L, command.ExecuteScalar());
            }
            command.CommandText = "PRAGMA foreign_key_check;";
            Assert.Null(command.ExecuteScalar());
            command.CommandText = "PRAGMA integrity_check;";
            Assert.Equal("ok", command.ExecuteScalar());
        }
        Assert.DoesNotContain(marker, System.Text.Encoding.UTF8.GetString(await File.ReadAllBytesAsync(Path.Combine(directory, "knowledge.db"))));
    }

    [Fact]
    public async Task ExistingUnexpectedJournalNeedsDiskPreflightBeforeOpen()
    {
        var store = Store();
        await store.RecordAsync(KnowledgeKind.Preference, "偏好", default);
        var journal = Path.Combine(directory, "knowledge.db-journal");
        await File.WriteAllBytesAsync(journal, new byte[512]);
        freeBytes = 0;
        await Assert.ThrowsAsync<KnowledgeStorageException>(() => store.ReadAsync(null, 10, default));
        Assert.True(File.Exists(journal));
    }

    [Fact]
    public async Task CancellationInsideSourceTransactionRollsBack()
    {
        await Store().RecordAsync(KnowledgeKind.Preference, "保留偏好", default);
        using var cts = new CancellationTokenSource();
        var store = new SqliteKnowledgeStore(directory, availableDiskBytes: _ => long.MaxValue, clock: () =>
        {
            cts.Cancel();
            return now;
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.RecordAsync(KnowledgeKind.Feedback, "取消反馈", cts.Token));
        Assert.Equal(KnowledgeKind.Preference, Assert.Single(await Store().ReadAsync(null, 10, default)).Kind);
        using var connection = RawConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM knowledge_events;";
        Assert.Equal(1L, command.ExecuteScalar());
    }

    [Theory]
    [InlineData(61, 512)]
    [InlineData(81, 2048)]
    public async Task MaintenanceThresholdsUseBoundedCleanup(int percent, int deleted)
    {
        const int quota = 8 * 1024 * 1024;
        var store = Store(quota);
        await store.RecordAsync(KnowledgeKind.Habit, "重复设置", default);
        SeedEvents(2999);
        await store.RecordAsync(KnowledgeKind.Preference, "保留偏好", default);
        var used = (await store.GetUsageAsync(default)).UsedBytes;
        var filler = Path.Combine(directory, "not-ours.bin");
        await File.WriteAllBytesAsync(filler, new byte[quota * percent / 100 - used]);
        Assert.NotNull((await store.GetUsageAsync(default)).Notice);
        await store.CompactAsync(default);
        var entries = await store.ReadAsync(null, 10, default);
        Assert.Equal(3000 - deleted, entries.Single(e => e.Kind == KnowledgeKind.Habit).Count);
        Assert.Equal(1, entries.Single(e => e.Kind == KnowledgeKind.Preference).Count);
        Assert.True(File.Exists(filler));
    }

    [Fact]
    public async Task DateFiltersUseUtcInstantsAndValidateRanges()
    {
        var store = Store();
        now = new DateTimeOffset(2026, 9, 8, 20, 0, 0, TimeSpan.FromHours(8));
        await store.RecordAsync(KnowledgeKind.Feedback, "中文日期", default);
        await Assert.ThrowsAsync<ArgumentException>(() => store.ClearAsync(new(FromInclusive: now, ToExclusive: now), default));
        await store.ClearAsync(new(FromInclusive: now.ToUniversalTime(), ToExclusive: now.ToUniversalTime().AddTicks(1)), default);
        Assert.Empty(await store.ReadAsync(null, 10, default));
    }

    [Fact]
    public async Task RolledBackInitialSchemaCanBeRetriedWithoutDeletingDatabase()
    {
        Directory.CreateDirectory(directory);
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "knowledge.db"),
            Pooling = false
        }.ToString()))
        {
            connection.Open();
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "CREATE TABLE cancelled_initialization(id INTEGER PRIMARY KEY);";
            command.ExecuteNonQuery();
            transaction.Rollback();
        }
        await Store().RecordAsync(KnowledgeKind.Preference, "重新尝试", default);
        Assert.Single(await Store().ReadAsync(null, 10, default));
    }

    [Fact]
    public async Task UnknownExistingSchemaIsPreservedRatherThanInitialized()
    {
        await Store().RecordAsync(KnowledgeKind.Preference, "保留", default);
        using (var connection = RawConnection())
        {
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version=9;";
            command.ExecuteNonQuery();
        }
        await Assert.ThrowsAsync<KnowledgeStorageException>(() => Store().RecordAsync(KnowledgeKind.Habit, "不能写入", default));
        using var preserved = RawConnection();
        using var read = preserved.CreateCommand();
        read.CommandText = "SELECT normalized FROM knowledge_texts;";
        Assert.Equal("保留", read.ExecuteScalar());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DirectoryJunctionIsRejectedWithoutFollowingTarget(bool rootLink)
    {
        // Junctions do not require Windows symlink privilege.
        var outside = directory + "-outside";
        Directory.CreateDirectory(outside);
        Directory.CreateDirectory(directory);
        var link = Path.Combine(directory, "junction");
        var start = new System.Diagnostics.ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add($"New-Item -ItemType Junction -Path '{link.Replace("'", "''")}' -Target '{outside.Replace("'", "''")}' -ErrorAction Stop | Out-Null");
        try
        {
            using var process = System.Diagnostics.Process.Start(start)!;
            await process.WaitForExitAsync();
            Assert.Equal(0, process.ExitCode);
            var marker = Path.Combine(outside, "keep.txt");
            await File.WriteAllTextAsync(marker, "must survive");
            if (rootLink)
                Assert.Throws<KnowledgeStorageException>(() => new SqliteKnowledgeStore(link));
            else
                await Assert.ThrowsAsync<KnowledgeStorageException>(() => Store().RecordAsync(KnowledgeKind.Habit, "设置", default));
            Assert.Equal("must survive", await File.ReadAllTextAsync(marker));
            Assert.False(File.Exists(Path.Combine(outside, "knowledge.db")));
        }
        finally
        {
            // Remove only the junction itself, never recursively traverse its target.
            if (Directory.Exists(link))
                Directory.Delete(link, recursive: false);
            var marker = Path.Combine(outside, "keep.txt");
            if (File.Exists(marker))
                File.Delete(marker);
            Directory.Delete(outside, recursive: false);
        }
    }

    private SqliteConnection RawConnection()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "knowledge.db"),
            Pooling = false,
            Mode = SqliteOpenMode.ReadWrite
        }.ToString());
        connection.Open();
        return connection;
    }

    private void SeedEvents(int count)
    {
        using var connection = RawConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            WITH RECURSIVE seq(n) AS (VALUES(1) UNION ALL SELECT n+1 FROM seq WHERE n<$count)
            INSERT INTO knowledge_events(text_id, occurred_utc_ticks) SELECT 1, $time FROM seq;
            """;
        command.Parameters.AddWithValue("$count", count);
        command.Parameters.AddWithValue("$time", now.UtcTicks);
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "AssistantKnowledgeTests")) + Path.DirectorySeparatorChar;
        var target = Path.GetFullPath(directory);
        if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Unsafe test cleanup path.");
        if (Directory.Exists(target))
            Directory.Delete(target, recursive: true);
    }
}
