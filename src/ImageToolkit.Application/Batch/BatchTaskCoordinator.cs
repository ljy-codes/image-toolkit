using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using ImageToolkit.Domain.Enums;
using ImageToolkit.Domain.Models;
using ImageToolkit.Domain.Options;

namespace ImageToolkit.Application.Batch;

public sealed class BatchTaskCoordinator
{
    private readonly Func<
        BatchItem,
        ProcessingRequest,
        CancellationToken,
        Task<ImageProcessingResult>> _process;
    private readonly AsyncPauseGate _pauseGate = new();
    private readonly Func<long>? _availableMemoryBytes;
    private ChannelReader<BatchItem>? _activeReader;
    private int _isRunning;
    private BatchRunState _state = BatchRunState.Idle;

    public BatchTaskCoordinator(
        Func<
            BatchItem,
            ProcessingRequest,
            CancellationToken,
            Task<ImageProcessingResult>> process,
        Func<long>? availableMemoryBytes = null)
    {
        _process = process ?? throw new ArgumentNullException(nameof(process));
        _availableMemoryBytes = availableMemoryBytes;
    }

    public BatchRunState State => _state;
    public int QueueCapacity { get; private set; }
    public int QueueLength => Volatile.Read(ref _activeReader)?.Count ?? 0;
    public int EffectiveWorkerCount { get; private set; }

    public void Pause()
    {
        if (Volatile.Read(ref _isRunning) == 0)
        {
            return;
        }

        _pauseGate.Pause();
        _state = BatchRunState.Paused;
    }

    public void Resume()
    {
        _pauseGate.Resume();
        if (Volatile.Read(ref _isRunning) != 0)
        {
            _state = BatchRunState.Running;
        }
    }

