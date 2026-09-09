using ImageToolkit.Domain.Assistant;
using ImageToolkit.Infrastructure.Assistant.Knowledge;

namespace ImageToolkit.Infrastructure.Tests;

public sealed class DeferredKnowledgeStoreTests
{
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
