using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using ImageToolkit.Domain.Assistant;
using Microsoft.Win32.SafeHandles;

namespace ImageToolkit.Infrastructure.Assistant.Models;

/// <summary>
/// Explicit opt-in download only. Register as a singleton; only import enters the optional coordinator
/// lease (the caller must not wrap the entire download). downloadDirectory is assistant-downloads, beside
/// assistant-models (the import copy is on the same volume). Construction performs no disk/network IO.
/// Cancellation, disposal, timeout and recoverable failures preserve the checkpoint; only explicit
/// Discard, successful import or rejecting untrusted data removes it.
/// </summary>
public sealed partial class AssistantModelDownloader : IResumableAssistantModelDownloader, IDisposable
{
    public const long DiskReserveBytes = 64L * 1024 * 1024;
    private const int BufferSize = 128 * 1024;
    private readonly IAssistantModelManager modelManager;
    private readonly string downloadDirectory;
    private readonly HttpClient client;
    private readonly AssistantModelDownloadManifest manifest;
    private readonly Func<string, long> availableFreeSpace;
    private readonly Func<string, DriveType> driveTypeProvider;
    private readonly TimeSpan inactivityTimeout;
    private readonly SemaphoreSlim operations = new(1, 1);
    private readonly CancellationTokenSource shutdown = new();
    private readonly IAssistantResourceCoordinator? coordinator;
    private readonly object lifecycle = new();
    private ActiveDownload? active;
    private long generation;
    private int stopping;
    private int disposed;

    public AssistantModelDownloader(IAssistantModelManager modelManager, string downloadDirectory,
        IAssistantResourceCoordinator? coordinator = null)
        : this(modelManager, downloadDirectory, CreateHandler(), AssistantModelDownloadManifest.Official,
            coordinator: coordinator) { }

