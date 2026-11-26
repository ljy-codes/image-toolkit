using System.Text.Json;
using ImageToolkit.Application.Batch;
using ImageToolkit.Domain.Enums;
using ImageToolkit.Domain.Models;

namespace ImageToolkit.Application.Tests;

public sealed class BatchTaskCoordinatorTests
{
    [Theory]
    [InlineData(1, 4)]
    [InlineData(2, 4)]
    [InlineData(4, 8)]
    public async Task Producer_waits_when_workers_and_bounded_queue_are_full(
        int workers,
        int capacity)
    {
        var enumerated = 0;
        var started = 0;
        var allWorkersStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        IEnumerable<BatchItem> Items()
        {
            for (var index = 0; index < 100; index++)
            {
                Interlocked.Increment(ref enumerated);
                yield return BatchItem.Waiting($"{index}.jpg");
            }
        }

        var coordinator = new BatchTaskCoordinator(async (item, _, _) =>
        {
            if (Interlocked.Increment(ref started) == workers)
            {
                allWorkersStarted.TrySetResult();
            }

            await release.Task;
            return ImageProcessingResult.Completed(item.SourcePath, item.SourcePath + ".out", 1);
        }, () => 64L * 1024 * 1024 * 1024);
        var run = coordinator.RunAsync(
            Items(), ProcessingRequest.Default, workers, null, CancellationToken.None,
            new PixelSize(2000, 2000));
        try
        {
            await allWorkersStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(100);
            // One item may already have been pulled from the enumerable by the waiting producer.
            Assert.InRange(Volatile.Read(ref enumerated), workers, workers + capacity + 1);
            Assert.Equal(capacity, coordinator.QueueCapacity);
            Assert.Equal(capacity, coordinator.QueueLength);
        }
        finally
        {
            release.TrySetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task Cancellation_stops_lazy_production_and_never_starts_another_item()
    {
        using var cancellation = new CancellationTokenSource();
        var enumerated = 0;
        var started = 0;
        IEnumerable<BatchItem> Items()
        {
            for (var index = 0; index < 100; index++)
            {
                Interlocked.Increment(ref enumerated);
                yield return BatchItem.Waiting($"{index}.jpg");
            }
        }

        var coordinator = new BatchTaskCoordinator((item, _, _) =>
        {
            Interlocked.Increment(ref started);
            cancellation.Cancel();
            return Task.FromResult(ImageProcessingResult.Cancelled(item.SourcePath));
        });

        var summary = await coordinator.RunAsync(
            Items(), ProcessingRequest.Default, 1, null, cancellation.Token)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, started);
        Assert.InRange(enumerated, 1, 6);
        Assert.Equal(BatchRunState.Cancelled, summary.State);
        Assert.Equal(summary.Total, summary.Cancelled);
        AssertEnumerationSummary(summary, enumerated, false);
    }

    [Fact]
    public async Task Fully_enumerated_lazy_input_has_a_known_total_even_when_cancelled_after_enumeration()
    {
        using var cancellation = new CancellationTokenSource();
        var enumerated = 0;
        IEnumerable<BatchItem> Items()
        {
            for (var index = 0; index < 3; index++)
            {
                enumerated++;
                yield return BatchItem.Waiting($"{index}.jpg");
            }
        }

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new BatchTaskCoordinator(async (item, _, _) =>
        {
            await release.Task;
            return ImageProcessingResult.Completed(item.SourcePath, "out", 1);
        });
        var run = coordinator.RunAsync(
            Items(), ProcessingRequest.Default, 1, null, cancellation.Token);
        Assert.Equal(3, enumerated); // All three entries fit in the bounded queue.
        cancellation.Cancel();
        release.TrySetResult();

        var summary = await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(3, summary.Total);
        AssertEnumerationSummary(summary, 3, true);
    }

    [Fact]
    public async Task Completed_lazy_input_reports_its_enumerated_total()
    {
        IEnumerable<BatchItem> Items()
        {
            yield return BatchItem.Waiting("1.jpg");
            yield return BatchItem.Waiting("2.jpg");
        }

        var coordinator = new BatchTaskCoordinator((item, _, _) =>
            Task.FromResult(ImageProcessingResult.Completed(item.SourcePath, "out", 1)));

        var summary = await coordinator.RunAsync(
            Items(), ProcessingRequest.Default, 1, null, CancellationToken.None);

        Assert.Equal(2, summary.Total);
        Assert.Equal(2, summary.Completed);
        AssertEnumerationSummary(summary, 2, true);
    }

    [Fact]
    public async Task Cancellation_before_lazy_enumeration_reports_zero_seen_and_unknown_total()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var enumerated = 0;
        IEnumerable<BatchItem> Items()
        {
            enumerated++;
            yield return BatchItem.Waiting("unseen.jpg");
        }

        var coordinator = new BatchTaskCoordinator((item, _, _) =>
            Task.FromResult(ImageProcessingResult.Completed(item.SourcePath, "out", 1)));

        var summary = await coordinator.RunAsync(
            Items(), ProcessingRequest.Default, 1, null, cancellation.Token);

        Assert.Equal(0, summary.Total);
        Assert.Equal(0, enumerated);
        Assert.Equal(BatchRunState.Cancelled, summary.State);
        AssertEnumerationSummary(summary, 0, false);
    }

