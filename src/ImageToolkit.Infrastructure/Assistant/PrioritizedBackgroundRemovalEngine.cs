using ImageToolkit.Domain.Assistant;
using ImageToolkit.Domain.Enums;
using ImageToolkit.Domain.Interfaces;

namespace ImageToolkit.Infrastructure.Assistant;

/// <summary>Protects AI previews as well as batch cutout from competing language-model inference.</summary>
public sealed class PrioritizedBackgroundRemovalEngine(
    IBackgroundRemovalEngine inner,
    IAssistantResourceCoordinator coordinator) : IBackgroundRemovalEngine
{
    public async Task RemoveBackgroundAsync(
        Stream input, Stream output, BackgroundRemovalMode mode, CancellationToken cancellationToken)
    {
        if (mode == BackgroundRemovalMode.Disabled)
        {
            await inner.RemoveBackgroundAsync(input, output, mode, cancellationToken).ConfigureAwait(false);
            return;
        }
        using var priority = await coordinator.AcquireImagePriorityAsync(cancellationToken).ConfigureAwait(false);
        await inner.RemoveBackgroundAsync(input, output, mode, cancellationToken).ConfigureAwait(false);
    }
}
