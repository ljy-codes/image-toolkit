using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using ImageToolkit.Domain.Enums;
using ImageToolkit.Domain.Interfaces;
using ImageToolkit.Domain.Models;
using ImageToolkit.Domain.Options;

namespace ImageToolkit.Infrastructure.Files;

public sealed class OutputPathResolver : IOutputPathResolver
{
    public IDisposable? CaptureReservation(string outputPath) =>
        OutputReservation.Capture(outputPath);

    public void ReleaseReservation(string outputPath) =>
        OutputReservation.Release(outputPath);

    public string Resolve(
        string sourcePath,
        OutputOptions options,
        string outputExtension) =>
        Resolve(ImageImportEntry.FromFile(sourcePath), options, outputExtension);

    public string Resolve(
        ImageImportEntry entry,
        OutputOptions options,
        string outputExtension)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(options);

        if (options.Mode == OutputMode.OverwriteOriginal)
        {
            return entry.SourcePath;
        }

        var outputDirectory = ResolveOutputDirectory(entry, options);

        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            throw new ArgumentException("输出目录不能为空。", nameof(options));
        }

        Directory.CreateDirectory(outputDirectory);
        OutputReservation.CleanupStale(outputDirectory);
        var extension = NormalizeExtension(outputExtension);
        var baseName = Path.GetFileNameWithoutExtension(entry.SourcePath);
        if (entry.SourceKind == ImportSourceKind.File ||
            options.Mode == OutputMode.SpecificDirectory)
        {
            baseName += options.FileNameSuffix;
        }

        for (var index = 1; ; index++)
        {
            var suffix = index == 1 ? string.Empty : $"-{index}";
            var candidate = Path.Combine(outputDirectory, baseName + suffix + extension);

            if (OutputReservation.TryReserve(candidate))
            {
                return candidate;
            }
        }
    }

    private static string? ResolveOutputDirectory(
        ImageImportEntry entry,
        OutputOptions options)
    {
        if (options.Mode == OutputMode.SpecificDirectory)
        {
            if (string.IsNullOrWhiteSpace(options.DirectoryPath))
            {
                return options.DirectoryPath;
            }

            var relativeDirectory = entry.SourceKind == ImportSourceKind.Folder
                ? Path.GetDirectoryName(entry.RelativePath)
                : null;
            return string.IsNullOrWhiteSpace(relativeDirectory)
                ? options.DirectoryPath
                : Path.Combine(options.DirectoryPath, relativeDirectory);
        }

        if (entry.SourceKind == ImportSourceKind.File)
        {
            return Path.GetDirectoryName(entry.SourcePath);
        }

        var parent = Path.GetDirectoryName(entry.SourceRoot)
            ?? throw new ArgumentException("导入文件夹缺少父目录。", nameof(entry));
        var processedRoot = Path.Combine(
            parent,
            Path.GetFileName(entry.SourceRoot) + "-已处理");
        var relativeDirectoryPath = Path.GetDirectoryName(entry.RelativePath);
        return string.IsNullOrWhiteSpace(relativeDirectoryPath)
            ? processedRoot
            : Path.Combine(processedRoot, relativeDirectoryPath);
    }

    private static string NormalizeExtension(string extension)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(extension);

        var normalized = extension.StartsWith('.') ? extension : "." + extension;
        return normalized.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            ? ".jpg"
            : normalized.ToLowerInvariant();
    }
}

// A sidecar owns the name; an empty user file is never a reservation.
internal sealed class OutputReservation : IDisposable
{
    private const string Suffix = ".imagetoolkit-reservation";
    private const string Signature = "ImageToolkit.OutputReservation.v1";
    private static readonly ConcurrentDictionary<string, OutputReservation> Owned =
        new(StringComparer.OrdinalIgnoreCase);
    private const int MaximumCleanupDirectories = 128;
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromMinutes(1);
    private static readonly object CleanupLock = new();
    private static readonly Dictionary<string, long> LastCleanup =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly Queue<string> CleanupDirectories = new();
    private static readonly long ProcessStartTicks =
        Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks;
    private readonly FileStream _handle;
    private readonly string _targetPath;
    private int _writing;

    private OutputReservation(string targetPath, FileStream handle, string token)
    {
        _targetPath = targetPath;
        _handle = handle;
        Token = token;
    }

    public string Token { get; }

    public static bool TryReserve(string targetPath) =>
        TryReserve(targetPath, reclaimStale: true);

