using ImageToolkit.Application.Processing;
using ImageToolkit.Domain.Enums;
using ImageToolkit.Domain.Interfaces;
using ImageToolkit.Domain.Models;
using ImageToolkit.Domain.Options;
using ImageToolkit.Infrastructure.Files;

namespace ImageToolkit.Infrastructure.Tests;

public sealed class ImageProcessingPipelineTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "ImageToolkitTests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Processor_failure_does_not_delete_an_unowned_empty_output()
    {
        Directory.CreateDirectory(_directory);
        var target = Path.Combine(_directory, "user-empty.png");
        await File.WriteAllBytesAsync(target, []);
        var pipeline = new ImageProcessingPipeline(
            new ProcessingRequestValidator(),
            new ExistingPathResolver(target),
            new DelegateProcessor((_, _, _, _) => throw new IOException("read failed")));

        var result = await pipeline.ProcessAsync(
            Path.Combine(_directory, "source.jpg"), ProcessingRequest.Default, CancellationToken.None);

        Assert.Equal(ImageProcessingStatus.Failed, result.Status);
        Assert.True(File.Exists(target));
        Assert.Equal(0, new FileInfo(target).Length);
    }

    [Fact]
    public async Task Already_cancelled_request_does_not_reserve_or_start_processing()
    {
        Directory.CreateDirectory(_directory);
        var started = false;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var pipeline = new ImageProcessingPipeline(
            new ProcessingRequestValidator(),
            new OutputPathResolver(),
            new DelegateProcessor((source, _, _, _) =>
            {
                started = true;
                return Task.FromResult(ImageProcessingResult.Completed(source, "out", 1));
            }));

        var result = await pipeline.ProcessAsync(
            Path.Combine(_directory, "source.jpg"), ProcessingRequest.Default, cancellation.Token);

        Assert.Equal(ImageProcessingStatus.Cancelled, result.Status);
        Assert.False(started);
        Assert.Empty(Directory.EnumerateFiles(_directory));
    }

    [Fact]
    public async Task Returned_failure_releases_reservation_without_leaving_an_empty_output()
    {
        Directory.CreateDirectory(_directory);
        var pipeline = new ImageProcessingPipeline(
            new ProcessingRequestValidator(),
            new OutputPathResolver(),
            new DelegateProcessor((source, _, _, _) => Task.FromResult(
                ImageProcessingResult.Failed(source, "failed", "failed"))));

        var result = await pipeline.ProcessAsync(
            Path.Combine(_directory, "source.jpg"), ProcessingRequest.Default, CancellationToken.None);

        Assert.Equal(ImageProcessingStatus.Failed, result.Status);
        Assert.Empty(Directory.EnumerateFiles(_directory));
    }

    [Fact]
    public async Task Failed_writer_outer_cleanup_does_not_release_a_new_reservation_for_the_same_path()
    {
        Directory.CreateDirectory(_directory);
        var source = Path.Combine(_directory, "source.jpg");
        var request = ProcessingRequest.Default;
        var resolver = new OutputPathResolver();
        var writer = new AtomicFileWriter();
        string? firstPath = null;
        string? nextPath = null;
        var pipeline = new ImageProcessingPipeline(
            new ProcessingRequestValidator(),
            resolver,
            new DelegateProcessor(async (_, output, _, ct) =>
            {
                firstPath = output;
                await writer.WriteNewAsync(output,
                    stream => stream.WriteAsync(new byte[] { 1 }, ct).AsTask(),
                    _ => Task.FromResult(false), ct);
                throw new InvalidOperationException("Validation must fail.");
            }),
            new DelegateArchiver(() =>
            {
                nextPath = resolver.Resolve(source, request.Output, ".jpg");
                Assert.Equal(firstPath, nextPath);
            }));

        var result = await pipeline.ProcessAsync(source, request, CancellationToken.None);

        Assert.Equal(ImageProcessingStatus.Failed, result.Status);
        Assert.NotNull(nextPath);
        Assert.True(File.Exists(nextPath + ".imagetoolkit-reservation"));
        var thirdPath = resolver.Resolve(source, request.Output, ".jpg");
        Assert.NotEqual(nextPath, thirdPath);
        resolver.ReleaseReservation(nextPath);
        resolver.ReleaseReservation(thirdPath);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            foreach (var marker in Directory.EnumerateFiles(_directory, "*.imagetoolkit-reservation"))
            {
                new OutputPathResolver().ReleaseReservation(
                    marker[..^".imagetoolkit-reservation".Length]);
            }

            Directory.Delete(_directory, true);
        }
    }

    private sealed class ExistingPathResolver(string path) : IOutputPathResolver
    {
        public string Resolve(string sourcePath, OutputOptions options, string outputExtension) => path;
    }

    private sealed class DelegateArchiver(Action archive) : IFailedItemArchiver
    {
        public Task ArchiveAsync(ImageImportEntry entry, ImageProcessingResult result, CancellationToken ct)
        {
            archive();
            return Task.CompletedTask;
        }
    }

    private sealed class DelegateProcessor(
        Func<string, string, ProcessingRequest, CancellationToken, Task<ImageProcessingResult>> process)
        : IImageProcessor
    {
        public Task<ImageProcessingResult> ProcessAsync(
            string sourcePath,
            string outputPath,
            ProcessingRequest request,
            CancellationToken cancellationToken) =>
            process(sourcePath, outputPath, request, cancellationToken);
    }
}
