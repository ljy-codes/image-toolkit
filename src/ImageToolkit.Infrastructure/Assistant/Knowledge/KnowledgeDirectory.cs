namespace ImageToolkit.Infrastructure.Assistant.Knowledge;

/// <summary>Never follows reparse points, and never deletes user files.</summary>
internal sealed class KnowledgeDirectory
{
    internal const string DatabaseName = "knowledge.db";
    internal const long PageSize = 4096;
    internal const long GrowthBudget = 128 * 1024;
    internal const long JournalOverhead = 64 * 1024;
    private readonly Func<string, long> availableDiskBytes;
    internal string Path { get; }
    internal string DatabasePath => System.IO.Path.Combine(Path, DatabaseName);
    internal long QuotaBytes { get; }

    internal KnowledgeDirectory(string directory, long quotaBytes, Func<string, long>? availableDiskBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (quotaBytes <= 0 || quotaBytes > 5L * 1024 * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(quotaBytes), "配额必须大于零且不超过 5 GiB。");
        Path = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(directory));
        QuotaBytes = quotaBytes;
        this.availableDiskBytes = availableDiskBytes ??
            (path => new DriveInfo(System.IO.Path.GetPathRoot(path)!).AvailableFreeSpace);
        ValidateAncestors();
    }

    internal void ValidateAncestors()
    {
        for (DirectoryInfo? current = new(Path); current != null; current = current.Parent)
            RejectLink(current.FullName);
    }

    private static void RejectLink(string path)
    {
        // GetAttributes also detects dangling links; Exists alone does not.
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new KnowledgeStorageException("知识库目录或文件含符号链接/重解析点，请使用独立的本地普通目录。");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    internal (long Used, long Database) Measure()
    {
        ValidateAncestors();
        long used = 0;
        long database = 0;
        var count = 0;
        var pending = new Stack<(string Path, int Depth)>();
        if (Directory.Exists(Path))
            pending.Push((Path, 0));
        while (pending.TryPop(out var item))
        {
            RejectLink(item.Path);
            if (item.Depth > 32)
                throw new KnowledgeStorageException("知识库目录层级异常，请使用独立目录。");
            foreach (var child in Directory.EnumerateFileSystemEntries(item.Path))
            {
                if (++count > 10000)
                    throw new KnowledgeStorageException("知识库目录文件过多，请使用独立目录。");
                RejectLink(child);
                if ((File.GetAttributes(child) & FileAttributes.Directory) != 0)
                    pending.Push((child, item.Depth + 1));
                else
                {
                    var length = new FileInfo(child).Length;
                    used = checked(used + length);
                    if (string.Equals(child, DatabasePath, StringComparison.OrdinalIgnoreCase))
                        database = length;
                }
            }
        }
        return (used, database);
    }

    internal void RequireWriteSpace(long growth = GrowthBudget)
    {
        var (used, database) = Measure();
        // Two database sizes cover a pessimistic rollback journal (page data,
        // record/sector headers), without ever requiring a full VACUUM copy.
        var reserve = checked(2 * database + JournalOverhead + growth);
        if (used > QuotaBytes || reserve > QuotaBytes - used)
            throw new KnowledgeStorageException("个人知识库已达到安全容量上限，有限整理无法腾出足够空间；请清理知识或释放目录空间。");
        var diskFloor = Math.Max(1024 * 1024, Math.Min(64L * 1024 * 1024, QuotaBytes / 16));
        if (availableDiskBytes(Path) < reserve + diskFloor)
            throw new KnowledgeStorageException("磁盘可用空间不足，已暂停知识库写入；请先释放磁盘空间。");
    }

    internal bool HasWriteSpace(long growth)
    {
        try { RequireWriteSpace(growth); return true; }
        catch (KnowledgeStorageException) { return false; }
    }

    internal long MaximumPages()
    {
        var (used, database) = Measure();
        var otherBytes = used - database;
        // Keep permanent journal headroom even at the SQLite page ceiling.
        var quotaPages = Math.Max(1, (QuotaBytes - otherBytes - JournalOverhead) / (3 * PageSize));
        var operationPages = Math.Max(1, database / PageSize) + GrowthBudget / PageSize;
        return Math.Min(quotaPages, operationPages);
    }
}