    [Fact]
    public void Legacy_summary_constructor_keeps_a_known_total_by_default()
    {
        var summary = new BatchSummary(BatchRunState.Completed, 3, 3, 0, 0, 0);
        var (_, total, completed, _, _, _) = summary;

        Assert.Equal(3, total);
        Assert.Equal(3, completed);
        AssertEnumerationSummary(summary, 3, true);
    }

    [Theory]
    [InlineData(6000, 4000)]
    [InlineData(8000, 6000)]
    public async Task Large_images_remain_serial_even_when_memory_provider_reports_a_large_limit(
        int width, int height)
    {
        var started = 0;
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new BatchTaskCoordinator(async (item, _, _) =>
        {
            Interlocked.Increment(ref started);
            firstStarted.TrySetResult();
            await release.Task;
            return ImageProcessingResult.Completed(item.SourcePath, "out", 1);
        }, () => 64L * 1024 * 1024 * 1024);
        var run = coordinator.RunAsync(
            Enumerable.Range(0, 20).Select(index => BatchItem.Waiting($"{index}.jpg")),
            ProcessingRequest.Default, 4, null, CancellationToken.None, new PixelSize(width, height));
        try
        {
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(100);
            Assert.Equal(1, coordinator.EffectiveWorkerCount);
            Assert.Equal(1, Volatile.Read(ref started));
            Assert.Equal(4, coordinator.QueueCapacity);
        }
        finally
        {
            release.TrySetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task Unavailable_memory_provider_falls_back_to_serial_processing()
    {
        var coordinator = new BatchTaskCoordinator(
            (item, _, _) => Task.FromResult(ImageProcessingResult.Completed(item.SourcePath, "out", 1)),
            () => throw new InvalidOperationException("Memory information is unavailable."));

        var summary = await coordinator.RunAsync(
            [BatchItem.Waiting("1.jpg"), BatchItem.Waiting("2.jpg")],
            ProcessingRequest.Default, 4, null, CancellationToken.None, new PixelSize(2000, 2000));

        Assert.Equal(2, summary.Completed);
        Assert.Equal(1, coordinator.EffectiveWorkerCount);
    }

    [Fact]
    public async Task Invalid_worker_count_does_not_leave_coordinator_running()
    {
        var coordinator = new BatchTaskCoordinator((item, _, _) =>
            Task.FromResult(ImageProcessingResult.Completed(item.SourcePath, "out", 1)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            coordinator.RunAsync([], ProcessingRequest.Default, 3, null, CancellationToken.None));

        var summary = await coordinator.RunAsync(
            [BatchItem.Waiting("1.jpg")], ProcessingRequest.Default, 1, null, CancellationToken.None);

        Assert.Equal(1, summary.Completed);
    }

    [Theory]
    [InlineData(BackgroundRemovalMode.Automatic)]
    [InlineData(BackgroundRemovalMode.Portrait)]
    [InlineData(BackgroundRemovalMode.GeneralObject)]
    public async Task Ai_requests_serialize_entire_processing_before_decoding_the_next_image(
        BackgroundRemovalMode mode)
    {
        var started = 0;
        var firstStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new BatchTaskCoordinator(async (item, _, _) =>
        {
            Interlocked.Increment(ref started);
            firstStarted.TrySetResult();
            await release.Task;
            return ImageProcessingResult.Completed(item.SourcePath, "out", 1);
        });
        var request = ProcessingRequest.Default with
        {
            AiBackgroundRemoval = ProcessingRequest.Default.AiBackgroundRemoval with { Mode = mode }
        };

        var run = coordinator.RunAsync(
            Enumerable.Range(0, 20).Select(index => BatchItem.Waiting($"{index}.jpg")),
            request, 4, null, CancellationToken.None);
        try
        {
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(150);
            Assert.Equal(1, Volatile.Read(ref started));
        }
        finally
        {
            release.TrySetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Theory]
    [InlineData(2000, 2000, 4)]
    [InlineData(10000, 6000, 1)]
    [InlineData(int.MaxValue, int.MaxValue, 1)]
    public async Task Maximum_queue_pixel_size_limits_workers_using_available_memory(
        int width, int height, int expectedWorkers)
    {
        var started = 0;
        var firstStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new BatchTaskCoordinator(async (item, _, _) =>
        {
            Interlocked.Increment(ref started);
            firstStarted.TrySetResult();
            await release.Task;
            return ImageProcessingResult.Completed(item.SourcePath, "out", 1);
        }, () => 4L * 1024 * 1024 * 1024);
        var run = coordinator.RunAsync(
            Enumerable.Range(0, 20).Select(index => BatchItem.Waiting($"{index}.jpg")),
            ProcessingRequest.Default, 4, null, CancellationToken.None, new PixelSize(width, height));
        try
        {
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(150);
            Assert.Equal(expectedWorkers, Volatile.Read(ref started));
            Assert.Equal(expectedWorkers, coordinator.EffectiveWorkerCount);
            Assert.Equal(Math.Max(4, expectedWorkers * 2), coordinator.QueueCapacity);
        }
        finally
        {
            release.TrySetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Theory]
    [InlineData(AspectRatioMode.Canvas, null, null, false, 1)]
    [InlineData(AspectRatioMode.Canvas, 1000, 1000, false, 1)]
    [InlineData(AspectRatioMode.Original, 6000, null, true, 1)]
    [InlineData(AspectRatioMode.Original, null, 6000, true, 1)]
    [InlineData(AspectRatioMode.Crop, 6000, null, true, 1)]
    [InlineData(AspectRatioMode.Crop, null, 6000, true, 1)]
    [InlineData(AspectRatioMode.Original, null, null, false, 4)]
    [InlineData(AspectRatioMode.Crop, null, null, false, 4)]
    [InlineData(AspectRatioMode.Original, 1000, null, false, 4)]
    [InlineData(AspectRatioMode.Original, null, 1000, false, 4)]
    [InlineData(AspectRatioMode.Crop, 1000, null, false, 4)]
    [InlineData(AspectRatioMode.Crop, null, 1000, false, 4)]
    [InlineData(AspectRatioMode.Original, 1000, 1000, true, 4)]
    [InlineData(AspectRatioMode.Original, 6000, 6000, true, 1)]
    public async Task Geometry_requests_limit_workers_without_disabling_safe_parallelism(
        AspectRatioMode mode,
        int? width,
        int? height,
        bool allowUpscale,
        int expectedWorkers)
    {
        var started = 0;
        var expectedWorkersStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new BatchTaskCoordinator(async (item, _, _) =>
        {
            if (Interlocked.Increment(ref started) == expectedWorkers)
            {
                expectedWorkersStarted.TrySetResult();
            }

            await release.Task;
            return ImageProcessingResult.Completed(item.SourcePath, "out", 1);
        }, () => 4L * 1024 * 1024 * 1024);
        var request = ProcessingRequest.Default with
        {
            AspectRatio = ProcessingRequest.Default.AspectRatio with { Mode = mode },
            Resize = ProcessingRequest.Default.Resize with
            {
                Enabled = width is not null || height is not null,
                Width = width,
                Height = height,
                AllowUpscale = allowUpscale
            }
        };
        // The largest-area entry does not bound the other entries' aspect ratios.
        var items = Enumerable.Range(0, 20)
            .Select(index => BatchItem.Waiting($"{index}.jpg"))
            .ToArray();
        var run = coordinator.RunAsync(
            items, request, 4, null, CancellationToken.None, new PixelSize(2000, 2000));
        try
        {
            await expectedWorkersStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(expectedWorkers, coordinator.EffectiveWorkerCount);
            await Task.Delay(100);
            Assert.Equal(expectedWorkers, Volatile.Read(ref started));
            Assert.Equal(Math.Max(4, expectedWorkers * 2), coordinator.QueueCapacity);
        }
        finally
        {
            release.TrySetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.Equal(items.Length, (await run).Completed);
    }

    [Fact]
    public async Task Processing_does_not_run_on_calling_synchronization_context()
    {
        var callerContext = new SynchronizationContext();
        SynchronizationContext? observedContext = callerContext;
        var coordinator = new BatchTaskCoordinator((item, _, _) =>
        {
            observedContext = SynchronizationContext.Current;
            return Task.FromResult(
                ImageProcessingResult.Completed(
                    item.SourcePath,
                    item.SourcePath + ".out",
                    1));
        });

        var previousContext = SynchronizationContext.Current;
        Task<BatchSummary> run;
        try
        {
            SynchronizationContext.SetSynchronizationContext(callerContext);
            run = coordinator.RunAsync(
                [BatchItem.Waiting("1.jpg")],
                ProcessingRequest.Default,
                1,
                null,
                CancellationToken.None);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }

        await run;

        Assert.Null(observedContext);
    }

    [Fact]
    public async Task One_failure_does_not_stop_remaining_items()
    {
        var processed = new List<string>();
        var coordinator = new BatchTaskCoordinator(async (item, _, _) =>
        {
            processed.Add(item.SourcePath);
            await Task.Yield();
            return item.SourcePath.EndsWith("bad.jpg", StringComparison.OrdinalIgnoreCase)
                ? ImageProcessingResult.Failed(item.SourcePath, "read.failed", "读取失败")
                : ImageProcessingResult.Completed(item.SourcePath, item.SourcePath + ".out", 100);
        });

        var summary = await coordinator.RunAsync(
            [
                BatchItem.Waiting("good-1.jpg"),
                BatchItem.Waiting("bad.jpg"),
                BatchItem.Waiting("good-2.jpg")
            ],
            ProcessingRequest.Default,
            1,
            null,
            CancellationToken.None);

        Assert.Equal(3, processed.Count);
        Assert.Equal(2, summary.Completed);
        Assert.Equal(1, summary.Failed);
        Assert.Equal(BatchRunState.CompletedWithIssues, summary.State);
    }

    [Fact]
    public async Task Unmet_result_is_not_counted_as_failure()
    {
        var coordinator = new BatchTaskCoordinator((item, _, _) =>
            Task.FromResult(ImageProcessingResult.Unmet(
                item.SourcePath,
                500,
                new PixelSize(100, 100),
                "未达到目标大小。",
                new ProcessingDiagnostic(
                    "compression",
                    "未达到目标大小。",
                    null,
                    100,
                    500,
                    ["提高目标大小。"]))));

        var summary = await coordinator.RunAsync(
            [BatchItem.Waiting("image.png")],
            ProcessingRequest.Default,
            1,
            null,
            CancellationToken.None);

        Assert.Equal(1, summary.Unmet);
        Assert.Equal(0, summary.Failed);
    }

    [Fact]
    public async Task Pause_prevents_next_item_until_resume()
    {
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var coordinator = new BatchTaskCoordinator(async (item, _, _) =>
        {
            var number = Interlocked.Increment(ref started);
            if (number == 1)
            {
                firstStarted.SetResult();
                await releaseFirst.Task;
            }

            return ImageProcessingResult.Completed(item.SourcePath, item.SourcePath + ".out", 1);
        });

        var run = coordinator.RunAsync(
            [BatchItem.Waiting("1.jpg"), BatchItem.Waiting("2.jpg")],
            ProcessingRequest.Default,
            1,
            null,
            CancellationToken.None);

        await firstStarted.Task;
        coordinator.Pause();
        releaseFirst.SetResult();
        await Task.Delay(100);
        Assert.Equal(1, Volatile.Read(ref started));

        coordinator.Resume();
        await run;
        Assert.Equal(2, started);
    }

    [Fact]
    public async Task Cancellation_reports_each_unproduced_indexed_item_once()
    {
        using var cancellation = new CancellationTokenSource();
        var updates = new System.Collections.Concurrent.ConcurrentBag<BatchItem>();
        var coordinator = new BatchTaskCoordinator((item, _, _) =>
        {
            cancellation.Cancel();
            return Task.FromResult(ImageProcessingResult.Cancelled(item.SourcePath));
        });
        var items = Enumerable.Range(0, 1000).Select(index => BatchItem.Waiting($"{index}.jpg")).ToArray();

        var summary = await coordinator.RunAsync(
            items, ProcessingRequest.Default, 1,
            new InlineProgress<BatchItem>(updates.Add), cancellation.Token);

        var cancelled = updates.Where(item => item.Status == BatchItemStatus.Cancelled).ToArray();
        Assert.Equal(items.Length, summary.Total);
        Assert.Equal(items.Length, summary.Cancelled);
        Assert.Equal(items.Length, cancelled.Length);
        Assert.Equal(items.Length, cancelled.Select(item => item.SourcePath).Distinct().Count());
        var serialized = JsonSerializer.SerializeToElement(summary);
        Assert.True(serialized.TryGetProperty("IsTotalKnown", out var isTotalKnown));
        Assert.True(isTotalKnown.GetBoolean());
        Assert.True(serialized.TryGetProperty("Enumerated", out var enumerated));
        Assert.InRange(enumerated.GetInt32(), 1, 6);
    }

    [Fact]
    public async Task Cancellation_marks_queued_items_cancelled()
    {
        using var cancellation = new CancellationTokenSource();
        var coordinator = new BatchTaskCoordinator(async (item, _, token) =>
        {
            cancellation.Cancel();
            await Task.Delay(Timeout.Infinite, token);
            return ImageProcessingResult.Completed(item.SourcePath, item.SourcePath + ".out", 1);
        });

        var summary = await coordinator.RunAsync(
            [
                BatchItem.Waiting("1.jpg"),
                BatchItem.Waiting("2.jpg"),
                BatchItem.Waiting("3.jpg")
            ],
            ProcessingRequest.Default,
            1,
            null,
            cancellation.Token);

        Assert.Equal(3, summary.Cancelled);
        Assert.Equal(BatchRunState.Cancelled, summary.State);
    }

    [Fact]
    public async Task Reports_processing_and_cancelled_status_for_every_item()
    {
        using var cancellation = new CancellationTokenSource();
        var updates = new List<BatchItem>();
        var coordinator = new BatchTaskCoordinator(async (item, _, token) =>
        {
            cancellation.Cancel();
            await Task.Delay(Timeout.Infinite, token);
            return ImageProcessingResult.Completed(item.SourcePath, item.SourcePath + ".out", 1);
        });

        await coordinator.RunAsync(
            [BatchItem.Waiting("1.jpg"), BatchItem.Waiting("2.jpg")],
            ProcessingRequest.Default,
            1,
            new InlineProgress<BatchItem>(updates.Add),
            cancellation.Token);

        Assert.Contains(
            updates,
            item => item.SourcePath == "1.jpg" &&
                    item.Status == BatchItemStatus.Processing);
        Assert.Equal(
            ["1.jpg", "2.jpg"],
            updates
                .Where(item => item.Status == BatchItemStatus.Cancelled)
                .Select(item => item.SourcePath)
                .Order(StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Processing_uses_request_snapshot()
    {
        long observedTarget = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new BatchTaskCoordinator(async (item, request, _) =>
        {
            await release.Task;
            observedTarget = request.Compression.TargetBytes;
            return ImageProcessingResult.Completed(item.SourcePath, item.SourcePath + ".out", 1);
        });
        var draft = ProcessingRequest.Default;

        var run = coordinator.RunAsync(
            [BatchItem.Waiting("1.jpg")],
            draft,
            1,
            null,
            CancellationToken.None);
        draft = draft with
        {
            Compression = draft.Compression with { TargetBytes = 10 }
        };
        release.SetResult();
        await run;

        Assert.Equal(1_048_576, observedTarget);
        Assert.Equal(10, draft.Compression.TargetBytes);
    }

    [Fact]
    public async Task Rejects_second_run_while_active()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new BatchTaskCoordinator(async (item, _, _) =>
        {
            await release.Task;
            return ImageProcessingResult.Completed(item.SourcePath, item.SourcePath + ".out", 1);
        });
        var firstRun = coordinator.RunAsync(
            [BatchItem.Waiting("1.jpg")],
            ProcessingRequest.Default,
            1,
            null,
            CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.RunAsync(
                [BatchItem.Waiting("2.jpg")],
                ProcessingRequest.Default,
                1,
                null,
                CancellationToken.None));

        release.SetResult();
        await firstRun;
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private static void AssertEnumerationSummary(BatchSummary summary, int enumerated, bool isTotalKnown)
    {
        var serialized = JsonSerializer.SerializeToElement(summary);
        Assert.True(serialized.TryGetProperty("Enumerated", out var seen));
        Assert.Equal(enumerated, seen.GetInt32());
        Assert.True(serialized.TryGetProperty("IsTotalKnown", out var known));
        Assert.Equal(isTotalKnown, known.GetBoolean());
    }
}
