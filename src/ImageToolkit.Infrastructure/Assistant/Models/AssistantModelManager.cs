using System.Security.Cryptography;
using System.Text.Json;
using ImageToolkit.Domain.Assistant;

namespace ImageToolkit.Infrastructure.Assistant.Models;

/// <summary>
/// Stores one active model independently of knowledge quota. Register a singleton and execute all
/// mutations through the external resource coordinator, alongside inference. Never moves the source.
/// </summary>
public sealed class AssistantModelManager : IAssistantModelManager
{
    public const long DefaultMaximumModelBytes = 8L * 1024 * 1024 * 1024;
    private readonly string directory;
    private readonly long maximumModelBytes;
    private readonly Func<string, DriveType> driveTypeProvider;
    private readonly SemaphoreSlim operations = new(1, 1);
    private string ManifestPath => Path.Combine(directory, "active-model.json");

    public AssistantModelManager(string modelDirectory, long maximumModelBytes = DefaultMaximumModelBytes)
        : this(modelDirectory, maximumModelBytes, static root => new DriveInfo(root).DriveType) { }

    public AssistantModelManager(string modelDirectory, long maximumModelBytes, Func<string, DriveType> driveTypeProvider)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelDirectory);
        // Pure string normalization only. Unsafe/offline directories are reported by operations,
        // not by application startup/DI while the assistant is disabled.
        directory = Path.GetFullPath(modelDirectory);
        if (maximumModelBytes < 32) throw new ArgumentOutOfRangeException(nameof(maximumModelBytes));
        this.maximumModelBytes = maximumModelBytes;
        this.driveTypeProvider = driveTypeProvider ?? throw new ArgumentNullException(nameof(driveTypeProvider));
    }

    public async Task<AssistantModelStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        await operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var manifest = await ReadManifestAsync(cancellationToken).ConfigureAwait(false);
            if (manifest is null) return Missing();
            await ValidateInstalledAsync(manifest, cancellationToken).ConfigureAwait(false);
            return new AssistantModelStatus(true, "已安装本地 Qwen3 GGUF（CPU / 禁用 thinking）", manifest.SizeBytes, manifest.Sha256);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            return Missing("本地模型损坏或无法读取，请重新导入可信的 Qwen3 GGUF。");
        }
        finally { operations.Release(); }
    }

    public async Task<string> GetModelPathAsync(CancellationToken cancellationToken)
    {
        await operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var manifest = await ReadManifestAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new FileNotFoundException("尚未安装语言模型，请从本机导入 Qwen3 GGUF 文件。");
            return await ValidateInstalledAsync(manifest, cancellationToken).ConfigureAwait(false);
        }
        finally { operations.Release(); }
    }

    public async Task ImportAsync(string sourcePath, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        if (!string.Equals(Path.GetExtension(sourcePath), ".gguf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("只能导入 .gguf 权重文件，不接受可执行文件或脚本。");
        sourcePath = LocalPath(sourcePath);
        await operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? candidate = null;
        string? staging = null;
        string? manifestStaging = null;
        var committed = false;
        try
        {
            EnsureNoLinks(sourcePath);
            EnsureNoLinks(directory);
            Directory.CreateDirectory(directory);
            await using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            GgufModelValidator.Validate(source, maximumModelBytes, cancellationToken);
            source.Position = 0;
            var id = Guid.NewGuid().ToString("N");
            candidate = Path.Combine(directory, $"model-{id}.gguf");
            staging = candidate + ".tmp";
            manifestStaging = Path.Combine(directory, $"manifest-{id}.tmp");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long copied = 0;
            await using (var destination = new FileStream(staging, FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.None, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[128 * 1024];
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    copied += read;
                    if (copied > maximumModelBytes) throw new InvalidDataException("模型超过容量上限。");
                    hash.AppendData(buffer, 0, read);
                    await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    progress?.Report($"正在复制并校验本地模型：{copied * 100 / source.Length}%");
                }
                if (copied != source.Length) throw new InvalidDataException("模型复制不完整。");
                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
                destination.Flush(flushToDisk: true);
                GgufModelValidator.Validate(destination, maximumModelBytes, cancellationToken);
            }
            var manifest = new ModelManifest(Path.GetFileName(candidate), copied,
                Convert.ToHexString(hash.GetHashAndReset()), "qwen3", 1);
            await using (var manifestFile = new FileStream(manifestStaging, FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
            {
                await JsonSerializer.SerializeAsync(manifestFile, manifest, cancellationToken: cancellationToken).ConfigureAwait(false);
                await manifestFile.FlushAsync(cancellationToken).ConfigureAwait(false);
                manifestFile.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(staging, candidate);
            // Commit point: non-cancellable same-directory rename. Readers see old or new manifest,
            // never new hash + old weights. Cancellation after this point means a successful import.
            if (File.Exists(ManifestPath)) File.Replace(manifestStaging, ManifestPath, null);
            else File.Move(manifestStaging, ManifestPath);
            committed = true;
            CleanupOrphans(manifest.FileName);
        }
        finally
        {
            TryDelete(staging);
            TryDelete(manifestStaging);
            if (!committed) TryDelete(candidate);
            operations.Release();
        }
    }

    public async Task RemoveAsync(CancellationToken cancellationToken)
    {
        await operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureNoLinks(directory);
            if (!Directory.Exists(directory)) return;
            // Removing the pointer first makes deletion atomic from the caller's perspective.
            File.Delete(ManifestPath);
            CleanupOrphans(null);
        }
        finally { operations.Release(); }
    }

    private async Task<ModelManifest?> ReadManifestAsync(CancellationToken token)
    {
        EnsureNoLinks(directory);
        if (!File.Exists(ManifestPath)) return null;
        EnsureNoLinks(ManifestPath);
        if (new FileInfo(ManifestPath).Length > 4096) throw new InvalidDataException("模型清单无效。");
        await using var stream = File.OpenRead(ManifestPath);
        var manifest = await JsonSerializer.DeserializeAsync<ModelManifest>(stream, cancellationToken: token).ConfigureAwait(false);
        if (manifest is null || manifest.FormatVersion != 1 || manifest.Architecture != "qwen3" ||
            manifest.FileName is null || manifest.FileName.Length != 43 ||
            !manifest.FileName.StartsWith("model-", StringComparison.Ordinal) ||
            !manifest.FileName.EndsWith(".gguf", StringComparison.Ordinal) ||
            !Guid.TryParseExact(manifest.FileName.AsSpan(6, 32), "N", out _) ||
            manifest.SizeBytes < 32 || manifest.SizeBytes > maximumModelBytes ||
            manifest.Sha256 is null || manifest.Sha256.Length != 64 || !manifest.Sha256.All(Uri.IsHexDigit))
            throw new InvalidDataException("模型清单无效。");
        return manifest;
    }

    private async Task<string> ValidateInstalledAsync(ModelManifest manifest, CancellationToken token)
    {
        var path = Path.Combine(directory, manifest.FileName);
        EnsureNoLinks(path);
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (file.Length != manifest.SizeBytes) throw new InvalidDataException("模型大小校验失败，请重新导入。");
        GgufModelValidator.Validate(file, maximumModelBytes, token);
        file.Position = 0;
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false));
        if (!hash.Equals(manifest.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("模型完整性校验失败，请重新导入。");
        return path;
    }

    private void CleanupOrphans(string? activeName)
    {
        // Own generated names only; never recursively remove caller-owned directory contents.
        foreach (var path in Directory.EnumerateFiles(directory, "model-*.gguf"))
        {
            var name = Path.GetFileName(path);
            if (name != activeName && name.Length == 43 && Guid.TryParseExact(name.AsSpan(6, 32), "N", out _))
                TryDelete(path);
        }
    }

    private static void TryDelete(string? path)
    {
        if (path is null) return;
        try { File.Delete(path); }
        catch (IOException) { /* Inactive orphan only; never roll back a committed manifest. */ }
        catch (UnauthorizedAccessException) { }
    }

    private static AssistantModelStatus Missing(string? description = null) =>
        new(false, description ?? "尚未安装语言模型。请离线导入可信的 Qwen3 GGUF；无模型时仅提供本地使用说明。", 0, null);

    private string LocalPath(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
            throw new InvalidDataException("只支持本机普通文件路径，不支持网络或设备路径。");
        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\", StringComparison.Ordinal) ||
            full.AsSpan(Path.GetPathRoot(full)!.Length).Contains(':'))
            throw new InvalidDataException("不支持网络、设备路径或备用数据流。");
        LocalModelDriveGuard.EnsureLocalDrive(full, driveTypeProvider);
        return full;
    }

    private void EnsureNoLinks(string path)
    {
        // Recheck per operation: a drive can be remapped after the manager was constructed.
        path = LocalPath(path);
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            if ((File.Exists(current) || Directory.Exists(current)) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("模型路径不允许符号链接或重解析点。");
        }
    }

    private sealed record ModelManifest(string FileName, long SizeBytes, string Sha256, string Architecture, int FormatVersion);
}
