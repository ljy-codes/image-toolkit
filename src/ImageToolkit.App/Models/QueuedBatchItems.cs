using ImageToolkit.Domain.Models;

namespace ImageToolkit.App.Models;

internal sealed class QueuedBatchItems(
    IReadOnlyList<ImageQueueItemViewData> items) : IReadOnlyList<BatchItem>
{
    public int Count => items.Count;
    public BatchItem this[int index] => BatchItem.Waiting(items[index].SourcePath);
    public IEnumerator<BatchItem> GetEnumerator()
    {
        for (var index = 0; index < Count; index++)
            yield return this[index];
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
