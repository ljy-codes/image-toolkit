using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Xunit.Abstractions;
using ImageToolkit.Domain.Assistant;
using ImageToolkit.Infrastructure.Assistant.Models;
using ImageToolkit.Infrastructure.Assistant.Inference;

namespace ImageToolkit.Infrastructure.Tests;

public sealed class AssistantModelDownloaderTests(ITestOutputHelper output) : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "AssistantDownloadTests", Guid.NewGuid().ToString("N"));
    private string Models => Path.Combine(root, "assistant-models");
    private string Staging => Path.Combine(root, "assistant-downloads");
    private static readonly byte[] Data = Enumerable.Range(0, 200).Select(i => (byte)i).ToArray();
    private static AssistantModelDownloadManifest Small => new(Data.Length, Convert.ToHexString(SHA256.HashData(Data)));

    [Fact]
    public void Official_manifest_is_pinned_and_has_no_editable_url()
    {
        Assert.Equal(2_497_280_256, AssistantModelDownloadManifest.Official.SizeBytes);
        Assert.Equal("7485FE6F11AF29433BC51CAB58009521F205840F5B4AE3A32FA7F92E8534FDF5",
            AssistantModelDownloadManifest.Official.Sha256);
        Assert.Equal("https://huggingface.co/Qwen/Qwen3-4B-GGUF/resolve/bc640142c66e1fdd12af0bd68f40445458f3869b/Qwen3-4B-Q4_K_M.gguf?download=true",
            AssistantModelDownloadManifest.DownloadUri.AbsoluteUri);
    }

    [Fact]
    public async Task Verified_download_imports_local_copy_and_removes_only_own_staging()
    {
        var manager = new RecordingManager();
        using var handler = new Handler((_, _) => Task.FromResult(Response(Data)));
        var downloader = Create(manager, handler);
        Assert.False(Directory.Exists(Models));
        Assert.False(Directory.Exists(Staging));
        Directory.CreateDirectory(Staging);
        var unrelated = Path.Combine(Staging, "keep.txt");
        await File.WriteAllTextAsync(unrelated, "caller-owned");
        var progress = new List<string>();
        await downloader.DownloadAsync(new InlineProgress(progress.Add), default);
        Assert.Equal(Data, manager.Imported);
        Assert.Equal(1, manager.Imports);
        Assert.Equal(".gguf", Path.GetExtension(manager.SourcePath));
        Assert.StartsWith(Staging + Path.DirectorySeparatorChar, manager.SourcePath);
        Assert.False(File.Exists(manager.SourcePath));
        Assert.Empty(Directory.GetDirectories(Staging));
        Assert.True(File.Exists(unrelated));
        Assert.NotEmpty(progress);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(AssistantModelDownloadManifest.DownloadUri, request.Uri);
        Assert.Equal("identity", request.Encoding);
        Assert.Null(request.Authorization);
        Assert.Null(request.Cookie);
    }

    [Theory]
    [InlineData("cas-bridge.xethub.hf.co")]
    [InlineData("us.aws.cdn.hf.co")]
    public async Task Official_cdn_redirect_is_followed_manually_without_auth_or_cookies(string host)
    {
        var manager = new RecordingManager();
        using var handler = new Handler((request, _) => Task.FromResult(
            request.RequestUri!.Host == "huggingface.co"
                ? Redirect($"https://{host}/xet-bridge-us/file?X-Amz-Signature=test")
                : Response(Data)));
        await Create(manager, handler).DownloadAsync(null, default);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(host, handler.Requests[1].Uri.Host);
        Assert.All(handler.Requests, request => { Assert.Null(request.Cookie); Assert.Null(request.Authorization); });
        Assert.Equal(Data, manager.Imported);
    }

    [Theory]
    [InlineData("http://cas-bridge.xethub.hf.co/file")]
    [InlineData("https://evil.example/file")]
    [InlineData("https://cas-bridge.xethub.hf.co.evil.example/file")]
    [InlineData("https://user:secret@huggingface.co/file")]
    [InlineData("https://huggingface.co:8443/file")]
    [InlineData("https://huggingface.co/file#fragment")]
    [InlineData("https://127.0.0.1/file")]
    public async Task Untrusted_redirect_is_rejected_before_a_second_request(string target)
    {
        using var handler = new Handler((_, _) => Task.FromResult(Redirect(target)));
        var manager = new RecordingManager();
        await Assert.ThrowsAsync<InvalidDataException>(() => Create(manager, handler).DownloadAsync(null, default));
        Assert.Single(handler.Requests);
        Assert.Equal(0, manager.Imports);
        AssertClean();
    }

    [Fact]
    public async Task Redirect_loop_is_bounded()
    {
        using var handler = new Handler((_, _) => Task.FromResult(Redirect(AssistantModelDownloadManifest.DownloadUri.AbsoluteUri)));
        await Assert.ThrowsAsync<InvalidDataException>(() => Create(new RecordingManager(), handler).DownloadAsync(null, default));
        Assert.InRange(handler.Requests.Count, 1, 6);
        AssertClean();
    }

    [Fact]
    public async Task Redirect_without_location_is_rejected()
    {
        using var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found)));
        await Assert.ThrowsAsync<InvalidDataException>(() => Create(new RecordingManager(), handler).DownloadAsync(null, default));
        AssertClean();
    }

    [Theory]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(206)]
    public async Task Failed_or_partial_response_is_not_imported(int code)
    {
        using var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)code)));
        var manager = new RecordingManager();
        await Assert.ThrowsAsync<HttpRequestException>(() => Create(manager, handler).DownloadAsync(null, default));
        Assert.Equal(0, manager.Imports);
        await AssertPendingAndDiscardAsync(0);
    }

    [Theory]
    [InlineData("short-length")]
    [InlineData("long-length")]
    [InlineData("html")]
    [InlineData("encoding")]
    [InlineData("range")]
    public async Task Unexpected_headers_are_rejected_before_reading_body(string mode)
    {
        var content = new ProbeStream(Data);
        using var handler = new Handler((_, _) =>
        {
            var response = Response(content);
            if (mode == "short-length") response.Content.Headers.ContentLength = Data.Length - 1;
            if (mode == "long-length") response.Content.Headers.ContentLength = Data.Length + 1;
            if (mode == "html") response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/html");
            if (mode == "encoding") response.Content.Headers.ContentEncoding.Add("gzip");
            if (mode == "range") response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 199, 200);
            return Task.FromResult(response);
        });
        var manager = new RecordingManager();
        await Assert.ThrowsAsync<InvalidDataException>(() => Create(manager, handler).DownloadAsync(null, default));
        Assert.Equal(0, content.Reads);
        Assert.Equal(0, manager.Imports);
        Assert.True(content.Disposed);
        AssertClean();
    }

    [Fact]
    public async Task Unknown_content_length_is_streamed_with_bounded_reads()
    {
        var content = new ProbeStream(Data);
        using var handler = new Handler((_, _) => Task.FromResult(Response(content)));
        var manager = new RecordingManager();
        await Create(manager, handler).DownloadAsync(null, default);
        Assert.Equal(Data, manager.Imported);
        Assert.InRange(content.MaximumRequested, 1, 128 * 1024);
        Assert.True(content.Disposed);
        AssertClean();
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task Short_or_oversized_body_is_rejected_even_without_length_header(int difference)
    {
        using var handler = new Handler((_, _) => Task.FromResult(Response(new ProbeStream(new byte[Data.Length + difference]))));
        var manager = new RecordingManager();
        await Assert.ThrowsAsync<InvalidDataException>(() => Create(manager, handler).DownloadAsync(null, default));
        Assert.Equal(0, manager.Imports);
        AssertClean();
    }

    [Fact]
    public async Task Hash_mismatch_does_not_replace_old_model()
    {
        var manager = new RecordingManager();
        var bad = Data.ToArray();
        bad[0] ^= 1;
        using var handler = new Handler((_, _) => Task.FromResult(Response(bad)));
        await Assert.ThrowsAsync<InvalidDataException>(() => Create(manager, handler).DownloadAsync(null, default));
        Assert.Equal(0, manager.Imports);
        Assert.Equal("old-model", manager.ActiveModel);
        AssertClean();
    }

    [Fact]
    public async Task Cancellation_during_copy_preserves_checkpoint_and_keeps_old_model()
    {
        using var cts = new CancellationTokenSource();
        using var handler = new Handler((_, _) => Task.FromResult(Response(new ProbeStream(Data))));
        var manager = new RecordingManager();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Create(manager, handler).DownloadAsync(
            new InlineProgress(message => { if (message.Contains('%')) cts.Cancel(); }), cts.Token));
        Assert.Equal(0, manager.Imports);
        await AssertPendingAndDiscardAsync(64);
    }

    [Fact]
    public async Task Cancelled_request_never_creates_directory_or_sends_http()
    {
        using var handler = new Handler((_, _) => throw new InvalidOperationException("must not send"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Create(new RecordingManager(), handler).DownloadAsync(null, cts.Token));
        Assert.Empty(handler.Requests);
        Assert.False(Directory.Exists(Models));
        Assert.False(Directory.Exists(Staging));
    }

    [Fact]
    public async Task Header_timeout_is_bounded_and_preserves_checkpoint()
    {
        using var handler = new Handler(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return Response(Data); });
        await Assert.ThrowsAsync<TimeoutException>(() => Create(new RecordingManager(), handler,
            inactivityTimeout: TimeSpan.FromMilliseconds(40)).DownloadAsync(null, default));
        await AssertPendingAndDiscardAsync(0);
    }

    [Fact]
    public async Task Stream_failure_does_not_import_and_preserves_partial_file()
    {
        using var handler = new Handler((_, _) => Task.FromResult(Response(new ProbeStream(Data, failAfterFirstRead: true))));
        var manager = new RecordingManager();
        await Assert.ThrowsAsync<IOException>(() => Create(manager, handler).DownloadAsync(null, default));
        Assert.Equal(0, manager.Imports);
        await AssertPendingAndDiscardAsync(64);
    }

    [Fact]
    public async Task Import_failure_keeps_old_model_and_preserves_complete_download()
    {
        using var handler = new Handler((_, _) => Task.FromResult(Response(Data)));
        var manager = new RecordingManager { FailImport = true };
        await Assert.ThrowsAsync<IOException>(() => Create(manager, handler).DownloadAsync(null, default));
        Assert.Equal("old-model", manager.ActiveModel);
        Assert.Equal(1, manager.Imports);
        await AssertPendingAndDiscardAsync(Data.Length);
    }

    [Fact]
    public async Task Disk_precheck_includes_staging_and_import_copy_and_sends_no_http_if_insufficient()
    {
        using var handler = new Handler((_, _) => Task.FromResult(Response(Data)));
        var downloader = Create(new RecordingManager(), handler, available: _ =>
            AssistantModelDownloader.DiskReserveBytes + 2 * Data.Length - 1);
        await Assert.ThrowsAsync<IOException>(() => downloader.DownloadAsync(null, default));
        Assert.Empty(handler.Requests);
        AssertClean();
    }

    [Fact]
    public async Task Disk_is_rechecked_before_import()
    {
        var available = long.MaxValue;
        using var handler = new Handler((_, _) => Task.FromResult(Response(Data)));
        var manager = new RecordingManager();
        var downloader = Create(manager, handler, available: _ => available);
        await Assert.ThrowsAsync<IOException>(() => downloader.DownloadAsync(
            new InlineProgress(message => { if (message.Contains("100%")) available = 0; }), default));
        Assert.Equal(0, manager.Imports);
        await AssertPendingAndDiscardAsync(Data.Length);
    }

    [Fact]
    public async Task Network_drive_is_rejected_at_operation_not_construction()
    {
        using var handler = new Handler((_, _) => throw new InvalidOperationException("must not send"));
        var probes = 0;
        var downloader = Create(new RecordingManager(), handler, driveType: _ => { probes++; return DriveType.Network; });
        Assert.Equal(0, probes);
        await Assert.ThrowsAsync<InvalidDataException>(() => downloader.DownloadAsync(null, default));
        Assert.Empty(handler.Requests);
        Assert.False(Directory.Exists(Models));
        Assert.False(Directory.Exists(Staging));
    }

    [Theory]
    [InlineData(@"\\server\share\models")]
    [InlineData(@"\\?\C:\models")]
    [InlineData(@"C:\models:stream")]
    public async Task Unsafe_directory_is_rejected_without_network_or_disk_probes(string path)
    {
        using var handler = new Handler((_, _) => throw new InvalidOperationException("must not send"));
        var downloader = new AssistantModelDownloader(new RecordingManager(), path, handler, Small,
            availableFreeSpace: _ => throw new InvalidOperationException("must not query free space"),
            driveTypeProvider: _ => throw new InvalidOperationException("must not query drive"));
        await Assert.ThrowsAsync<InvalidDataException>(() => downloader.DownloadAsync(null, default));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Import_progress_is_throttled_and_untrusted_messages_are_never_forwarded()
    {
        using var handler = new Handler((_, _) => Task.FromResult(Response(Data)));
        var manager = new RecordingManager { ProgressReports = 20_000 };
        var messages = new List<string>();
        using var downloader = Create(manager, handler);
        await downloader.DownloadAsync(new InlineProgress(messages.Add), default);
        Assert.InRange(messages.Count, 1, 210);
        Assert.DoesNotContain(messages, message => message.Contains("secret"));
        Assert.Contains(messages, message => message.Contains("100%"));
    }

    [Fact]
    public async Task Network_exception_never_exposes_signed_url_in_exception_chain()
    {
        using var handler = new Handler((_, _) => throw new HttpRequestException(
            "https://cas-bridge.xethub.hf.co/file?token=secret", new IOException("secret")));
        using var downloader = Create(new RecordingManager(), handler);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => downloader.DownloadAsync(null, default));
        Assert.DoesNotContain("secret", error.ToString());
        Assert.DoesNotContain("https://", error.ToString());
        await AssertPendingAndDiscardAsync(0);
    }

    [Fact]
    public async Task Disposing_cancels_active_request_and_rejects_future_downloads()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new Handler(async (_, ct) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return Response(Data);
        });
        var downloader = Create(new RecordingManager(), handler);
        var running = downloader.DownloadAsync(null, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        downloader.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => downloader.DownloadAsync(null, default));
        downloader.Dispose();
        await AssertPendingAndDiscardAsync(0);
    }

    [Fact]
    public async Task Cancelled_waiter_does_not_start_second_http_or_leak_gate()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new Handler(async (_, ct) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return Response(Data);
        });
        using var downloader = Create(new RecordingManager(), handler);
        var first = downloader.DownloadAsync(null, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var cancellation = new CancellationTokenSource();
        var second = downloader.DownloadAsync(null, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        Assert.Single(handler.Requests);
        release.SetResult();
        await first;
        await downloader.DownloadAsync(null, default);
        Assert.Equal(2, handler.Requests.Count);
        AssertClean();
    }

    [Fact]
    public async Task Body_inactivity_timeout_preserves_checkpoint()
    {
        using var handler = new Handler((_, _) => Task.FromResult(Response(new StalledStream())));
        using var downloader = Create(new RecordingManager(), handler, inactivityTimeout: TimeSpan.FromMilliseconds(40));
        await Assert.ThrowsAsync<TimeoutException>(() => downloader.DownloadAsync(null, default));
        await AssertPendingAndDiscardAsync(0);
    }

    [Fact]
    public async Task Download_directory_cannot_be_renamed_while_request_is_running()
    {
        var protectedDirectory = false;
        using var handler = new Handler((_, _) =>
        {
            try { Directory.Move(Staging, Staging + "-moved"); }
            catch (IOException) { protectedDirectory = true; }
            return Task.FromResult(Response(Data));
        });
        using var downloader = Create(new RecordingManager(), handler);
        await downloader.DownloadAsync(null, default);
        Assert.True(protectedDirectory);
        AssertClean();
    }

    [Fact]
    public async Task Unexpected_existing_staging_file_is_not_deleted_on_create_failure()
    {
        string? unexpected = null;
        using var handler = new Handler((_, _) =>
        {
            unexpected = Path.Combine(Assert.Single(Directory.GetDirectories(Staging)),
                AssistantModelDownloadManifest.FileName);
            File.WriteAllText(unexpected, "not-owned");
            return Task.FromResult(Response(Data));
        });
        using var downloader = Create(new RecordingManager(), handler);
        await Assert.ThrowsAsync<IOException>(() => downloader.DownloadAsync(null, default));
        Assert.NotNull(unexpected);
        Assert.True(File.Exists(unexpected));
        Assert.Equal("not-owned", await File.ReadAllTextAsync(unexpected));
    }

    [Fact]
    public async Task Cleanup_failure_is_explicit_and_does_not_rollback_committed_import()
    {
        using var handler = new Handler((_, _) => Task.FromResult(Response(Data)));
        var manager = new RecordingManager { LockSourceOnImport = true };
        using var downloader = Create(manager, handler);
        try
        {
            var error = await Assert.ThrowsAsync<AssistantModelDownloadCleanupException>(() =>
                downloader.DownloadAsync(null, default));
            Assert.Contains("模型可能已安装，但暂存清理未完成", error.Message);
            Assert.DoesNotContain(Staging, error.ToString());
            Assert.Equal("new-model", manager.ActiveModel);
            Assert.Equal(Data, manager.Imported);
            Assert.True(File.Exists(manager.SourcePath));
        }
        finally { manager.SourceLock?.Dispose(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reparse_directory_is_rejected_before_http_and_never_changes_target(bool modelDirectory)
    {
        var target = Path.Combine(root, "unrelated");
        Directory.CreateDirectory(target);
        var marker = Path.Combine(target, "keep.txt");
        await File.WriteAllTextAsync(marker, "untouched");
        var link = modelDirectory ? Models : Staging;
        CreateJunction(link, target);
        try
        {
            using var handler = new Handler((_, _) => throw new InvalidOperationException("must not send"));
            using var downloader = Create(new RecordingManager(), handler);
            await Assert.ThrowsAsync<InvalidDataException>(() => downloader.DownloadAsync(null, default));
            Assert.Empty(handler.Requests);
            Assert.Equal("untouched", await File.ReadAllTextAsync(marker));
            Assert.Single(Directory.GetFileSystemEntries(target));
        }
        finally { Directory.Delete(link); }
    }

    [Theory]
    [InlineData("success")]
    [InlineData("invalid-gguf")]
    [InlineData("cancel-import")]
    [InlineData("hash-mismatch")]
    public async Task Real_manager_preserves_atomic_old_model_on_download_or_import_failure(string mode)
    {
        Directory.CreateDirectory(root);
        var oldSource = Path.Combine(root, "old.gguf");
        await File.WriteAllBytesAsync(oldSource, Gguf(128));
        var manager = new AssistantModelManager(Models);
        await manager.ImportAsync(oldSource, null, default);
        var old = await manager.GetStatusAsync(default);
        var bytes = mode == "invalid-gguf" ? Data : Gguf(400_000);
        var expectedHash = mode == "hash-mismatch" ? new string('0', 64) : Convert.ToHexString(SHA256.HashData(bytes));
        using var handler = new Handler((_, _) => Task.FromResult(Response(bytes)));
        using var downloader = new AssistantModelDownloader(manager, Staging, handler,
            new(bytes.Length, expectedHash), _ => long.MaxValue, _ => DriveType.Fixed);
        using var cts = new CancellationTokenSource();
        var operation = downloader.DownloadAsync(new InlineProgress(message =>
        {
            if (mode == "cancel-import" && message.StartsWith("正在导入本地模型：")) cts.Cancel();
        }), cts.Token);
        if (mode == "success") await operation;
        else if (mode == "cancel-import") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        else await Assert.ThrowsAsync<InvalidDataException>(() => operation);
        var current = await manager.GetStatusAsync(default);
        Assert.True(current.Installed);
        if (mode == "success") Assert.Equal(expectedHash, current.Sha256);
        else Assert.Equal(old, current);
        Assert.Single(Directory.GetFiles(Models, "*.gguf"));
        Assert.Empty(Directory.GetFiles(Models, "*.tmp"));
        Assert.True(File.Exists(oldSource));
        if (mode == "cancel-import")
        {
            Assert.Equal(new AssistantDownloadSnapshot(bytes.Length, bytes.Length), await downloader.GetPendingAsync(default));
            await downloader.DiscardAsync(default);
        }
        AssertClean();
    }

    [ProductionDownloadSmoke]
    public async Task Production_download_cancels_after_first_block_without_import_or_staging_residue()
    {
        var manager = new RecordingManager();
        using var downloader = new AssistantModelDownloader(manager, Staging);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var receivedBlock = false;
        Task? discard = null;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => downloader.DownloadAsync(
            new InlineProgress(message =>
            {
                if (!message.StartsWith("正在下载官方模型：")) return;
                receivedBlock = true;
                discard ??= downloader.DiscardAsync(default);
            }), cancellation.Token));
        Assert.True(receivedBlock, "The explicit network smoke must receive a block, not merely time out.");
        Assert.NotNull(discard);
        await discard;
        Assert.Equal(0, manager.Imports);
        AssertClean();
    }

    public sealed class ProductionDownloadSmokeAttribute : FactAttribute
    {
        public ProductionDownloadSmokeAttribute()
        {
            if (Environment.GetEnvironmentVariable("IMAGETOOLKIT_ASSISTANT_DOWNLOAD_SMOKE") != "1")
                Skip = "Explicit opt-in production HTTPS smoke; disabled in ordinary tests.";
        }
    }

    [ProductionResumeSmoke]
    public async Task Production_resume_pause_restart_range_then_cancel_cleans_without_import()
    {
        var manager = new RecordingManager();
        long offset;
        using (var transport = new ProductionProbeHandler())
        using (var downloader = new AssistantModelDownloader(manager, Staging, transport, AssistantModelDownloadManifest.Official))
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90)))
        {
            Task? pause = null;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => downloader.DownloadAsync(
                new InlineProgress(message =>
                {
                    if (message.StartsWith("正在下载官方模型：")) pause ??= downloader.PauseAsync();
                }), deadline.Token));
            Assert.NotNull(pause);
            await pause;
            var pending = Assert.IsType<AssistantDownloadSnapshot>(await downloader.GetPendingAsync(default));
            offset = pending.DownloadedBytes;
            Assert.InRange(offset, 1, 128 * 1024);
            Assert.Equal(AssistantModelDownloadManifest.Official.SizeBytes, pending.TotalBytes);
            LogObservations("pause", transport);
        }
        using (var transport = new ProductionProbeHandler())
        using (var restarted = new AssistantModelDownloader(manager, Staging, transport, AssistantModelDownloadManifest.Official))
        using (var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(90)))
        {
            var pending = await restarted.GetPendingAsync(default);
            Assert.Equal(offset, pending?.DownloadedBytes);
            Assert.Empty(transport.Observations); // Restart/query is strictly local.
            var received = false;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => restarted.DownloadAsync(
                new InlineProgress(message =>
                {
                    if (!message.StartsWith("正在下载官方模型：")) return;
                    received = true;
                    cancellation.Cancel();
                }), cancellation.Token));
            Assert.True(received, "Resume smoke must receive a block, not merely time out.");
            LogObservations("resume", transport);
            Assert.Contains(transport.Observations, observation =>
                observation.Status == 206 && observation.From == offset &&
                observation.To == AssistantModelDownloadManifest.Official.SizeBytes - 1 &&
                observation.Total == AssistantModelDownloadManifest.Official.SizeBytes);
            Assert.All(transport.Observations, observation =>
                Assert.Equal($"bytes={offset}-{AssistantModelDownloadManifest.Official.SizeBytes - 1}", observation.Range));
            var remaining = Assert.IsType<AssistantDownloadSnapshot>(await restarted.GetPendingAsync(default));
            Assert.InRange(remaining.DownloadedBytes, offset + 1, offset + 128 * 1024);
            await restarted.DiscardAsync(default);
            Assert.Null(await restarted.GetPendingAsync(default));
        }
        Assert.Equal(0, manager.Imports);
        AssertClean();

        void LogObservations(string phase, ProductionProbeHandler transport)
        {
            foreach (var observation in transport.Observations)
                output.WriteLine($"{phase}: host={observation.Host}; status={observation.Status}; " +
                    $"type={observation.Type}; length={observation.Length}; range={observation.Range}; " +
                    $"contentRange={observation.From}-{observation.To}/{observation.Total}");
        }
    }

    public sealed class ProductionResumeSmokeAttribute : FactAttribute
    {
        public ProductionResumeSmokeAttribute()
        {
            if (Environment.GetEnvironmentVariable("IMAGETOOLKIT_ASSISTANT_RESUME_SMOKE") != "1")
                Skip = "Explicit production Range smoke; at most two application read blocks; disabled normally.";
        }
    }

    private sealed record NetworkObservation(string Host, int Status, string? Type, long? Length,
        string? Range, long? From, long? To, long? Total);

    private sealed class ProductionProbeHandler : DelegatingHandler
    {
        public List<NetworkObservation> Observations { get; } = [];
        public ProductionProbeHandler() : base(new HttpClientHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false,
            AutomaticDecompression = DecompressionMethods.None, MaxResponseHeadersLength = 32
        }) { }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = await base.SendAsync(request, token);
            var content = response.Content.Headers;
            // Do not retain/log the URI: official CDN query strings contain credentials.
            Observations.Add(new(request.RequestUri!.Host, (int)response.StatusCode,
                content.ContentType?.MediaType, content.ContentLength, request.Headers.Range?.ToString(),
                content.ContentRange?.From, content.ContentRange?.To, content.ContentRange?.Length));
            return response;
        }
    }

    private static byte[] Gguf(int padding)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("GGUF"u8);
        writer.Write(3u);
        writer.Write(1ul);
        writer.Write(1ul);
        writer.Write((ulong)"general.architecture"u8.Length);
        writer.Write("general.architecture"u8);
        writer.Write(8u);
        writer.Write((ulong)"qwen3"u8.Length);
        writer.Write("qwen3"u8);
        writer.Write(new byte[padding]);
        return stream.ToArray();
    }

    [Fact]
    public void Resume_directory_pin_reports_incomplete_without_looking_up_missing_children()
    {
        Directory.CreateDirectory(root);
        var missing = Path.Combine(root, "missing");
        // Looking up this invalid child would fail. The missing parent must stop traversal,
        // and callers must receive false rather than treating partial ancestor pins as complete.
        var path = Path.Combine(missing, new string('x', 300));
        var type = typeof(AssistantModelDownloader).GetNestedType("DirectoryPins",
            System.Reflection.BindingFlags.NonPublic)!;
        using var pins = (IDisposable)Activator.CreateInstance(type, nonPublic: true)!;
        var result = type.GetMethod("PinPath")!.Invoke(pins, [path, false, CancellationToken.None]);
        Assert.Equal(false, result);
        Assert.False(Directory.Exists(missing));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Resume_directory_pin_reports_complete_only_with_all_directories_locked(bool create)
    {
        if (!create) Directory.CreateDirectory(Staging);
        var type = typeof(AssistantModelDownloader).GetNestedType("DirectoryPins",
            System.Reflection.BindingFlags.NonPublic)!;
        using var pins = (IDisposable)Activator.CreateInstance(type, nonPublic: true)!;
        var result = type.GetMethod("PinPath")!.Invoke(pins, [Staging, create, CancellationToken.None]);
        Assert.Equal(true, result);
        Assert.Throws<IOException>(() => Directory.Move(Staging, Staging + "-moved"));
    }

    [Fact]
    public async Task Resume_missing_download_directory_query_does_not_create_or_access_children()
    {
        using var handler = new Handler((_, _) => throw new InvalidOperationException("no network"));
        using var downloader = Create(new RecordingManager(), handler);
        Assert.Null(await downloader.GetPendingAsync(default));
        Assert.False(Directory.Exists(Staging));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Resume_pause_persists_one_checkpoint_and_restart_query_never_uses_network()
    {
        await CreatePausedDownload();
        using var handler = new Handler((_, _) => throw new InvalidOperationException("no network"));
        using var restarted = Create(new RecordingManager(), handler);
        Assert.Equal(new AssistantDownloadSnapshot(64, Data.Length), await restarted.GetPendingAsync(default));
        Assert.Empty(handler.Requests);
        Assert.Single(Directory.GetDirectories(Staging));
        Assert.InRange(Directory.GetFiles(Staging, "*", SearchOption.AllDirectories).Length, 1, 3);
        await restarted.DiscardAsync(default);
        Assert.Null(await restarted.GetPendingAsync(default));
        AssertClean();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resume_exact_range_works_but_ignored_range_preserves_existing_progress(bool ignoreRange)
    {
        await CreatePausedDownload();
        using var handler = new Handler((request, _) =>
        {
            Assert.Equal("bytes=64-199", request.Headers.Range?.ToString());
            return Task.FromResult(ignoreRange ? Response(Data) : Partial(64));
        });
        var manager = new RecordingManager();
        using var downloader = Create(manager, handler);
        if (ignoreRange)
        {
            var error = await Assert.ThrowsAsync<AssistantModelResumeNotSupportedException>(() =>
                downloader.DownloadAsync(null, default));
            Assert.Contains("进度已保留", error.Message);
            Assert.Equal(0, manager.Imports);
            var part = Assert.Single(Directory.GetFiles(Staging, "*.gguf", SearchOption.AllDirectories));
            Assert.Equal(Data[..64], await File.ReadAllBytesAsync(part));
            Assert.Equal(new AssistantDownloadSnapshot(64, 200), await downloader.GetPendingAsync(default));
            await downloader.DiscardAsync(default);
        }
        else
        {
            await downloader.DownloadAsync(null, default);
            Assert.Equal(Data, manager.Imported);
            Assert.Equal(1, manager.Imports);
        }
        Assert.Null(await downloader.GetPendingAsync(default));
        AssertClean();
    }

    [Theory]
    [InlineData("start")]
    [InlineData("end")]
    [InlineData("total")]
    [InlineData("unit")]
    [InlineData("missing")]
    [InlineData("length")]
    [InlineData("multipart")]
    public async Task Resume_rejects_inexact_206_before_reading_body(string mode)
    {
        await CreatePausedDownload();
        var body = new ProbeStream(Data[64..]);
        using var handler = new Handler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new StreamContent(body) };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(64, 199, 200);
            switch (mode)
            {
                case "start": response.Content.Headers.ContentRange = new(63, 199, 200); break;
                case "end": response.Content.Headers.ContentRange = new(64, 198, 200); break;
                case "total": response.Content.Headers.ContentRange = new(64, 199, 201); break;
                case "unit": response.Content.Headers.ContentRange.Unit = "items"; break;
                case "missing": response.Content.Headers.ContentRange = null; break;
                case "length": response.Content.Headers.ContentLength = 200; break;
                case "multipart": response.Content.Headers.ContentType = new("multipart/byteranges"); break;
            }
            return Task.FromResult(response);
        });
        var manager = new RecordingManager();
        using var downloader = Create(manager, handler);
        await Assert.ThrowsAsync<InvalidDataException>(() => downloader.DownloadAsync(null, default));
        Assert.Equal(0, body.Reads);
        Assert.Equal(0, manager.Imports);
        AssertClean();
    }

    [Fact]
    public async Task Resume_checks_full_hash_including_persisted_prefix()
    {
        await CreatePausedDownload();
        var partial = Assert.Single(Directory.GetFiles(Staging, "*.gguf", SearchOption.AllDirectories));
        var bytes = await File.ReadAllBytesAsync(partial);
        bytes[0] ^= 1;
        await File.WriteAllBytesAsync(partial, bytes);
        using var handler = new Handler((_, _) => Task.FromResult(Partial(64)));
        var manager = new RecordingManager();
        using var downloader = Create(manager, handler);
        await Assert.ThrowsAsync<InvalidDataException>(() => downloader.DownloadAsync(null, default));
        Assert.Equal(0, manager.Imports);
        AssertClean();
    }

    [Fact]
    public async Task Resume_discard_stops_active_request_and_cleans_before_return()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new Handler(async (_, ct) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return Response(Data);
        });
        using var downloader = Create(new RecordingManager(), handler);
        var running = downloader.DownloadAsync(null, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await downloader.DiscardAsync(default);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Null(await downloader.GetPendingAsync(default));
        AssertClean();
    }

    [Fact]
    public async Task Resume_discard_reports_typed_cleanup_failure_then_can_be_retried()
    {
        await CreatePausedDownload();
        using var handler = new Handler((_, _) => throw new InvalidOperationException("no network"));
        using var downloader = Create(new RecordingManager(), handler);
        var file = Assert.Single(Directory.GetFiles(Staging, "*.gguf", SearchOption.AllDirectories));
        using (var held = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            await Assert.ThrowsAsync<AssistantModelDownloadCleanupException>(() => downloader.DiscardAsync(default));
        await downloader.DiscardAsync(default);
        Assert.Null(await downloader.GetPendingAsync(default));
        AssertClean();
    }

    [Fact]
    public async Task Resume_checkpoint_metadata_is_untrusted_and_discard_never_follows_paths_in_it()
    {
        await CreatePausedDownload();
        var marker = Path.Combine(Staging, "keep.txt");
        await File.WriteAllTextAsync(marker, "untouched");
        var state = Assert.Single(Directory.GetFiles(Staging, "*.json", SearchOption.AllDirectories));
        await File.WriteAllTextAsync(state, "{\"FileName\":\"../keep.txt\",\"SizeBytes\":200}");
        using var handler = new Handler((_, _) => throw new InvalidOperationException("no network"));
        using var downloader = Create(new RecordingManager(), handler);
        await Assert.ThrowsAsync<InvalidDataException>(() => downloader.GetPendingAsync(default));
        await downloader.DiscardAsync(default);
        Assert.Equal("untouched", await File.ReadAllTextAsync(marker));
        Assert.Empty(handler.Requests);
        AssertClean();
    }

    [Fact]
    public async Task Resume_coordinator_is_entered_only_for_import_not_network()
    {
        var coordinator = new RecordingCoordinator();
        using var handler = new Handler((_, _) =>
        {
            Assert.Equal(0, coordinator.Entries);
            return Task.FromResult(Response(Data));
        });
        var manager = new RecordingManager { BeforeImport = () => Assert.True(coordinator.InLease) };
        using var downloader = new AssistantModelDownloader(manager, Staging, handler, Small,
            _ => long.MaxValue, _ => DriveType.Fixed, coordinator: coordinator);
        await downloader.DownloadAsync(null, default);
        Assert.Equal(1, coordinator.Entries);
        Assert.False(coordinator.InLease);
        Assert.Equal(Data, manager.Imported);
        AssertClean();
    }

    [Fact]
    public async Task Resume_image_preemption_preserves_complete_file_and_import_retries_without_http()
    {
        var coordinator = new AssistantResourceCoordinator();
        var manager = new RecordingManager { BlockFirstImport = true };
        using var handler = new Handler((_, _) => Task.FromResult(Response(Data)));
        using var downloader = new AssistantModelDownloader(manager, Staging, handler, Small,
            _ => long.MaxValue, _ => DriveType.Fixed, coordinator: coordinator);
        var running = downloader.DownloadAsync(null, default);
        await manager.ImportStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using (await coordinator.AcquireImagePriorityAsync(default).WaitAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.False(running.IsCompleted);
            Assert.Equal(Data.Length, new FileInfo(Assert.Single(
                Directory.GetFiles(Staging, "*.gguf", SearchOption.AllDirectories))).Length);
            await downloader.PauseAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
            Assert.Equal(new AssistantDownloadSnapshot(Data.Length, Data.Length), await downloader.GetPendingAsync(default));
        }
        await downloader.DownloadAsync(null, default);
        Assert.Equal(2, manager.Imports);
        Assert.Single(handler.Requests);
        Assert.Equal(Data, manager.Imported);
        AssertClean();
    }

    [Fact]
    public async Task Resume_repeated_pause_uses_one_fixed_directory_and_monotonic_offsets()
    {
        await CreatePausedDownload();
        var session = Assert.Single(Directory.GetDirectories(Staging));
        foreach (var offset in new[] { 64, 128 })
        {
            using var handler = new Handler((request, _) =>
            {
                Assert.Equal($"bytes={offset}-199", request.Headers.Range?.ToString());
                var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new StreamContent(new ProbeStream(Data[offset..]))
                };
                response.Content.Headers.ContentRange = new(offset, 199, 200);
                return Task.FromResult(response);
            });
            using var downloader = Create(new RecordingManager(), handler);
            Task? pause = null;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => downloader.DownloadAsync(new InlineProgress(message =>
            {
                if (message.StartsWith("正在下载官方模型：")) pause ??= downloader.PauseAsync();
            }), default));
            Assert.NotNull(pause);
            await pause;
            Assert.Equal(new AssistantDownloadSnapshot(offset + 64, 200), await downloader.GetPendingAsync(default));
            Assert.Equal(session, Assert.Single(Directory.GetDirectories(Staging)));
            Assert.Equal(2, Directory.GetFiles(session).Length);
        }
    }

    [Fact]
    public async Task Resume_range_is_preserved_across_official_redirect()
    {
        await CreatePausedDownload();
        using var handler = new Handler((request, _) =>
        {
            Assert.Equal("bytes=64-199", request.Headers.Range?.ToString());
            return Task.FromResult(request.RequestUri!.Host == "huggingface.co"
                ? Redirect("https://us.aws.cdn.hf.co/file?signature=not-logged")
                : Partial(64));
        });
        using var downloader = Create(new RecordingManager(), handler);
        await downloader.DownloadAsync(null, default);
        Assert.Equal(2, handler.Requests.Count);
        AssertClean();
    }

    [Fact]
    public async Task Resume_query_rejects_a_directory_reparse_at_partial_file_and_does_not_touch_target()
    {
        await CreatePausedDownload();
        var partial = Assert.Single(Directory.GetFiles(Staging, "*.gguf", SearchOption.AllDirectories));
        File.Delete(partial);
        var target = Path.Combine(root, "target");
        Directory.CreateDirectory(target);
        var marker = Path.Combine(target, "keep.txt");
        await File.WriteAllTextAsync(marker, "untouched");
        CreateJunction(partial, target);
        try
        {
            using var handler = new Handler((_, _) => throw new InvalidOperationException("no network"));
            using var downloader = Create(new RecordingManager(), handler);
            await Assert.ThrowsAsync<InvalidDataException>(() => downloader.GetPendingAsync(default));
            Assert.Empty(handler.Requests);
            Assert.Equal("untouched", await File.ReadAllTextAsync(marker));
        }
        finally { Directory.Delete(partial); }
    }

    [Fact]
    public async Task Resume_space_is_rechecked_inside_import_lease_after_waiting()
    {
        var available = long.MaxValue;
        var coordinator = new RecordingCoordinator { BeforeEnter = () => available = 0 };
        using var handler = new Handler((_, _) => Task.FromResult(Response(Data)));
        var manager = new RecordingManager();
        using var downloader = new AssistantModelDownloader(manager, Staging, handler, Small,
            _ => available, _ => DriveType.Fixed, coordinator: coordinator);
        await Assert.ThrowsAsync<IOException>(() => downloader.DownloadAsync(null, default));
        Assert.Equal(0, manager.Imports);
        await AssertPendingAndDiscardAsync(Data.Length);
    }

    [Fact]
    public async Task Resume_concurrent_pause_and_discard_leave_no_checkpoint_or_busy_gate()
    {
        using var handler = new Handler((_, _) => Task.FromResult(Response(new ProbeStream(Data))));
        using var downloader = Create(new RecordingManager(), handler);
        Task? pause = null;
        Task? discard = null;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => downloader.DownloadAsync(new InlineProgress(message =>
        {
            if (!message.StartsWith("正在下载官方模型：")) return;
            pause ??= downloader.PauseAsync();
            discard ??= downloader.DiscardAsync(default);
        }), default));
        Assert.NotNull(pause);
        Assert.NotNull(discard);
        await Task.WhenAll(pause, discard);
        Assert.Null(await downloader.GetPendingAsync(default));
        await downloader.DownloadAsync(null, default);
        AssertClean();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resume_hardlinked_part_is_rejected_before_append_or_200_truncate(bool ignoreRange)
    {
        await CreatePausedDownload();
        var part = Assert.Single(Directory.GetFiles(Staging, "*.gguf", SearchOption.AllDirectories));
        var target = Path.Combine(root, "external.gguf");
        var original = Data[..64];
        await File.WriteAllBytesAsync(target, original);
        File.Delete(part);
        Assert.True(CreateHardLinkW(part, target, IntPtr.Zero), $"Hardlink fixture failed: {Marshal.GetLastWin32Error()}");
        var body = new ProbeStream(ignoreRange ? Data : Data[64..]);
        using var handler = new Handler((_, _) =>
        {
            var response = Response(body);
            if (!ignoreRange)
            {
                response.StatusCode = HttpStatusCode.PartialContent;
                response.Content.Headers.ContentRange = new(64, 199, 200);
            }
            return Task.FromResult(response);
        });
        using var downloader = Create(new RecordingManager(), handler);
        if (ignoreRange)
            await Assert.ThrowsAsync<AssistantModelResumeNotSupportedException>(() => downloader.DownloadAsync(null, default));
        else
            await Assert.ThrowsAsync<InvalidDataException>(() => downloader.DownloadAsync(null, default));
        Assert.Equal(0, body.Reads);
        Assert.Equal(original, await File.ReadAllBytesAsync(target));
        if (ignoreRange) await downloader.DiscardAsync(default);
        AssertClean();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resume_external_cancellation_or_dispose_preserves_part_and_restart_can_finish(bool dispose)
    {
        using var cancellation = new CancellationTokenSource();
        using (var handler = new Handler((_, _) => Task.FromResult(Response(new ProbeStream(Data)))))
        using (var downloader = Create(new RecordingManager(), handler))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => downloader.DownloadAsync(new InlineProgress(message =>
            {
                if (!message.StartsWith("正在下载官方模型：")) return;
                if (dispose) downloader.Dispose();
                else cancellation.Cancel();
            }), cancellation.Token));
        }
        using var nextHandler = new Handler((request, _) =>
        {
            Assert.Equal("bytes=64-199", request.Headers.Range?.ToString());
            return Task.FromResult(Partial(64));
        });
        var manager = new RecordingManager();
        using var restarted = Create(manager, nextHandler);
        Assert.Equal(new AssistantDownloadSnapshot(64, 200), await restarted.GetPendingAsync(default));
        await restarted.DownloadAsync(null, default);
        Assert.Equal(Data, manager.Imported);
        AssertClean();
    }

    [Fact]
    public async Task Resume_pause_waits_even_when_a_cancellation_callback_throws()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new Handler(async (_, ct) =>
        {
            using var callback = ct.Register(() => throw new InvalidOperationException("callback secret"));
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return Response(Data);
        });
        using var downloader = Create(new RecordingManager(), handler);
        var running = downloader.DownloadAsync(null, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await downloader.PauseAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Equal(new AssistantDownloadSnapshot(0, 200), await downloader.GetPendingAsync(default));
        await downloader.DiscardAsync(default);
        AssertClean();
    }

    private async Task CreatePausedDownload()
    {
        using var handler = new Handler((_, _) => Task.FromResult(Response(new ProbeStream(Data))));
        using var downloader = Create(new RecordingManager(), handler);
        Task? pause = null;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => downloader.DownloadAsync(
            new InlineProgress(message =>
            {
                if (message.StartsWith("正在下载官方模型：")) pause ??= downloader.PauseAsync();
            }), default));
        Assert.NotNull(pause);
        await pause;
    }

    private async Task AssertPendingAndDiscardAsync(long expected)
    {
        using var handler = new Handler((_, _) => throw new InvalidOperationException("local operation must not send HTTP"));
        using var restarted = Create(new RecordingManager(), handler);
        Assert.Equal(new AssistantDownloadSnapshot(expected, Data.Length), await restarted.GetPendingAsync(default));
        await restarted.DiscardAsync(default);
        Assert.Null(await restarted.GetPendingAsync(default));
        Assert.Empty(handler.Requests);
        AssertClean();
    }

    private static HttpResponseMessage Partial(int offset) => new(HttpStatusCode.PartialContent)
    {
        Content = new ByteArrayContent(Data[offset..])
        {
            Headers = { ContentRange = new ContentRangeHeaderValue(offset, Data.Length - 1, Data.Length) }
        }
    };

    private sealed class RecordingCoordinator : IAssistantResourceCoordinator
    {
        public int Entries { get; private set; }
        public bool InLease { get; private set; }
        public bool IsImageWorkActive => false;
        public Action? BeforeEnter { get; init; }
        public async Task<T> RunAssistantAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
        {
            Entries++;
            BeforeEnter?.Invoke();
            InLease = true;
            try { return await action(cancellationToken); }
            finally { InLease = false; }
        }
        public Task<IDisposable> AcquireImagePriorityAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task CancelAssistantAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    // Directory junctions exercise the same reparse boundary without requiring the Windows
    // CreateSymbolicLink privilege, developer mode, a shell, or any external/network test path.
    private static void CreateJunction(string link, string target)
    {
        Directory.CreateDirectory(link);
        using var handle = CreateFileW(link, 0x40000000, 0, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException($"Junction fixture open failed: {Marshal.GetLastWin32Error()}");
        var substitute = Encoding.Unicode.GetBytes(@"\??\" + target);
        var display = Encoding.Unicode.GetBytes(target);
        var buffer = new byte[16 + substitute.Length + 2 + display.Length + 2];
        BitConverter.GetBytes(0xA0000003u).CopyTo(buffer, 0);
        BitConverter.GetBytes((ushort)(buffer.Length - 8)).CopyTo(buffer, 4);
        BitConverter.GetBytes((ushort)substitute.Length).CopyTo(buffer, 10);
        BitConverter.GetBytes((ushort)(substitute.Length + 2)).CopyTo(buffer, 12);
        BitConverter.GetBytes((ushort)display.Length).CopyTo(buffer, 14);
        substitute.CopyTo(buffer, 16);
        display.CopyTo(buffer, 16 + substitute.Length + 2);
        if (!DeviceIoControl(handle, 0x000900A4, buffer, buffer.Length, IntPtr.Zero, 0, out _, IntPtr.Zero))
            throw new IOException($"Junction fixture creation failed: {Marshal.GetLastWin32Error()}");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[] input, int inputLength,
        IntPtr output, int outputLength, out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string fileName, string existingFileName, IntPtr securityAttributes);

    private AssistantModelDownloader Create(RecordingManager manager, Handler handler,
        Func<string, long>? available = null, Func<string, DriveType>? driveType = null, TimeSpan? inactivityTimeout = null) =>
        new(manager, Staging, handler, Small, available ?? (_ => long.MaxValue),
            driveType ?? (_ => DriveType.Fixed), inactivityTimeout);

    private void AssertClean()
    {
        if (Directory.Exists(Staging))
        {
            Assert.Empty(Directory.GetDirectories(Staging));
            Assert.Empty(Directory.GetFiles(Staging, "*.gguf", SearchOption.AllDirectories));
        }
    }

    private static HttpResponseMessage Response(byte[] bytes) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    private static HttpResponseMessage Response(Stream stream) =>
        new(HttpStatusCode.OK) { Content = new StreamContent(stream) };

    private static HttpResponseMessage Redirect(string target)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.Location = new Uri(target);
        return response;
    }

    private sealed record RequestRecord(Uri Uri, string Encoding, string? Authorization, string? Cookie);

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public List<RequestRecord> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new(request.RequestUri!, string.Join(",", request.Headers.AcceptEncoding),
                request.Headers.Authorization?.ToString(), request.Headers.TryGetValues("Cookie", out var cookies) ? string.Join(",", cookies) : null));
            return send(request, cancellationToken);
        }
    }

    private sealed class RecordingManager : IAssistantModelManager
    {
        public int Imports { get; private set; }
        public byte[]? Imported { get; private set; }
        public string SourcePath { get; private set; } = "";
        public string ActiveModel { get; private set; } = "old-model";
        public bool FailImport { get; init; }
        public int ProgressReports { get; init; }
        public bool LockSourceOnImport { get; init; }
        public Action? BeforeImport { get; init; }
        public bool BlockFirstImport { get; init; }
        public TaskCompletionSource ImportStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public FileStream? SourceLock { get; private set; }
        public async Task ImportAsync(string sourcePath, IProgress<string>? progress, CancellationToken cancellationToken)
        {
            Imports++;
            BeforeImport?.Invoke();
            ImportStarted.TrySetResult();
            if (BlockFirstImport && Imports == 1) await Task.Delay(Timeout.Infinite, cancellationToken);
            SourcePath = sourcePath;
            if (FailImport) throw new IOException("simulated import failure");
            for (var i = 0; i < ProgressReports; i++)
                progress?.Report($"secret signed URL 正在复制：{i * 100 / ProgressReports}%");
            Imported = await File.ReadAllBytesAsync(sourcePath, cancellationToken);
            ActiveModel = "new-model";
            if (LockSourceOnImport) SourceLock = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        public Task<AssistantModelStatus> GetStatusAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new AssistantModelStatus(true, ActiveModel, 0, null));
        public Task RemoveAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class InlineProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }

    private sealed class StalledStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ProbeStream(byte[] bytes, bool failAfterFirstRead = false) : Stream
    {
        private int position;
        public int Reads { get; private set; }
        public int MaximumRequested { get; private set; }
        public bool Disposed { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => position; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Reads++;
            MaximumRequested = Math.Max(MaximumRequested, buffer.Length);
            if (failAfterFirstRead && Reads > 1) throw new IOException("network stream disconnected");
            var count = Math.Min(buffer.Length, Math.Min(64, bytes.Length - position));
            bytes.AsMemory(position, count).CopyTo(buffer);
            position += count;
            return ValueTask.FromResult(count);
        }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }
}