    private static bool TryReserve(string targetPath, bool reclaimStale)
    {
        targetPath = Path.GetFullPath(targetPath);
        if (File.Exists(targetPath) || Directory.Exists(targetPath))
        {
            return false;
        }

        var marker = targetPath + Suffix;
        var token = Guid.NewGuid().ToString("N");
        var created = false;
        FileStream? handle = null;
        try
        {
            using (var writer = new FileStream(
                       marker, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                writer.Write(Encoding.UTF8.GetBytes(
                    $"{Signature}\n{Environment.ProcessId}\n{ProcessStartTicks}\n{token}"));
                writer.Flush(true);
            }

            // Deny deletion while live; readers may inspect the small ownership header.
            handle = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read);
            var reservation = new OutputReservation(targetPath, handle, token);
            if (!Owned.TryAdd(targetPath, reservation))
            {
                throw new IOException("当前进程已持有该输出路径预约。");
            }

            handle = null;
            if (File.Exists(targetPath) || Directory.Exists(targetPath))
            {
                Release(targetPath);
                return false;
            }

            return true;
        }
        catch (IOException) when (!created && (File.Exists(marker) || Directory.Exists(marker)))
        {
            // A throttled directory sweep must not leave a just-abandoned name blocked.
            // Revalidate this marker on disk, then retry CreateNew at most once.
            return reclaimStale && TryCleanupStaleMarker(marker) &&
                   TryReserve(targetPath, reclaimStale: false);
        }
        catch
        {
            handle?.Dispose();
            if (created)
            {
                File.Delete(marker);
            }

            throw;
        }
    }

    public static OutputReservation Claim(string targetPath)
    {
        targetPath = Path.GetFullPath(targetPath);
        if (File.Exists(targetPath) || Directory.Exists(targetPath))
        {
            throw new IOException("输出路径已被其他文件占用。");
        }

        if (!Owned.TryGetValue(targetPath, out var reservation))
        {
            if (!TryReserve(targetPath) || !Owned.TryGetValue(targetPath, out reservation))
            {
                throw new IOException("输出路径已由其他任务预约。");
            }
        }

        if (Interlocked.CompareExchange(ref reservation._writing, 1, 0) != 0)
        {
            throw new IOException("该输出预约已在写入。");
        }

        return reservation;
    }

    public static void Release(string targetPath)
    {
        targetPath = Path.GetFullPath(targetPath);
        Capture(targetPath)?.Dispose();
    }

    public static OutputReservation? Capture(string targetPath) =>
        Owned.TryGetValue(Path.GetFullPath(targetPath), out var reservation) ? reservation : null;

    public void Dispose()
    {
        if (!Owned.TryRemove(new KeyValuePair<string, OutputReservation>(_targetPath, this)))
        {
            return;
        }

        _handle.Dispose();
        try
        {
            File.Delete(_targetPath + Suffix);
        }
        catch (IOException exception)
        {
            Trace.WriteLine($"output.reservation.release.failed: {exception}");
        }
        catch (UnauthorizedAccessException exception)
        {
            Trace.WriteLine($"output.reservation.release.failed: {exception}");
        }
    }

    public static string TemporaryPath(string targetPath, string token) =>
        targetPath + $".imagetoolkit-{token}.tmp";

    public static void CleanupStale(string directory)
    {
        directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        lock (CleanupLock)
        {
            var now = Stopwatch.GetTimestamp();
            var knownDirectory = LastCleanup.TryGetValue(directory, out var last);
            if (knownDirectory && Stopwatch.GetElapsedTime(last, now) < CleanupInterval)
            {
                return;
            }

            if (!knownDirectory)
            {
                if (LastCleanup.Count >= MaximumCleanupDirectories)
                {
                    LastCleanup.Remove(CleanupDirectories.Dequeue());
                }

                CleanupDirectories.Enqueue(directory);
            }

            // This cache only schedules cleanup. File existence and reservation ownership
            // are always checked on disk, including after a cached directory is evicted.
            LastCleanup[directory] = now;
        }

        foreach (var marker in Directory.EnumerateFiles(directory, "*" + Suffix))
        {
            TryCleanupStaleMarker(marker);
        }
    }

    private static bool TryCleanupStaleMarker(string marker)
    {
        try
        {
            // Share delete only after holding a read handle: a replacement cannot be
            // created between ownership validation and deletion on Windows.
            using var handle = new FileStream(
                marker, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (handle.Length > 256)
            {
                return false;
            }

            using var reader = new StreamReader(handle, Encoding.UTF8, leaveOpen: true);
            var fields = reader.ReadToEnd().Split('\n');
            if (fields.Length != 4 || fields[0] != Signature ||
                !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) ||
                pid <= 0 ||
                !long.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var start) ||
                !Guid.TryParseExact(fields[3], "N", out _) ||
                IsProcessAlive(pid, start))
            {
                return false;
            }

            var targetPath = marker[..^Suffix.Length];
            File.Delete(TemporaryPath(targetPath, fields[3]));
            File.Delete(marker);
            return true;
        }
        catch (IOException)
        {
            // A live owner, another cleanup, or a file still in use owns this marker.
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            // Uncertain ownership/permissions are never a reason to remove a file.
            return false;
        }
    }

    private static bool IsProcessAlive(int pid, long startTicks)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited &&
                   process.StartTime.ToUniversalTime().Ticks == startTicks;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return true;
        }
    }
}
