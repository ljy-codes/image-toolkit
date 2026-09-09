using ImageToolkit.Domain.Assistant;

namespace ImageToolkit.Infrastructure.Assistant.Inference;

/// <summary>Application-wide singleton. Actions must finish cleanup before completing their task.</summary>
public sealed class AssistantResourceCoordinator : IAssistantResourceCoordinator
{
    private readonly object gate = new();
    private TaskCompletionSource changed = NewSignal();
    private Running? running;
    private int imageLeases;
    private int shutdownWaiters;

    public bool IsImageWorkActive { get { lock (gate) return imageLeases != 0; } }

    public async Task<T> RunAssistantAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        Running current;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task wait;
            lock (gate)
            {
                if (imageLeases == 0 && shutdownWaiters == 0 && running is null)
                {
                    current = new Running(cancellationToken);
                    running = current;
                    break;
                }
                wait = changed.Task;
            }
            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            current.Cancellation.Token.ThrowIfCancellationRequested();
            return await action(current.Cancellation.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (gate)
            {
                running = null;
                current.Finished.TrySetResult();
                Pulse();
            }
            // Cancellation requests can race completion. Running coordinates CTS disposal.
            current.Complete();
        }
    }

    public async Task<IDisposable> AcquireImagePriorityAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Running? previous;
        lock (gate)
        {
            imageLeases++;
            previous = running;
            Pulse();
        }
        try
        {
            if (previous is not null)
            {
                previous.Cancel();
                await previous.Finished.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return new ImageLease(this);
        }
        catch
        {
            ReleaseImage();
            throw;
        }
    }

    public async Task CancelAssistantAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Running? previous;
        lock (gate)
        {
            shutdownWaiters++;
            previous = running;
            Pulse();
        }
        try
        {
            if (previous is not null)
            {
                previous.Cancel();
                await previous.Finished.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (gate) { shutdownWaiters--; Pulse(); }
        }
    }

    private void ReleaseImage()
    {
        lock (gate) { imageLeases--; Pulse(); }
    }

    private void Pulse()
    {
        var old = changed;
        changed = NewSignal();
        old.TrySetResult();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class ImageLease(AssistantResourceCoordinator owner) : IDisposable
    {
        private AssistantResourceCoordinator? coordinator = owner;
        public void Dispose() => Interlocked.Exchange(ref coordinator, null)?.ReleaseImage();
    }

    private sealed class Running(CancellationToken token)
    {
        private readonly object gate = new();
        private bool completed;
        private int cancellationRequests;
        public CancellationTokenSource Cancellation { get; } = CancellationTokenSource.CreateLinkedTokenSource(token);
        public TaskCompletionSource Finished { get; } = NewSignal();

        public void Cancel()
        {
            lock (gate)
            {
                if (completed) return;
                cancellationRequests++;
            }
            try { Cancellation.Cancel(); }
            catch (AggregateException) { /* A failing callback must not bypass the cleanup barrier. */ }
            finally
            {
                lock (gate)
                {
                    cancellationRequests--;
                    if (completed && cancellationRequests == 0) Cancellation.Dispose();
                }
            }
        }

        public void Complete()
        {
            lock (gate)
            {
                completed = true;
                if (cancellationRequests == 0) Cancellation.Dispose();
            }
        }
    }
}
