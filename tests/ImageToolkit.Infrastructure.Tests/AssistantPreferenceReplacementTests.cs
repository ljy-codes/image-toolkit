using ImageToolkit.Domain.Assistant;
using ImageToolkit.Infrastructure.Assistant.Knowledge;
using Microsoft.Data.Sqlite;

namespace ImageToolkit.Infrastructure.Tests;

public sealed class AssistantPreferenceReplacementTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "AssistantPreferenceReplacementTests", Guid.NewGuid().ToString("N"));
    private SqliteKnowledgeStore Store() => new(directory, availableDiskBytes: _ => long.MaxValue);

    [Fact]
    public async Task Replacement_is_persistent_preserves_other_kinds_and_summary_and_supports_empty()
    {
        var store = Store();
        foreach (var kind in Enum.GetValues<KnowledgeKind>())
            await store.RecordAsync(kind, kind == KnowledgeKind.Preference ? "旧自定义偏好" : $"保留{kind}", default);
        var before = await store.ReadAsync(null, 5000, default);
        await Replace(store, before.Where(e => e.Kind == KnowledgeKind.Preference).ToArray(), ["清晰度优先", "不覆盖原图"]);
        var after = await Store().ReadAsync(null, 5000, default);
        Assert.Equal(before.Where(e => e.Kind != KnowledgeKind.Preference).OrderBy(e => e.Id),
            after.Where(e => e.Kind != KnowledgeKind.Preference).OrderBy(e => e.Id));
        Assert.Equal(2, after.Count(e => e.Kind == KnowledgeKind.Preference));
        Assert.DoesNotContain(after, e => e.Text.Contains("旧自定义偏好"));
        using (var connection = Raw())
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT count(*) FROM knowledge_summary WHERE kind=2;";
            Assert.Equal(2L, command.ExecuteScalar());
            command.CommandText = "PRAGMA user_version;";
            Assert.Equal(1L, command.ExecuteScalar());
        }
        await Replace(store, after.Where(e => e.Kind == KnowledgeKind.Preference).ToArray(), []);
        Assert.DoesNotContain(await Store().ReadAsync(null, 5000, default), e => e.Kind == KnowledgeKind.Preference);
    }

    [Fact]
    public async Task Insert_failure_rolls_back_deleted_preferences_and_other_entries()
    {
        var store = Store();
        await store.RecordAsync(KnowledgeKind.Preference, "不覆盖原图", default);
        await store.RecordAsync(KnowledgeKind.Feedback, "保留反馈", default);
        var before = await store.ReadAsync(null, 5000, default);
        using (var connection = Raw())
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TRIGGER fail_replacement BEFORE INSERT ON knowledge_events
                BEGIN SELECT RAISE(ABORT, 'test insertion failure'); END;
                """;
            command.ExecuteNonQuery();
        }
        await Assert.ThrowsAsync<KnowledgeStorageException>(() =>
            Replace(store, before.Where(e => e.Kind == KnowledgeKind.Preference).ToArray(), ["允许覆盖原图"]));
        Assert.Equal(before, await Store().ReadAsync(null, 5000, default));
    }

    [Fact]
    public async Task Concurrent_change_rejects_stale_confirmation_without_erasing_new_data()
    {
        var store = Store();
        await store.RecordAsync(KnowledgeKind.Preference, "不覆盖原图", default);
        var snapshot = await store.ReadAsync(null, 5000, default);
        await Store().RecordAsync(KnowledgeKind.Preference, "另一个窗口新保存", default);
        var current = await store.ReadAsync(null, 5000, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Replace(store, snapshot, ["清晰度优先"]));
        Assert.Equal(current, await store.ReadAsync(null, 5000, default));
    }

    [Fact]
    public async Task Invalid_or_cancelled_replacement_cannot_delete_old_values()
    {
        var store = Store();
        await store.RecordAsync(KnowledgeKind.Preference, "旧偏好", default);
        var snapshot = await store.ReadAsync(null, 5000, default);
        await Assert.ThrowsAsync<ArgumentException>(() => Replace(store, snapshot, ["有效", " "]));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Replace(store, snapshot, ["新偏好"], cts.Token));
        Assert.Equal(snapshot, await store.ReadAsync(null, 5000, default));
    }

    [Fact]
    public async Task Cancellation_after_delete_rolls_back_before_commit()
    {
        using var cts = new CancellationTokenSource();
        var cancelOnClock = false;
        var store = new SqliteKnowledgeStore(directory, availableDiskBytes: _ => long.MaxValue, clock: () =>
        {
            if (cancelOnClock) cts.Cancel();
            return DateTimeOffset.UtcNow;
        });
        await store.RecordAsync(KnowledgeKind.Preference, "保留旧偏好", default);
        var snapshot = await store.ReadAsync(null, 5000, default);
        cancelOnClock = true;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Replace(store, snapshot, ["新偏好"], cts.Token));
        cancelOnClock = false;
        Assert.Equal(snapshot, await store.ReadAsync(null, 5000, default));
    }

    [Fact]
    public async Task Capacity_failure_cannot_prune_feedback_or_habits_to_make_room()
    {
        var store = Store();
        await store.RecordAsync(KnowledgeKind.Preference, "旧偏好", default);
        using (var connection = Raw())
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                WITH RECURSIVE seq(n) AS (VALUES(1) UNION ALL SELECT n+1 FROM seq WHERE n<4999)
                INSERT INTO knowledge_texts(kind, normalized) SELECT 0, '保留习惯' || n FROM seq;
                INSERT INTO knowledge_events(text_id, occurred_utc_ticks)
                SELECT id, $time FROM knowledge_texts WHERE kind=0;
                """;
            command.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.UtcTicks);
            command.ExecuteNonQuery();
        }
        var snapshot = await store.ReadAsync(null, 5000, default);
        await Assert.ThrowsAsync<KnowledgeStorageException>(() =>
            Replace(store, snapshot.Where(e => e.Kind == KnowledgeKind.Preference).ToArray(), ["新偏好1", "新偏好2"]));
        Assert.Equal(snapshot, await store.ReadAsync(null, 5000, default));
    }

    private SqliteConnection Raw()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "knowledge.db"), Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }

    private static Task Replace(IKnowledgeStore store, IReadOnlyList<KnowledgeEntry> expected,
        IReadOnlyList<string> replacement, CancellationToken ct = default)
    {
        return store.ReplacePreferencesAsync(expected, replacement, ct);
    }

    public void Dispose()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "AssistantPreferenceReplacementTests"));
        var target = Path.GetFullPath(directory);
        if (!string.Equals(Path.GetDirectoryName(target), root, StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParseExact(Path.GetFileName(target), "N", out _))
            throw new InvalidOperationException("Unsafe test cleanup path.");
        if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
    }
}
