using ImageToolkit.Domain.Assistant;
using ImageToolkit.Domain.Enums;
using ImageToolkit.Domain.Interfaces;
using ImageToolkit.Infrastructure.Assistant;

namespace ImageToolkit.Infrastructure.Tests;

public sealed class AssistantImagePriorityTests
{
    [Fact]
    public async Task Image_lease_spans_inner_inference_and_releases_on_failure()
    {
        var coordinator = new Coordinator();
        var inner = new Engine(() =>
        {
            Assert.True(coordinator.IsImageWorkActive);
            throw new InvalidDataException("image failure");
        });
        var wrapper = new PrioritizedBackgroundRemovalEngine(inner, coordinator);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            wrapper.RemoveBackgroundAsync(Stream.Null, Stream.Null, BackgroundRemovalMode.Automatic, default));
        Assert.False(coordinator.IsImageWorkActive);
    }

    [Fact]
    public async Task Disabled_background_removal_does_not_interrupt_assistant()
    {
        var coordinator = new Coordinator();
        var inner = new Engine(() => Assert.False(coordinator.IsImageWorkActive));
        var wrapper = new PrioritizedBackgroundRemovalEngine(inner, coordinator);
        await wrapper.RemoveBackgroundAsync(Stream.Null, Stream.Null, BackgroundRemovalMode.Disabled, default);
        Assert.Equal(0, coordinator.Acquisitions);
    }

    private sealed class Engine(Action run) : IBackgroundRemovalEngine
    {
        public Task RemoveBackgroundAsync(Stream input, Stream output, BackgroundRemovalMode mode, CancellationToken token)
        {
            run();
            return Task.CompletedTask;
        }
    }

    private sealed class Coordinator : IAssistantResourceCoordinator
    {
        public bool IsImageWorkActive { get; private set; }
        public int Acquisitions { get; private set; }
        public Task<IDisposable> AcquireImagePriorityAsync(CancellationToken token)
        {
            IsImageWorkActive = true;
            Acquisitions++;
            return Task.FromResult<IDisposable>(new Lease(() => IsImageWorkActive = false));
        }
        public Task CancelAssistantAsync(CancellationToken token) => Task.CompletedTask;
        public Task<T> RunAssistantAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken token) => action(token);
        private sealed class Lease(Action release) : IDisposable { public void Dispose() => release(); }
    }
}