    public async Task<BatchSummary> RunAsync(
        IEnumerable<BatchItem> items,
        ProcessingRequest request,
        int workerCount,
        IProgress<BatchItem>? progress,
        CancellationToken cancellationToken,
        PixelSize? maximumPixelSize = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(request);
        var requestedWorkers = ResolveWorkerCount(workerCount);

        if (Interlocked.CompareExchange(ref _isRunning, 1, 0) != 0)
        {
            throw new InvalidOperationException("已有批处理任务正在运行。");
        }

        try
        {
            var requestSnapshot = CloneRequest(request);
            var concurrency = requestSnapshot.AiBackgroundRemoval.Mode == BackgroundRemovalMode.Disabled
                ? LimitWorkersByMemory(requestedWorkers, maximumPixelSize, requestSnapshot)
                : 1;
            EffectiveWorkerCount = concurrency;
            QueueCapacity = Math.Max(4, concurrency * 2);
            var counts = new ResultCounts();
            var knownTotal = items is IReadOnlyCollection<BatchItem> collection
                ? collection.Count
                : items.TryGetNonEnumeratedCount(out var count) ? count : (int?)null;
            var enumerated = 0;
            var enumerationCompleted = false;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _pauseGate.Resume();
            _state = BatchRunState.Running;
            var channel = Channel.CreateBounded<BatchItem>(
                new BoundedChannelOptions(QueueCapacity)
                {
                    SingleWriter = true,
                    SingleReader = concurrency == 1,
                    FullMode = BoundedChannelFullMode.Wait
                });
            Volatile.Write(ref _activeReader, channel.Reader);
            var workers = Enumerable
                .Range(0, concurrency)
                .Select(_ => Task.Run(async () =>
                {
                    try
                    {
                        await RunWorkerAsync(
                            channel.Reader, requestSnapshot, counts, progress, stop.Token)
                            .ConfigureAwait(false);
                    }
                    catch
                    {
                        // A failing consumer must unblock a producer waiting on a full channel.
                        stop.Cancel();
                        throw;
                    }
                }))
                .ToArray();

            Exception? producerError = null;
            try
            {
                using var enumerator = items.GetEnumerator();
                while (!stop.IsCancellationRequested)
                {
                    if (!enumerator.MoveNext())
                    {
                        enumerationCompleted = true;
                        break;
                    }

                    var item = enumerator.Current;
                    enumerated++;
                    try
                    {
                        await channel.Writer.WriteAsync(item, stop.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested)
                    {
                        ReportCancelled(item, counts, progress);
                        break;
                    }
                }
            }
            catch (Exception exception)
            {
                producerError = exception;
                stop.Cancel();
            }
            finally
            {
                channel.Writer.TryComplete();
            }

            await Task.WhenAll(workers).ConfigureAwait(false);
            if (producerError is not null)
            {
                ExceptionDispatchInfo.Capture(producerError).Throw();
            }

            if (cancellationToken.IsCancellationRequested)
            {
                while (channel.Reader.TryRead(out var item))
                {
                    ReportCancelled(item, counts, progress);
                }

                // Indexed inputs can retain per-item cancellation reports without resuming
                // a lazy producer after cancellation.
                if (items is IReadOnlyList<BatchItem> list)
                {
                    for (var index = enumerated; index < list.Count; index++)
                    {
                        ReportCancelled(list[index], counts, progress);
                    }
                }
            }

            var summary = BuildSummary(knownTotal ?? enumerated, counts, cancellationToken) with
            {
                Enumerated = enumerated,
                IsTotalKnown = knownTotal.HasValue || enumerationCompleted
            };
            _state = summary.State;
            Trace.WriteLine(
                $"batch.completed workers={concurrency} queue.capacity={QueueCapacity} " +
                $"queue.length={QueueLength} total={summary.Total} enumerated={summary.Enumerated} " +
                $"total.known={summary.IsTotalKnown} state={summary.State}");
            return summary;
        }
        finally
        {
            Volatile.Write(ref _activeReader, null);
            _pauseGate.Resume();
            Interlocked.Exchange(ref _isRunning, 0);
        }
    }

    private async Task RunWorkerAsync(
        ChannelReader<BatchItem> reader,
        ProcessingRequest request,
        ResultCounts counts,
        IProgress<BatchItem>? progress,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                await _pauseGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    return;
                }

                await _pauseGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (!reader.TryRead(out var item))
            {
                continue;
            }

            ImageProcessingResult result;
            var started = Stopwatch.GetTimestamp();
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(item with { Status = BatchItemStatus.Processing });
                cancellationToken.ThrowIfCancellationRequested();
                result = await _process(item, request, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                result = ImageProcessingResult.Cancelled(item.SourcePath);
            }
            catch (Exception exception)
            {
                result = ImageProcessingResult.Failed(
                    item.SourcePath,
                    "processing.unexpected",
                    exception.Message);
            }

            counts.Add(result.Status);
            progress?.Report(ToBatchItem(item.SourcePath, result));
            Trace.WriteLine(
                $"batch.item stage=processing duration.ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} " +
                $"queue.length={reader.Count} status={result.Status}");
        }
    }

    private static BatchSummary BuildSummary(
        int total,
        ResultCounts counts,
        CancellationToken cancellationToken)
    {
        var completed = counts.Completed;
        var unmet = counts.Unmet;
        var failed = counts.Failed;
        var cancelled = Math.Max(0, total - completed - unmet - failed);

        var state = cancellationToken.IsCancellationRequested || cancelled > 0
            ? BatchRunState.Cancelled
            : failed > 0 || unmet > 0
                ? BatchRunState.CompletedWithIssues
                : BatchRunState.Completed;

        return new BatchSummary(state, total, completed, unmet, failed, cancelled);
    }

    private static void ReportCancelled(
        BatchItem item, ResultCounts counts, IProgress<BatchItem>? progress)
    {
        counts.Add(ImageProcessingStatus.Cancelled);
        progress?.Report(ToBatchItem(item.SourcePath, ImageProcessingResult.Cancelled(item.SourcePath)));
    }

    private sealed class ResultCounts
    {
        public int Completed;
        public int Unmet;
        public int Failed;

        public void Add(ImageProcessingStatus status)
        {
            switch (status)
            {
                case ImageProcessingStatus.Completed:
                    Interlocked.Increment(ref Completed);
                    break;
                case ImageProcessingStatus.Unmet:
                    Interlocked.Increment(ref Unmet);
                    break;
                case ImageProcessingStatus.Failed:
                    Interlocked.Increment(ref Failed);
                    break;
            }
        }
    }

    private static BatchItem ToBatchItem(
        string sourcePath,
        ImageProcessingResult result)
    {
        var status = result.Status switch
        {
            ImageProcessingStatus.Completed => BatchItemStatus.Completed,
            ImageProcessingStatus.Unmet => BatchItemStatus.Unmet,
            ImageProcessingStatus.Failed => BatchItemStatus.Failed,
            _ => BatchItemStatus.Cancelled
        };

        return new BatchItem(sourcePath, status, result);
    }

    private static int ResolveWorkerCount(int workerCount) =>
        workerCount switch
        {
            0 => Math.Clamp(Environment.ProcessorCount / 2, 1, 2),
            1 or 2 or 4 => workerCount,
            _ => throw new ArgumentOutOfRangeException(
                nameof(workerCount),
                "并发数只能是自动、1、2 或 4。")
        };

    private int LimitWorkersByMemory(
        int requestedWorkers, PixelSize? maximumPixelSize, ProcessingRequest request)
    {
        // The largest-area entry does not bound every image's aspect ratio.
        // Padding and single-axis upscaling therefore need a conservative limit.
        if (request.AspectRatio.Mode == AspectRatioMode.Canvas ||
            request.Resize is { Enabled: true, AllowUpscale: true } upscale &&
            (upscale.Width is null || upscale.Height is null))
        {
            return 1;
        }

        var pixels = maximumPixelSize is { Width: > 0, Height: > 0 } size
            ? (long)size.Width * size.Height
            : ImageResourceBudget.Default.MaxPixels;
        if (request.Resize is { Enabled: true, Width: > 0, Height: > 0 } resize)
        {
            pixels = Math.Max(pixels, (long)resize.Width.Value * resize.Height.Value);
        }

        // A fixed working budget, not a measurement of currently free memory. The GC's
        // TotalAvailableMemoryBytes is a runtime limit and must not increase concurrency.
        // An explicitly supplied provider may only lower this conservative ceiling.
        const long maximumWorkingBudget = 1024L * 1024 * 1024;
        const long overhead = 64L * 1024 * 1024;
        var bytesPerItem = pixels > (long.MaxValue - overhead) / 32
            ? long.MaxValue
            : pixels * 32 + overhead;
        var budget = maximumWorkingBudget;
        if (_availableMemoryBytes is not null)
        {
            try
            {
                budget = Math.Min(budget, Math.Max(0, _availableMemoryBytes()) / 4);
            }
            catch (Exception exception)
            {
                Trace.WriteLine($"batch.memory-budget.unavailable: {exception}");
                return 1;
            }
        }

        return (int)Math.Clamp(budget / bytesPerItem, 1, requestedWorkers);
    }

    private static ProcessingRequest CloneRequest(ProcessingRequest request) =>
        request with
        {
            Compression = request.Compression with { },
            Resize = request.Resize with { },
            AspectRatio = request.AspectRatio with { },
            AiBackgroundRemoval = request.AiBackgroundRemoval with { },
            Background = request.Background with { },
            Metadata = request.Metadata with { },
            Output = request.Output with { }
        };
}
