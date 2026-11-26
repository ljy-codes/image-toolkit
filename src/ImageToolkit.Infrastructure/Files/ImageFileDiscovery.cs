using ImageToolkit.Domain.Interfaces;
using ImageToolkit.Domain.Models;

namespace ImageToolkit.Infrastructure.Files;

public sealed class ImageFileDiscovery : IImageFileDiscovery
{
    private static readonly HashSet<string> SupportedExtensions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg",
            ".jpeg",
            ".png",
            ".webp",
            ".bmp",
            ".tif",
            ".tiff"
        };

    public Task<ImageImportResult> DiscoverAsync(
        IEnumerable<string> inputPaths,
        bool includeSubdirectories,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(inputPaths);

        var entries = new Dictionary<string, ImageImportEntry>(
            StringComparer.OrdinalIgnoreCase);
        var rejected = new List<RejectedPath>();

        foreach (var rawPath in inputPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                continue;
            }

            string path;
            try
            {
                path = Path.GetFullPath(rawPath);
            }
            catch (Exception exception)
                when (exception is ArgumentException or
                    NotSupportedException or
                    PathTooLongException)
            {
                rejected.Add(new RejectedPath(rawPath, "路径格式无效。"));
                continue;
            }

            if (File.Exists(path))
            {
                AddFile(
                    ImageImportEntry.FromFile(path),
                    entries,
                    rejected);
            }
            else if (Directory.Exists(path))
            {
                DiscoverDirectory(
                    path,
                    includeSubdirectories,
                    entries,
                    rejected,
                    cancellationToken);
            }
            else
            {
                rejected.Add(new RejectedPath(path, "路径不存在。"));
            }
        }

        return Task.FromResult(ImageImportResult.FromEntries(
            entries.Values
                .OrderBy(entry => entry.SourcePath, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            rejected));
    }

    private static void DiscoverDirectory(
        string root,
        bool includeSubdirectories,
        IDictionary<string, ImageImportEntry> entries,
        ICollection<RejectedPath> rejected,
        CancellationToken cancellationToken)
    {
        var directories = new Stack<string>();
        directories.Push(root);

        while (directories.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                foreach (var file in Directory.EnumerateFiles(directory))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    AddFile(
                        ImageImportEntry.FromFolder(root, file),
                        entries,
                        rejected);
                }

                if (!includeSubdirectories)
                {
                    continue;
                }

                foreach (var child in Directory.EnumerateDirectories(directory))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                    {
                        rejected.Add(new RejectedPath(child, "跳过目录链接，避免重复扫描。"));
                        continue;
                    }

                    directories.Push(child);
                }
            }
            catch (Exception exception)
                when (exception is UnauthorizedAccessException or IOException)
            {
                rejected.Add(new RejectedPath(directory, "无法访问该目录。"));
            }
        }
    }

    private static void AddFile(
        ImageImportEntry entry,
        IDictionary<string, ImageImportEntry> entries,
        ICollection<RejectedPath> rejected)
    {
        var extension = Path.GetExtension(entry.SourcePath);
        if (!SupportedExtensions.Contains(extension))
        {
            rejected.Add(new RejectedPath(entry.SourcePath, "不支持该文件格式。"));
            return;
        }

        entries.TryAdd(entry.SourcePath, entry);
    }
}
