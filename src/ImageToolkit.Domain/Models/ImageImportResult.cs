namespace ImageToolkit.Domain.Models;

public sealed record ImageImportResult(
    IReadOnlyList<string> Files,
    IReadOnlyList<RejectedPath> Rejected,
    IReadOnlyList<ImageImportEntry>? SourceEntries = null)
{
    public IReadOnlyList<ImageImportEntry> Entries { get; } =
        SourceEntries ?? Files.Select(ImageImportEntry.FromFile).ToArray();

    public static ImageImportResult FromEntries(
        IReadOnlyList<ImageImportEntry> entries, IReadOnlyList<RejectedPath> rejected) =>
        new(new EntryPaths(entries), rejected, entries);

    private sealed class EntryPaths(IReadOnlyList<ImageImportEntry> entries) : IReadOnlyList<string>
    {
        public int Count => entries.Count;
        public string this[int index] => entries[index].SourcePath;
        public IEnumerator<string> GetEnumerator()
        {
            foreach (var entry in entries)
                yield return entry.SourcePath;
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
