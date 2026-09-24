using ImageToolkit.Domain.Assistant;

namespace ImageToolkit.Infrastructure.Assistant.Knowledge;

/// <summary>
/// Defers directory validation until an assistant operation, where failures are isolated
/// by the assistant UI instead of preventing the image-processing application from starting.
/// </summary>
public sealed class DeferredKnowledgeStore(Func<IKnowledgeStore> factory) : IKnowledgeStore
{
    private readonly Lazy<IKnowledgeStore> _store = new(factory);

    public async Task RecordAsync(KnowledgeKind kind, string text, CancellationToken cancellationToken) =>
        await _store.Value.RecordAsync(kind, text, cancellationToken).ConfigureAwait(false);

    public async Task ReplacePreferencesAsync(IReadOnlyList<KnowledgeEntry> expectedPreferences,
        IReadOnlyList<string> preferences, CancellationToken cancellationToken) =>
        await _store.Value.ReplacePreferencesAsync(expectedPreferences, preferences, cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<KnowledgeEntry>> ReadAsync(string? query, int limit, CancellationToken cancellationToken) =>
        await _store.Value.ReadAsync(query, limit, cancellationToken).ConfigureAwait(false);

    public async Task<KnowledgeUsage> GetUsageAsync(CancellationToken cancellationToken) =>
        await _store.Value.GetUsageAsync(cancellationToken).ConfigureAwait(false);

    public async Task ClearAsync(KnowledgeDeleteFilter filter, CancellationToken cancellationToken) =>
        await _store.Value.ClearAsync(filter, cancellationToken).ConfigureAwait(false);

    public async Task CompactAsync(CancellationToken cancellationToken) =>
        await _store.Value.CompactAsync(cancellationToken).ConfigureAwait(false);
}