    /// <summary>
    /// Trusted composition/test seam: only size/hash vary, never the initial URL or redirect policy.
    /// Takes ownership of the handler. Custom handlers must not follow redirects themselves.
    /// </summary>
    public AssistantModelDownloader(IAssistantModelManager modelManager, string downloadDirectory,
        HttpMessageHandler httpMessageHandler, AssistantModelDownloadManifest manifest,
        Func<string, long>? availableFreeSpace = null, Func<string, DriveType>? driveTypeProvider = null,
        TimeSpan? inactivityTimeout = null, IAssistantResourceCoordinator? coordinator = null)
    {
        this.modelManager = modelManager ?? throw new ArgumentNullException(nameof(modelManager));
        this.coordinator = coordinator;
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadDirectory);
        this.downloadDirectory = downloadDirectory; // All path validation is deferred until explicit download.
        ArgumentNullException.ThrowIfNull(manifest);
        if (manifest.SizeBytes <= 0 || manifest.SizeBytes > AssistantModelManager.DefaultMaximumModelBytes ||
            manifest.Sha256 is null || manifest.Sha256.Length != 64 || !manifest.Sha256.All(Uri.IsHexDigit))
            throw new ArgumentException("模型下载校验参数无效。", nameof(manifest));
        this.manifest = manifest;
        this.availableFreeSpace = availableFreeSpace ?? (path => new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace);
        this.driveTypeProvider = driveTypeProvider ?? (root => new DriveInfo(root).DriveType);
        this.inactivityTimeout = inactivityTimeout ?? TimeSpan.FromSeconds(60);
        if (this.inactivityTimeout <= TimeSpan.Zero || this.inactivityTimeout > TimeSpan.FromMinutes(10))
            throw new ArgumentOutOfRangeException(nameof(inactivityTimeout));
        ArgumentNullException.ThrowIfNull(httpMessageHandler);
        if (httpMessageHandler is HttpClientHandler http)
        {
            http.AllowAutoRedirect = false;
            http.UseCookies = false;
            http.Credentials = null;
            http.UseDefaultCredentials = false;
            http.AutomaticDecompression = DecompressionMethods.None;
        }
        if (httpMessageHandler is SocketsHttpHandler sockets)
        {
            sockets.AllowAutoRedirect = false;
            sockets.UseCookies = false;
            sockets.Credentials = null;
            sockets.AutomaticDecompression = DecompressionMethods.None;
        }
        client = new HttpClient(httpMessageHandler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public async Task<AssistantDownloadSnapshot?> GetPendingAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        await operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var checkpoint = OpenCheckpoint(create: false, cancellationToken);
            if (checkpoint is null || !checkpoint.Exists) return null;
            return new(await ReadCheckpointAsync(checkpoint, cancellationToken).ConfigureAwait(false), manifest.SizeBytes);
        }
        catch (InvalidDataException) { throw new InvalidDataException("下载断点校验失败，请丢弃后重新下载。"); }
        catch (IOException) { throw new IOException("无法读取本地下载断点，请检查目录权限或重试。"); }
        catch (UnauthorizedAccessException) { throw new UnauthorizedAccessException("无法读取本地下载断点，请检查目录权限。"); }
        finally { operations.Release(); }
    }

    public Task PauseAsync() => StopAsync(discard: false, CancellationToken.None);

    public Task DiscardAsync(CancellationToken cancellationToken) => StopAsync(discard: true, cancellationToken);

    private async Task StopAsync(bool discard, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        token.ThrowIfCancellationRequested();
        ActiveDownload? current;
        lock (lifecycle)
        {
            generation++;
            stopping++;
            current = active;
            if (current is not null) current.StopMode = Math.Max(current.StopMode, discard ? 2 : 1);
        }
        try
        {
            if (current is not null)
            {
                try { current.Stop.Cancel(); }
                catch (ObjectDisposedException) { /* Already finished before cancellation was dispatched. */ }
                catch (AggregateException) { /* Cancellation callback failures must not skip the exit barrier. */ }
                await current.Finished.Task.WaitAsync(token).ConfigureAwait(false);
            }
            if (!discard)
            {
                if (current?.CleanupFailed == true) throw new AssistantModelDownloadCleanupException();
                return;
            }
            await operations.WaitAsync(token).ConfigureAwait(false);
            try
            {
                using var checkpoint = OpenCheckpoint(create: false, token);
                token.ThrowIfCancellationRequested();
                checkpoint?.Cleanup(discard: true); // Ignore corrupt metadata, delete only exact owned names.
            }
            catch (AssistantModelDownloadCleanupException) { throw; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                throw new AssistantModelDownloadCleanupException();
            }
            finally { operations.Release(); }
        }
        finally { lock (lifecycle) stopping--; }
    }

    private sealed class ActiveDownload
    {
        public readonly CancellationTokenSource Stop = new();
        public readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile int StopMode; // 1 = pause, 2 = discard. Discard wins a concurrent pause.
        public bool CleanupFailed;
    }

    public async Task DownloadAsync(IProgress<string>? progress, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        long requestedGeneration;
        lock (lifecycle)
        {
            if (stopping != 0) throw new OperationCanceledException("下载正在暂停或取消。");
            requestedGeneration = generation;
        }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, shutdown.Token);
        await operations.WaitAsync(lifetime.Token).ConfigureAwait(false);
        ActiveDownload? current = null;
        try
        {
            lock (lifecycle)
            {
                if (stopping != 0 || generation != requestedGeneration)
                    throw new OperationCanceledException("下载已暂停或取消。");
                current = new ActiveDownload();
                active = current;
            }
            // Deadline includes disk copy/import, but not time waiting for another download.
            lifetime.CancelAfter(TimeSpan.FromHours(2));
            using var run = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, current.Stop.Token);
            await DownloadCoreAsync(progress, current, run.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (cancellationToken.IsCancellationRequested)
                throw new OperationCanceledException("模型下载已取消。", cancellationToken);
            if (shutdown.IsCancellationRequested)
                throw new OperationCanceledException("模型下载已停止。", shutdown.Token);
            if (current is null || current.StopMode != 0)
                throw new OperationCanceledException("模型下载已暂停或取消。");
            throw new TimeoutException("模型下载超时，请检查网络后重试。");
        }
        // Never propagate response bodies, signed URLs, handler messages or inner exceptions to UI/logs.
        catch (HttpRequestException)
        {
            throw new HttpRequestException("无法从官方来源下载模型，请检查网络后重试。");
        }
        catch (InvalidDataException)
        {
            throw new InvalidDataException("模型下载校验失败或路径不安全，请使用本机普通目录并重试。");
        }
        catch (UnauthorizedAccessException)
        {
            throw new UnauthorizedAccessException("无法写入模型目录，请检查本机目录权限。");
        }
        catch (AssistantModelDownloadCleanupException)
        {
            if (current is not null) current.CleanupFailed = true;
            throw;
        }
        catch (AssistantModelResumeNotSupportedException) { throw; }
        catch (IOException)
        {
            throw new IOException("模型下载或导入失败，请检查磁盘可用空间和本机目录后重试。");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new InvalidOperationException("模型下载未完成，请稍后重试。");
        }
        finally
        {
            lock (lifecycle) active = null;
            operations.Release();
            current?.Finished.TrySetResult();
            current?.Stop.Dispose();
        }
    }

    private async Task DownloadCoreAsync(IProgress<string>? progress, ActiveDownload current, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var directory = NormalizeLocalPath(downloadDirectory);
        var parent = Path.GetDirectoryName(directory) ?? throw new InvalidDataException();
        var models = NormalizeLocalPath(Path.Combine(parent, "assistant-models"));
        using var directories = new DirectoryPins();
        directories.PinPath(directory, create: false, token);
        directories.PinPath(models, create: false, token);
        var existing = OpenCheckpoint(create: false, token);
        if (existing is null || !existing.Exists)
        {
            existing?.Dispose();
            EnsureSpace(directory, checked(manifest.SizeBytes * 2 + DiskReserveBytes));
            existing = OpenCheckpoint(create: true, token)!;
        }
        using var checkpoint = existing;
        var offset = await ReadCheckpointAsync(checkpoint, token).ConfigureAwait(false);
        var preserve = true;
        try
        {
            EnsureSpace(directory, checked(2 * manifest.SizeBytes - offset + DiskReserveBytes));
            token.ThrowIfCancellationRequested();
            if (offset < manifest.SizeBytes)
            {
                Report(progress, offset == 0 ? "正在连接官方模型下载源…" : "正在连接官方模型下载源，继续下载…");
                using var response = await GetResponseAsync(offset, token).ConfigureAwait(false);
                ValidateHeaders(response, offset);
                using var writeHandle = OpenMutableFile(checkpoint.File, checkpoint.OwnsData ? 3u : 1u);
                checkpoint.OwnsData = true;
                await using var output = new FileStream(writeHandle, FileAccess.ReadWrite, BufferSize, isAsync: true);
                if (output.Length != offset) throw new InvalidDataException();
                output.Position = offset;
                try { await CopyVerifiedAsync(response, output, offset, progress, token).ConfigureAwait(false); }
                finally
                {
                    // Make the authoritative length/prefix durable before PauseAsync can return.
                    await output.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                    output.Flush(flushToDisk: true);
                }
            }
            // Reopen with no-follow and no write/delete sharing. Rehash under this read lock so
            // replacement between closing the writable handle and importing cannot change the model.
            using var readHandle = OpenOrdinaryFile(checkpoint.File);
            await using var verified = new FileStream(readHandle, FileAccess.Read, BufferSize, isAsync: true);
            if (verified.Length != manifest.SizeBytes ||
                !Convert.ToHexString(await SHA256.HashDataAsync(verified, token).ConfigureAwait(false))
                    .Equals(manifest.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
            directories.PinPath(models, create: false, token);
            EnsureSpace(directory, checked(manifest.SizeBytes + DiskReserveBytes));
            token.ThrowIfCancellationRequested();
            Report(progress, "下载校验完成，正在导入本地模型…");
            while (true)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (coordinator is null)
                        await modelManager.ImportAsync(checkpoint.File, new ImportProgress(progress), token).ConfigureAwait(false);
                    else
                        await coordinator.RunAssistantAsync(async leaseToken =>
                        {
                            EnsureSpace(directory, checked(manifest.SizeBytes + DiskReserveBytes));
                            await modelManager.ImportAsync(checkpoint.File, new ImportProgress(progress), leaseToken).ConfigureAwait(false);
                            return true;
                        }, token).ConfigureAwait(false);
                    break;
                }
                catch (OperationCanceledException) when (coordinator is not null && !token.IsCancellationRequested)
                {
                    // Image priority canceled only the import lease. Keep the complete verified file;
                    // the next coordinator entry waits for all image leases, without another HTTP GET.
                    Report(progress, "图片任务优先，等待完成后继续导入模型…");
                    await Task.Delay(100, token).ConfigureAwait(false);
                }
            }
            // ImportAsync owns its atomic commit point. Do not check cancellation after successful import.
            preserve = false;
        }
        catch (InvalidDataException)
        {
            // Untrusted bytes/headers must never become an automatically importable checkpoint.
            preserve = false;
            throw;
        }
        finally
        {
            if (!preserve || current.StopMode == 2) checkpoint.Cleanup();
        }
        Report(progress, "模型下载并导入完成。");
    }

    private async Task<HttpResponseMessage> GetResponseAsync(long offset, CancellationToken token)
    {
        var uri = AssistantModelDownloadManifest.DownloadUri;
        for (var redirects = 0; redirects <= 5; redirects++)
        {
            ValidateUri(uri);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
            if (offset > 0) request.Headers.Range = new RangeHeaderValue(offset, manifest.SizeBytes - 1);
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
            idle.CancelAfter(inactivityTimeout);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idle.Token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
                HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                using (response)
                {
                    if (redirects == 5 || response.Headers.Location is not { } location)
                        throw new InvalidDataException();
                    uri = new Uri(uri, location);
                    ValidateUri(uri);
                }
                continue;
            }
            if (response.StatusCode != HttpStatusCode.OK &&
                !(offset > 0 && response.StatusCode == HttpStatusCode.PartialContent))
            {
                response.Dispose();
                throw new HttpRequestException();
            }
            return response;
        }
        throw new InvalidDataException();
    }

    private static void ValidateUri(Uri uri)
    {
        // Exact hosts only, not *.hf.co. us.aws.cdn.hf.co is the pinned endpoint's verified CDN.
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || uri.Port != 443 ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
            uri.IdnHost is not ("huggingface.co" or "cas-bridge.xethub.hf.co" or "us.aws.cdn.hf.co"))
            throw new InvalidDataException();
    }

    private void ValidateHeaders(HttpResponseMessage response, long offset)
    {
        var headers = response.Content.Headers;
        var append = response.StatusCode == HttpStatusCode.PartialContent;
        if (offset > 0 && !append) throw new AssistantModelResumeNotSupportedException();
        var expected = append ? manifest.SizeBytes - offset : manifest.SizeBytes;
        if ((headers.ContentLength is { } length && length != expected) ||
            (!append && headers.ContentRange is not null) ||
            headers.ContentEncoding.Any(encoding => !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException();
        if (append && (headers.ContentRange is not { } range || range.Unit != "bytes" ||
            range.From != offset || range.To != manifest.SizeBytes - 1 || range.Length != manifest.SizeBytes))
            throw new InvalidDataException();
        var type = headers.ContentType?.MediaType?.ToLowerInvariant();
        if (type is not (null or "application/octet-stream" or "binary/octet-stream" or "application/gguf" or "application/x-gguf"))
            throw new InvalidDataException();
    }

    private async Task CopyVerifiedAsync(HttpResponseMessage response, FileStream output, long offset,
        IProgress<string>? progress, CancellationToken token)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        idle.CancelAfter(inactivityTimeout);
        await using var input = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
        idle.CancelAfter(Timeout.InfiniteTimeSpan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[BufferSize];
        output.Position = 0;
        long copied = 0;
        while (copied < offset)
        {
            var count = await output.ReadAsync(buffer.AsMemory(0, (int)Math.Min(BufferSize, offset - copied)), token).ConfigureAwait(false);
            if (count == 0) throw new InvalidDataException();
            hash.AppendData(buffer, 0, count);
            copied += count;
        }
        var percentage = -1;
        while (true)
        {
            idle.CancelAfter(inactivityTimeout);
            var read = await input.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
            idle.CancelAfter(Timeout.InfiniteTimeSpan);
            if (read == 0) break;
            if (read > manifest.SizeBytes - copied) throw new InvalidDataException();
            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            copied += read;
            var next = (int)(copied * 100 / manifest.SizeBytes);
            if (next != percentage)
            {
                percentage = next;
                Report(progress, $"正在下载官方模型：{percentage}%");
            }
        }
        token.ThrowIfCancellationRequested();
        if (copied != manifest.SizeBytes || !Convert.ToHexString(hash.GetHashAndReset())
            .Equals(manifest.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
    }

    private string NormalizeLocalPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            path.StartsWith("//", StringComparison.Ordinal))
            throw new InvalidDataException();
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (full.AsSpan(Path.GetPathRoot(full)!.Length).Contains(':'))
            throw new InvalidDataException();
        LocalModelDriveGuard.EnsureLocalDrive(full, driveTypeProvider);
        return full;
    }

    private void EnsureSpace(string directory, long required)
    {
        if (availableFreeSpace(directory) < required) throw new IOException();
    }

    private static HttpClientHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
        UseCookies = false,
        UseDefaultCredentials = false,
        MaxResponseHeadersLength = 32
    };

    private static void Report(IProgress<string>? progress, string message)
    {
        // A faulty UI observer must not turn an already committed import into an apparent failure.
        try { progress?.Report(message); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
    }

    private sealed class ImportProgress(IProgress<string>? progress) : IProgress<string>
    {
        private readonly Stopwatch timer = Stopwatch.StartNew();
        private long lastReport = -250;
        private int highestPercentage = -1;
        public void Report(string value)
        {
            // Parse only the trailing integer percentage; never pass arbitrary importer text to UI.
            var end = value.LastIndexOf('%');
            if (end <= 0) return;
            var start = end;
            while (start > 0 && char.IsAsciiDigit(value[start - 1])) start--;
            if (!int.TryParse(value.AsSpan(start, end - start), out var percent) ||
                percent is < 0 or > 100 || percent <= highestPercentage) return;
            if (percent != 100 && timer.ElapsedMilliseconds - lastReport < 200) return;
            highestPercentage = percent;
            lastReport = timer.ElapsedMilliseconds;
            AssistantModelDownloader.Report(progress, $"正在导入本地模型：{percent}%");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { shutdown.Cancel(); }
        catch (AggregateException) { /* Preserve the checkpoint even if a cancellation observer is faulty. */ }
        client.Dispose();
        // Keep CTS/semaphore alive for in-flight finally blocks and racing callers (no wait handle).
    }

    // Pin each ancestor before looking up a child: rejects junctions and prevents rename/swap races.
    // OPEN_REPARSE_POINT inspects the entry itself; omitting FILE_SHARE_DELETE pins its name.
    private sealed class DirectoryPins : IDisposable
    {
        private readonly List<SafeFileHandle> handles = [];
        public bool PinPath(string path, bool create, CancellationToken token)
        {
            var root = Path.GetPathRoot(path)!;
            var current = root;
            if (!Pin(current, create: false)) return false;
            foreach (var component in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                token.ThrowIfCancellationRequested();
                current = Path.Combine(current, component);
                if (!Pin(current, create)) return false;
            }
            return true;
        }

        private bool Pin(string path, bool create)
        {
            // FILE_LIST_DIRECTORY participates in sharing checks; a metadata-only (zero-access)
            // handle does not reliably block rename and is insufficient as an ancestor pin.
            var handle = CreateFileW(path, 1, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastWin32Error();
                handle.Dispose();
                if (error is not (2 or 3)) throw new IOException();
                if (!create) return false;
                Directory.CreateDirectory(path);
                handle = CreateFileW(path, 1, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
            }
            try
            {
                if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info)) throw new IOException();
                if ((info.Attributes & (uint)FileAttributes.ReparsePoint) != 0 ||
                    (info.Attributes & (uint)FileAttributes.Directory) == 0) throw new InvalidDataException();
                handles.Add(handle);
                return true;
            }
            catch { handle.Dispose(); throw; }
        }

        public void Dispose()
        {
            for (var i = handles.Count - 1; i >= 0; i--) handles[i].Dispose();
            handles.Clear();
        }
    }

    private static SafeFileHandle OpenOrdinaryFile(string path) =>
        TryOpenOrdinaryFile(path) ?? throw new IOException();

    private static SafeFileHandle? TryOpenOrdinaryFile(string path)
    {
        var handle = CreateFileW(path, 0x80000000, 1, IntPtr.Zero, 3, 0x4A200000, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastWin32Error();
                handle.Dispose();
                if (error is 2 or 3) return null;
                throw new IOException();
            }
            if (!GetFileInformationByHandle(handle, out var info)) throw new IOException();
            if ((info.Attributes & (uint)(FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw new InvalidDataException();
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, IntPtr securityAttributes);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);
}
