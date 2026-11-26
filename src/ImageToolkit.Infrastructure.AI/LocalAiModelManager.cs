using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using ImageToolkit.Domain.Interfaces;
using ImageToolkit.Domain.Models;

namespace ImageToolkit.Infrastructure.AI;

public sealed class LocalAiModelManager : IAiModelManager
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> UsageGates =
        new(StringComparer.OrdinalIgnoreCase);
    private const int MaxSidecarBytes = 1024;
    private readonly HttpClient _httpClient;
    private readonly string _modelDirectory;
    private readonly IReadOnlyDictionary<string, AiModelManifest> _manifests;
    private readonly SemaphoreSlim _usageGate;
    internal event Action? ModelsChanging;

    internal async Task<IDisposable> AcquireUsageAsync(CancellationToken cancellationToken)
    {
        await _usageGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new UsageLease(_usageGate);
    }

    private sealed class UsageLease(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? _gate = gate;
        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }

    public LocalAiModelManager(
        HttpClient httpClient,
        string modelDirectory,
        IEnumerable<AiModelManifest>? manifests = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        ArgumentException.ThrowIfNullOrWhiteSpace(modelDirectory);
        _modelDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(modelDirectory));
        _usageGate = UsageGates.GetOrAdd(_modelDirectory, _ => new SemaphoreSlim(1, 1));
        _manifests = (manifests ?? AiModelManifest.Defaults).ToDictionary(
            manifest => manifest.ModelId,
            StringComparer.OrdinalIgnoreCase);
    }

    public async Task<AiModelStatus> GetStatusAsync(
        string modelId,
        CancellationToken cancellationToken)
    {
        using var lease = await AcquireUsageAsync(cancellationToken).ConfigureAwait(false);
        return GetStatusUnderLease(modelId);
    }

    private AiModelStatus GetStatusUnderLease(string modelId)
    {
        var manifest = GetManifest(modelId);
        var path = GetModelPath(manifest);
        var installed = File.Exists(path) &&
                        new FileInfo(path).Length == manifest.SizeBytes &&
                        string.Equals(
                            ReadSmallSidecar(GetHashPath(path))?.Trim(),
                            manifest.Sha256,
                            StringComparison.OrdinalIgnoreCase);
        return new AiModelStatus(
            manifest.ModelId,
            manifest.DisplayName,
            manifest.SizeBytes,
            installed,
            manifest.License);
    }

    public async Task InstallModelAsync(
        string modelId,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        using var lease = await AcquireUsageAsync(cancellationToken).ConfigureAwait(false);
        var manifest = GetManifest(modelId);
        Directory.CreateDirectory(_modelDirectory);
        var downloadDirectory = Path.Combine(_modelDirectory, ".downloads");
        Directory.CreateDirectory(downloadDirectory);
        var temporaryPath = Path.Combine(
            downloadDirectory,
            $"{manifest.FileName}.{Guid.NewGuid():N}.tmp");
        var temporaryHashPath = temporaryPath + ".sha256.tmp";
        var temporaryVersionPath = temporaryPath + ".version.tmp";
        var targetPath = GetModelPath(manifest);

        try
        {
            using var response = await _httpClient.GetAsync(
                manifest.DownloadUri,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? manifest.SizeBytes;
            await using var input = await response.Content.ReadAsStreamAsync(
                cancellationToken).ConfigureAwait(false);
            await using (var output = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             1024 * 1024,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[1024 * 1024];
                long copied = 0;
                while (true)
                {
                    var read = await input.ReadAsync(buffer, cancellationToken)
                        .ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                        .ConfigureAwait(false);
                    copied += read;
                    progress?.Report(total <= 0 ? 0 : copied * 100d / total);
                }

                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                output.Flush(true);
            }

            var actualSize = new FileInfo(temporaryPath).Length;
            if (actualSize != manifest.SizeBytes)
            {
                throw new InvalidDataException(
                    $"模型文件大小校验失败：预期 {manifest.SizeBytes} 字节，实际 {actualSize} 字节。");
            }

            var actualHash = await ComputeSha256Async(
                temporaryPath,
                cancellationToken).ConfigureAwait(false);
            if (!string.Equals(
                    actualHash,
                    manifest.Sha256,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"模型 SHA-256 校验失败：预期 {manifest.Sha256}，实际 {actualHash}。");
            }

            await WriteDurableTextFileAsync(
                temporaryHashPath,
                manifest.Sha256,
                cancellationToken).ConfigureAwait(false);
            await WriteModelVersionAsync(temporaryVersionPath, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            ModelsChanging?.Invoke();
            File.Move(temporaryVersionPath, GetVersionPath(targetPath), true);
            File.Move(temporaryHashPath, GetHashPath(targetPath), true);
            File.Move(temporaryPath, targetPath, true);
            progress?.Report(100);
        }
        finally
        {
            DeleteFileIfExists(temporaryPath);
            DeleteFileIfExists(temporaryHashPath);
            DeleteFileIfExists(temporaryVersionPath);
        }
    }

    public async Task<AiModelStatus> IdentifyLocalModelAsync(
        string sourcePath,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        using var lease = await AcquireUsageAsync(cancellationToken).ConfigureAwait(false);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        var fullSourcePath = Path.GetFullPath(sourcePath);
        if (!File.Exists(fullSourcePath))
        {
            throw new FileNotFoundException("所选模型文件不存在。", fullSourcePath);
        }

        var sourceSize = new FileInfo(fullSourcePath).Length;
        var sizeMatches = _manifests.Values
            .Where(manifest => manifest.SizeBytes == sourceSize)
            .ToArray();
        if (sizeMatches.Length == 0)
        {
            throw CreateUnsupportedLocalModelException();
        }

        var sourceHash = await ComputeSha256Async(
            fullSourcePath,
            progress,
            cancellationToken).ConfigureAwait(false);
        var manifest = sizeMatches.FirstOrDefault(candidate =>
            string.Equals(
                candidate.Sha256,
                sourceHash,
                StringComparison.OrdinalIgnoreCase));
        if (manifest is null)
        {
            throw CreateUnsupportedLocalModelException();
        }

        return GetStatusUnderLease(manifest.ModelId);
    }

    public async Task ImportLocalModelAsync(
        string modelId,
        string sourcePath,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        using var lease = await AcquireUsageAsync(cancellationToken).ConfigureAwait(false);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        var manifest = GetManifest(modelId);
        var fullSourcePath = Path.GetFullPath(sourcePath);
        if (!File.Exists(fullSourcePath))
        {
            throw new FileNotFoundException("所选模型文件不存在。", fullSourcePath);
        }

        Directory.CreateDirectory(_modelDirectory);
        var targetPath = GetModelPath(manifest);
        var importDirectory = Path.Combine(_modelDirectory, ".imports");
        Directory.CreateDirectory(importDirectory);
        if (string.Equals(
                fullSourcePath,
                targetPath,
                StringComparison.OrdinalIgnoreCase))
        {
            var existingModelHashTemporaryPath = Path.Combine(
                importDirectory,
                $"{manifest.FileName}.{Guid.NewGuid():N}.sha256.tmp");
            var existingModelVersionTemporaryPath = existingModelHashTemporaryPath + ".version.tmp";
            await ValidateModelFileAsync(
                fullSourcePath,
                manifest,
                progress,
                cancellationToken).ConfigureAwait(false);
            try
            {
                await WriteDurableTextFileAsync(
                    existingModelHashTemporaryPath,
                    manifest.Sha256,
                    cancellationToken).ConfigureAwait(false);
                await WriteModelVersionAsync(existingModelVersionTemporaryPath, cancellationToken)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                ModelsChanging?.Invoke();
                File.Move(existingModelVersionTemporaryPath, GetVersionPath(targetPath), true);
                File.Move(
                    existingModelHashTemporaryPath,
                    GetHashPath(targetPath),
                    true);
            }
            finally
            {
                DeleteFileIfExists(existingModelHashTemporaryPath);
                DeleteFileIfExists(existingModelVersionTemporaryPath);
            }

            return;
        }

        var temporaryPath = Path.Combine(
            importDirectory,
            $"{manifest.FileName}.{Guid.NewGuid():N}.tmp");
        var temporaryHashPath = temporaryPath + ".sha256.tmp";
        var temporaryVersionPath = temporaryPath + ".version.tmp";

        try
        {
            var actualHash = await CopyAndComputeSha256Async(
                fullSourcePath,
                temporaryPath,
                progress,
                cancellationToken).ConfigureAwait(false);
            var actualSize = new FileInfo(temporaryPath).Length;
            if (actualSize != manifest.SizeBytes ||
                !string.Equals(
                    actualHash,
                    manifest.Sha256,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw CreateUnsupportedLocalModelException();
            }

            await WriteDurableTextFileAsync(
                temporaryHashPath,
                manifest.Sha256,
                cancellationToken).ConfigureAwait(false);
            await WriteModelVersionAsync(temporaryVersionPath, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            ModelsChanging?.Invoke();
            File.Move(temporaryVersionPath, GetVersionPath(targetPath), true);
            File.Move(temporaryHashPath, GetHashPath(targetPath), true);
            File.Move(temporaryPath, targetPath, true);
            progress?.Report(100);
        }
        finally
        {
            DeleteFileIfExists(temporaryPath);
            DeleteFileIfExists(temporaryHashPath);
            DeleteFileIfExists(temporaryVersionPath);
        }
    }

    public async Task RemoveModelAsync(
        string modelId,
        CancellationToken cancellationToken)
    {
        using var lease = await AcquireUsageAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        ModelsChanging?.Invoke();
        var path = GetModelPath(GetManifest(modelId));
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        var hashPath = GetHashPath(path);
        if (File.Exists(hashPath))
        {
            File.Delete(hashPath);
        }
        DeleteFileIfExists(GetVersionPath(path));
    }

    public async Task<string> GetModelPathAsync(
        string modelId,
        CancellationToken cancellationToken)
    {
        using var lease = await AcquireUsageAsync(cancellationToken).ConfigureAwait(false);
        return GetModelPathUnderLease(modelId);
    }

    // The engine already owns the usage lease. Re-entering a public query would deadlock.
    internal string GetModelPathUnderLease(string modelId)
    {
        var status = GetStatusUnderLease(modelId);
        if (!status.IsInstalled)
        {
            throw new FileNotFoundException(
                $"尚未安装“{status.DisplayName}”，请先在 AI 抠图设置中安装模型。");
        }

        return GetModelPath(GetManifest(modelId));
    }

    private AiModelManifest GetManifest(string modelId) =>
        _manifests.TryGetValue(modelId, out var manifest)
            ? manifest
            : throw new ArgumentOutOfRangeException(
                nameof(modelId),
                $"未知 AI 模型：{modelId}");

    private string GetModelPath(AiModelManifest manifest) =>
        Path.Combine(_modelDirectory, manifest.FileName);

    private static string GetHashPath(string modelPath) => modelPath + ".sha256";

    private static string GetVersionPath(string modelPath) => modelPath + ".version";

    // Called only while holding the directory usage lease; legacy installations have no version.
    // External replacements preserving length, mtime and this sidecar remain undetectable.
    internal static string? GetModelVersionUnderLease(string modelPath) =>
        ReadSmallSidecar(GetVersionPath(modelPath));

    private static Task WriteModelVersionAsync(string temporaryPath, CancellationToken cancellationToken) =>
        WriteDurableTextFileAsync(temporaryPath, Guid.NewGuid().ToString("N"), cancellationToken);

    private static string? ReadSmallSidecar(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length > MaxSidecarBytes)
        {
            return null;
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaxSidecarBytes)
        {
            return null;
        }

        // Bound the read even if an external writer grows the file after the metadata check.
        Span<byte> bytes = stackalloc byte[MaxSidecarBytes + 1];
        var length = 0;
        while (length < bytes.Length)
        {
            var read = stream.Read(bytes[length..]);
            if (read == 0) break;
            length += read;
        }

        return length > MaxSidecarBytes
            ? null
            : Encoding.UTF8.GetString(bytes[..length]).TrimStart('\uFEFF');
    }

    private static InvalidDataException CreateUnsupportedLocalModelException() =>
        new("所选文件不是当前版本支持的 BiRefNet HR Matting 模型。");

    private static async Task ValidateModelFileAsync(
        string path,
        AiModelManifest manifest,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var actualSize = new FileInfo(path).Length;
        if (actualSize != manifest.SizeBytes)
        {
            throw CreateUnsupportedLocalModelException();
        }

        var actualHash = await ComputeSha256Async(
            path,
            progress,
            cancellationToken).ConfigureAwait(false);
        if (!string.Equals(
                actualHash,
                manifest.Sha256,
                StringComparison.OrdinalIgnoreCase))
        {
            throw CreateUnsupportedLocalModelException();
        }
    }

    private static async Task<string> ComputeSha256Async(
        string path,
        CancellationToken cancellationToken)
        => await ComputeSha256Async(
            path,
            null,
            cancellationToken).ConfigureAwait(false);

    private static async Task<string> ComputeSha256Async(
        string path,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            1024 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1024 * 1024];
        long processed = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            hash.AppendData(buffer, 0, read);
            processed += read;
            progress?.Report(stream.Length == 0
                ? 100
                : processed * 100d / stream.Length);
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static async Task<string> CopyAndComputeSha256Async(
        string sourcePath,
        string destinationPath,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        await using var input = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            1024 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var output = new FileStream(
            destinationPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            1024 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1024 * 1024];
        long copied = 0;
        while (true)
        {
            var read = await input.ReadAsync(buffer, cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            await output.WriteAsync(
                buffer.AsMemory(0, read),
                cancellationToken).ConfigureAwait(false);
            hash.AppendData(buffer, 0, read);
            copied += read;
            progress?.Report(input.Length == 0
                ? 100
                : copied * 100d / input.Length);
        }

        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        output.Flush(true);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static async Task WriteDurableTextFileAsync(
        string path,
        string content,
        CancellationToken cancellationToken)
    {
        var bytes = Encoding.ASCII.GetBytes(content);
        await using var output = new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            4096,
            FileOptions.Asynchronous | FileOptions.WriteThrough);
        await output.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        output.Flush(true);
    }

    private static void DeleteFileIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}
