using ImageToolkit.Domain.Assistant;
using ImageToolkit.Infrastructure.Assistant.Knowledge;

namespace ImageToolkit.Infrastructure.Tests;

public sealed class DeferredKnowledgeStoreTests
{
    [Fact]
    public async Task Preference_replacement_is_lazily_forwarded_with_snapshot_and_cancellation()
    {
        var calls = 0;
        var inner = new PreferenceStore();
        IKnowledgeStore store = new DeferredKnowledgeStore(() => { calls++; return inner; });
        Assert.Equal(0, calls);
        var expected = new[] { new KnowledgeEntry("1", KnowledgeKind.Preference, "不覆盖原图",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1) };
        string[] replacement = ["清晰度优先"];
        using var cancellation = new CancellationTokenSource();
        await store.ReplacePreferencesAsync(expected, replacement, cancellation.Token);
        Assert.Equal(1, calls);
        Assert.Same(expected, inner.Expected);
        Assert.Same(replacement, inner.Replacement);
        Assert.Equal(cancellation.Token, inner.Token);
    }

    private sealed class PreferenceStore : IKnowledgeStore
    {
        public IReadOnlyList<KnowledgeEntry>? Expected;
        public IReadOnlyList<string>? Replacement;
        public CancellationToken Token;
        public Task ReplacePreferencesAsync(IReadOnlyList<KnowledgeEntry> expected,
            IReadOnlyList<string> replacement, CancellationToken ct)
        {
            Expected = expected; Replacement = replacement; Token = ct;
            return Task.CompletedTask;
        }
        public Task RecordAsync(KnowledgeKind kind, string text, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<KnowledgeEntry>> ReadAsync(string? query, int limit, CancellationToken ct) => throw new NotSupportedException();
        public Task<KnowledgeUsage> GetUsageAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task ClearAsync(KnowledgeDeleteFilter filter, CancellationToken ct) => throw new NotSupportedException();
        public Task CompactAsync(CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Unsafe_knowledge_directory_does_not_fail_service_construction()
    {
        var calls = 0;
        var store = new DeferredKnowledgeStore(() =>
        {
            calls++;
            throw new IOException("Unsafe assistant directory");
        });
        Assert.Equal(0, calls);
        await Assert.ThrowsAsync<IOException>(() => store.GetUsageAsync(CancellationToken.None));
        await Assert.ThrowsAsync<IOException>(() => store.ReadAsync(null, 10, CancellationToken.None));
        Assert.Equal(1, calls);
    }
}
