using System.Security.AccessControl;
using System.Security.Principal;
using ImageToolkit.Domain.Models;
using ImageToolkit.Infrastructure.Files;

namespace ImageToolkit.Infrastructure.Tests;

public sealed class FailedItemArchiverTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "ImageToolkitTests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Cleanup_access_denied_does_not_replace_the_original_copy_failure()
    {
        var root = Path.Combine(_directory, "source");
        Directory.CreateDirectory(root);
        var source = Path.Combine(root, "locked.png");
        await File.WriteAllBytesAsync(source, new byte[1024 * 1024]);
        using var sourceLock = new FileStream(
            source, FileMode.Open, FileAccess.Read, FileShare.Read);
        sourceLock.Lock(128 * 1024, 128 * 1024);
        var failedDirectory = Directory.CreateDirectory(Path.Combine(_directory, "source-未处理"));
        var originalSecurity = failedDirectory.GetAccessControl();
        var deniedSecurity = failedDirectory.GetAccessControl();
        var user = WindowsIdentity.GetCurrent().User!;
        deniedSecurity.AddAccessRule(new FileSystemAccessRule(
            user, FileSystemRights.DeleteSubdirectoriesAndFiles, AccessControlType.Deny));
        deniedSecurity.AddAccessRule(new FileSystemAccessRule(
            user, FileSystemRights.Delete, InheritanceFlags.ObjectInherit,
            PropagationFlags.InheritOnly, AccessControlType.Deny));
        using var archiver = new FailedItemArchiver();
        try
        {
            failedDirectory.SetAccessControl(deniedSecurity);

            var exception = await Assert.ThrowsAsync<IOException>(() => archiver.ArchiveAsync(
                ImageImportEntry.FromFolder(root, source),
                ImageProcessingResult.Failed(source, "read.failed", "failed"),
                CancellationToken.None));

            Assert.Equal(unchecked((int)0x80070021), exception.HResult); // Source byte-range lock.
            Assert.Single(Directory.EnumerateFiles(failedDirectory.FullName, "*.tmp-*"));
            Assert.False(File.Exists(Path.Combine(failedDirectory.FullName, "locked.png")));
            Assert.False(File.Exists(Path.Combine(failedDirectory.FullName, "失败原因.csv")));
        }
        finally
        {
            failedDirectory.SetAccessControl(originalSecurity);
            foreach (var temporaryPath in Directory.EnumerateFiles(failedDirectory.FullName, "*.tmp-*"))
            {
                var temporaryFile = new FileInfo(temporaryPath);
                var security = temporaryFile.GetAccessControl();
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                security.AddAccessRule(new FileSystemAccessRule(
                    user, FileSystemRights.FullControl, AccessControlType.Allow));
                temporaryFile.SetAccessControl(security);
            }

            sourceLock.Unlock(128 * 1024, 128 * 1024);
        }
    }

    [Fact]
    public async Task Publish_failure_is_propagated_and_temporary_copy_is_removed()
    {
        var root = Path.Combine(_directory, "source");
        Directory.CreateDirectory(root);
        var source = Path.Combine(root, "photo.png");
        await File.WriteAllBytesAsync(source, [1, 2, 3]);
        var failedRoot = Path.Combine(_directory, "source-未处理");
        Directory.CreateDirectory(Path.Combine(failedRoot, "photo.png"));
        using var archiver = new FailedItemArchiver();

        await Assert.ThrowsAnyAsync<IOException>(() => archiver.ArchiveAsync(
            ImageImportEntry.FromFolder(root, source),
            ImageProcessingResult.Failed(source, "read.failed", "failed"),
            CancellationToken.None));

        Assert.Empty(Directory.EnumerateFiles(failedRoot));
        Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(source));
    }

    [Fact]
    public async Task Interrupted_copy_does_not_publish_a_partial_archive_or_reports()
    {
        var root = Path.Combine(_directory, "source");
        Directory.CreateDirectory(root);
        var source = Path.Combine(root, "locked.png");
        await File.WriteAllBytesAsync(source, new byte[1024 * 1024]);
        using var sourceLock = new FileStream(
            source, FileMode.Open, FileAccess.Read, FileShare.Read);
        sourceLock.Lock(128 * 1024, 128 * 1024);
        using var archiver = new FailedItemArchiver();
        var failedRoot = Path.Combine(_directory, "source-未处理");
        Directory.CreateDirectory(failedRoot);
        using var watcher = new FileSystemWatcher(failedRoot) { EnableRaisingEvents = true };
        var created = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.Created += (_, args) => created.TrySetResult(args.Name!);
        try
        {
            await Assert.ThrowsAsync<IOException>(() => archiver.ArchiveAsync(
                ImageImportEntry.FromFolder(root, source),
                ImageProcessingResult.Failed(source, "read.failed", "failed"),
                CancellationToken.None));

            Assert.StartsWith(
                "locked.png.tmp-",
                await created.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Empty(Directory.EnumerateFiles(failedRoot, "*", SearchOption.AllDirectories));
        }
        finally
        {
            sourceLock.Unlock(128 * 1024, 128 * 1024);
        }
    }

    [Fact]
    public async Task Concurrent_archives_preserve_every_copy_without_overwriting()
    {
        var root = Path.Combine(_directory, "source");
        Directory.CreateDirectory(root);
        var source = Path.Combine(root, "same.png");
        var content = Enumerable.Range(0, 65536).Select(index => (byte)index).ToArray();
        await File.WriteAllBytesAsync(source, content);
        using var archiver = new FailedItemArchiver();
        var entry = ImageImportEntry.FromFolder(root, source);
        var result = ImageProcessingResult.Failed(source, "failed", "failed");

        await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(
            () => archiver.ArchiveAsync(entry, result, CancellationToken.None))));

        var failedRoot = Path.Combine(_directory, "source-未处理");
        var copies = Directory.GetFiles(failedRoot, "*.png");
        Assert.Equal(16, copies.Length);
        foreach (var copy in copies)
        {
            Assert.Equal(content, await File.ReadAllBytesAsync(copy));
        }

        Assert.Empty(Directory.EnumerateFiles(failedRoot, "*.tmp-*"));
        Assert.Equal(17, (await File.ReadAllLinesAsync(
            Path.Combine(failedRoot, "失败原因.csv"))).Length);
    }

    [Fact]
    public async Task Copies_folder_failure_and_writes_clear_reason_reports()
    {
        var root = Path.Combine(_directory, "图集");
        var child = Path.Combine(root, "子目录");
        Directory.CreateDirectory(child);
        var source = Path.Combine(child, "photo.png");
        await File.WriteAllBytesAsync(source, [1, 2, 3]);
        var entry = ImageImportEntry.FromFolder(root, source);
        var diagnostic = new ProcessingDiagnostic(
            "compression",
            "目标为 1.00 MB，最低可达 1.34 MB，本次未生成输出文件。",
            "target-unmet",
            1024 * 1024,
            1405092,
            ["启用 PNG 颜色量化。"]);
        var result = ImageProcessingResult.Unmet(
            source,
            1405092,
            new PixelSize(1000, 800),
            diagnostic.UserMessage,
            diagnostic);

        await new FailedItemArchiver().ArchiveAsync(
            entry,
            result,
            CancellationToken.None);

        var failedRoot = Path.Combine(_directory, "图集-未处理");
        var copied = Path.Combine(failedRoot, "子目录", "photo.png");
        Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(copied));
        Assert.Contains("最低可达 1.34 MB", await File.ReadAllTextAsync(
            Path.Combine(failedRoot, "失败原因.txt")));
        Assert.Contains("compression", await File.ReadAllTextAsync(
            Path.Combine(failedRoot, "失败原因.csv")));
        Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(source));
    }

    [Fact]
    public async Task Single_file_failure_is_not_copied()
    {
        Directory.CreateDirectory(_directory);
        var source = Path.Combine(_directory, "photo.png");
        await File.WriteAllBytesAsync(source, [1]);
        var entry = ImageImportEntry.FromFile(source);
        var result = ImageProcessingResult.Failed(
            source,
            "read.failed",
            "无法读取图片。");

        await new FailedItemArchiver().ArchiveAsync(
            entry,
            result,
            CancellationToken.None);

        Assert.False(Directory.Exists(Path.Combine(_directory, "photo-未处理")));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, true);
        }
    }
}
