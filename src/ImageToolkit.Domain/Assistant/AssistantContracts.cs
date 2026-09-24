namespace ImageToolkit.Domain.Assistant;

public enum KnowledgeKind { Habit, Feedback, Preference, Conversation }

public sealed record KnowledgeEntry(
    string Id, KnowledgeKind Kind, string Text, DateTimeOffset FirstSeen,
    DateTimeOffset LastSeen, long Count);

public sealed record KnowledgeUsage(long UsedBytes, long LimitBytes, int EntryCount, string? Notice = null);

public sealed record KnowledgeDeleteFilter(
    KnowledgeKind? Kind = null, DateTimeOffset? FromInclusive = null,
    DateTimeOffset? ToExclusive = null);

public interface IKnowledgeStore
{
    Task RecordAsync(KnowledgeKind kind, string text, CancellationToken cancellationToken);
    Task<IReadOnlyList<KnowledgeEntry>> ReadAsync(string? query, int limit, CancellationToken cancellationToken);
    Task<KnowledgeUsage> GetUsageAsync(CancellationToken cancellationToken);
    Task ClearAsync(KnowledgeDeleteFilter filter, CancellationToken cancellationToken);
    Task CompactAsync(CancellationToken cancellationToken);
    /// <summary>
    /// Atomically replaces every explicit preference only if the complete snapshot still matches.
    /// Other knowledge kinds are preserved. Unsupported stores must never emulate delete+record.
    /// </summary>
    Task ReplacePreferencesAsync(IReadOnlyList<KnowledgeEntry> expectedPreferences,
        IReadOnlyList<string> preferences, CancellationToken cancellationToken) =>
        throw new NotSupportedException("此知识库不支持原子替换明确偏好。");
}

public sealed record AssistantModelStatus(bool Installed, string Description, long SizeBytes, string? Sha256);

public interface IAssistantModelManager
{
    Task<AssistantModelStatus> GetStatusAsync(CancellationToken cancellationToken);
    Task ImportAsync(string sourcePath, IProgress<string>? progress, CancellationToken cancellationToken);
    Task RemoveAsync(CancellationToken cancellationToken);
}

public interface IOfflineAssistantEngine
{
    Task<string> GenerateAsync(string prompt, CancellationToken cancellationToken);
}

/// <summary>All assistant/model work must use assistant leases; image work cancels and waits for them.</summary>
public interface IAssistantResourceCoordinator
{
    bool IsImageWorkActive { get; }
    Task<T> RunAssistantAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken);
    Task<IDisposable> AcquireImagePriorityAsync(CancellationToken cancellationToken);
    Task CancelAssistantAsync(CancellationToken cancellationToken);
}

public sealed record AssistantPreferences(bool Enabled = false, bool RememberHabits = false);

public interface IAssistantPreferencesStore
{
    Task<AssistantPreferences> LoadAsync(CancellationToken cancellationToken);
    Task SaveAsync(AssistantPreferences preferences, CancellationToken cancellationToken);
}
