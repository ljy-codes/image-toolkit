using System.Diagnostics;
using System.Text.Json;
using System.Collections.Concurrent;
using ImageMagick;
using ImageToolkit.Application.Batch;
using ImageToolkit.Application.Processing;
using ImageToolkit.Domain.Enums;
using ImageToolkit.Domain.Models;
using ImageToolkit.Domain.Options;
using ImageToolkit.Infrastructure.Files;
using ImageToolkit.Infrastructure.Imaging;

if (args is ["generate", var directory])
{
    Directory.CreateDirectory(directory);
    foreach (var (width, height) in new[] { (1000, 1000), (4000, 3000), (6000, 4000), (8000, 6000) })
    {
        // Identical, high entropy inputs for both builds; allocate one scanline.
        var path = Path.Combine(directory, $"{width}x{height}.bmp");
        using var writer = new BinaryWriter(new FileStream(path, FileMode.CreateNew));
        var stride = (width * 3 + 3) & ~3;
        writer.Write((ushort)0x4d42);
        writer.Write(54 + stride * height);
        writer.Write(0);
        writer.Write(54);
        writer.Write(40);
        writer.Write(width);
        writer.Write(height);
        writer.Write((ushort)1);
        writer.Write((ushort)24);
        writer.Write(0);
        writer.Write(stride * height);
        writer.Write(new byte[16]);
        var random = new Random(20261126);
        var row = new byte[stride];
        for (var y = 0; y < height; y++)
        {
            random.NextBytes(row);
            writer.Write(row);
        }
    }
    return;
}

if (args is ["preview", var previewSource, var previewReport, var previewRepeats])
{
    if (new FileInfo(previewSource).Length > 314572800 || File.Exists(previewReport))
        throw new InvalidDataException("Preview input must be <=300 MiB and report must be new.");
    var count = int.Parse(previewRepeats);
    if (count is < 1 or > 10) throw new ArgumentOutOfRangeException(nameof(previewRepeats));
#if !BASELINE_TOOLKIT
    ImageResourceBudgetConfigurator.Apply(ImageResourceBudget.Default);
#endif
    using var previewProcess = Process.GetCurrentProcess();
    using var stopPreviewSampling = new CancellationTokenSource();
    long previewPeakPrivate = 0;
    var previewSamples = new List<object>();
    var previewSampler = Task.Run(async () =>
    {
        try
        {
            while (true)
            {
                previewProcess.Refresh();
                previewPeakPrivate = Math.Max(previewPeakPrivate, previewProcess.PrivateMemorySize64);
                await Task.Delay(20, stopPreviewSampling.Token);
            }
        }
        catch (OperationCanceledException) when (stopPreviewSampling.IsCancellationRequested) { }
    });
    try
    {
        for (var index = 0; index < count; index++)
        {
            var timer = Stopwatch.StartNew();
            var preview = await new MagickPreviewRenderer().RenderAsync(
                previewSource, ProcessingRequest.Default, 1400, 1000, CancellationToken.None);
            using (var decoded = new MagickImage(preview.Bytes))
            {
                if (decoded.Width > 1400 || decoded.Height > 1000 ||
                    decoded.Width != preview.Size.Width || decoded.Height != preview.Size.Height)
                    throw new InvalidDataException("Preview exceeds its pixel budget.");
            }
            timer.Stop();
            await Task.Delay(200);
            previewProcess.Refresh();
            previewSamples.Add(new { Iteration = index + 1, preview.Size,
                Milliseconds = timer.Elapsed.TotalMilliseconds,
                previewProcess.PrivateMemorySize64, ManagedBytes = GC.GetTotalMemory(false) });
        }
        await Task.Delay(1000);
    }
    finally
    {
        stopPreviewSampling.Cancel();
        await previewSampler;
    }
    previewProcess.Refresh();
    await File.WriteAllTextAsync(previewReport, JsonSerializer.Serialize(new
    {
        Source = Path.GetFileName(previewSource), SampledPeakPrivateBytes = previewPeakPrivate,
        previewProcess.PeakWorkingSet64, FinalPrivateBytes = previewProcess.PrivateMemorySize64,
        Samples = previewSamples
    }, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine(previewReport);
    return;
}

if (args.Length < 6 || args[0] != "run")
    throw new ArgumentException("generate <new-directory> | run <source> <new-output-directory> <new-report.json> <Jpeg|Webp|Png> <repeat-count> [--workers 1|2|4] [--auto-resize] [--quantize] [--target-bytes n] [--cooldown-ms n] [--cancel-after-ms n]");
var source = args[1];
var outputDirectory = args[2];
var reportPath = args[3];
var formatText = args[4];
var repeatText = args[5];
var workers = 1;
var automaticResize = false;
var quantize = false;
long targetBytes = 8 * 1024 * 1024;
var cooldownMs = 200;
int? cancelAfterMs = null;
for (var argument = 6; argument < args.Length; argument++)
{
    switch (args[argument])
    {
        case "--auto-resize": automaticResize = true; break;
        case "--quantize": quantize = true; break;
        case "--workers": workers = int.Parse(args[++argument]); break;
        case "--target-bytes": targetBytes = long.Parse(args[++argument]); break;
        case "--cooldown-ms": cooldownMs = int.Parse(args[++argument]); break;
        case "--cancel-after-ms": cancelAfterMs = int.Parse(args[++argument]); break;
        default: throw new ArgumentException($"Unknown argument: {args[argument]}");
    }
}
if (workers is not (1 or 2 or 4) || targetBytes <= 0 ||
    cooldownMs is < 0 or > 5000 || cancelAfterMs is <= 0 or > 60000)
    throw new ArgumentOutOfRangeException(nameof(args));
if (new FileInfo(source).Length > 300L * 1024 * 1024)
    throw new InvalidDataException("Resource inputs must not exceed 300 MB.");
if (Directory.Exists(outputDirectory) || File.Exists(reportPath))
    throw new IOException("Output directory and report must be new.");
Directory.CreateDirectory(outputDirectory);
#if !BASELINE_TOOLKIT
ImageResourceBudgetConfigurator.Apply(ImageResourceBudget.Default);
#endif
var format = Enum.Parse<OutputImageFormat>(formatText, ignoreCase: true);
var repeats = int.Parse(repeatText);
if (repeats is < 1 or > 10) throw new ArgumentOutOfRangeException(nameof(repeats));
var pipeline = new ImageProcessingPipeline(
    new ProcessingRequestValidator(), new OutputPathResolver(),
    new MagickImageProcessor(new AtomicFileWriter()));
var request = ProcessingRequest.Default with
{
    Output = ProcessingRequest.Default.Output with
    {
        Format = format, Mode = OutputMode.SpecificDirectory, DirectoryPath = outputDirectory
    },
    Compression = ProcessingRequest.Default.Compression with
    {
        Enabled = true, TargetBytes = targetBytes, AllowAutomaticResize = automaticResize,
        AllowPngQuantization = quantize
    }
};
var metadata = await new MagickImageMetadataReader().ReadAsync(source, CancellationToken.None);
using var process = Process.GetCurrentProcess();
var samples = new List<object>();
long sampledPeakPrivate = 0;
using var stopSampling = new CancellationTokenSource();
var sampler = Task.Run(async () =>
{
    try
    {
        while (true)
        {
            process.Refresh();
            sampledPeakPrivate = Math.Max(sampledPeakPrivate, process.PrivateMemorySize64);
            await Task.Delay(20, stopSampling.Token);
        }
    }
    catch (OperationCanceledException) when (stopSampling.IsCancellationRequested) { }
});
try
{
    for (var index = 0; index < repeats; index++)
    {
        var results = new ConcurrentBag<ImageProcessingResult>();
        var active = 0;
        var peakActive = 0;
        var coordinator = new BatchTaskCoordinator(async (item, snapshot, token) =>
        {
            var count = Interlocked.Increment(ref active);
            int previous;
            do
            {
                previous = Volatile.Read(ref peakActive);
                if (count <= previous) break;
            } while (Interlocked.CompareExchange(ref peakActive, count, previous) != previous);
            try
            {
                var result = await pipeline.ProcessAsync(item.SourcePath, snapshot, token);
                results.Add(result);
                return result;
            }
            finally { Interlocked.Decrement(ref active); }
        });
        using var cancellation = new CancellationTokenSource();
        if (cancelAfterMs is { } cancelMs) cancellation.CancelAfter(cancelMs);
        var timer = Stopwatch.StartNew();
        var summary = await coordinator.RunAsync(
            Enumerable.Range(0, workers).Select(_ => BatchItem.Waiting(source)).ToArray(),
            request, workers, null, cancellation.Token, metadata.PixelSize);
        if (summary.Failed != 0)
            throw new InvalidDataException("Batch coordinator reported a failed processing item.");
        foreach (var result in results)
        {
            if (result.Status is not (ImageProcessingStatus.Completed or ImageProcessingStatus.Unmet or ImageProcessingStatus.Cancelled))
                throw new InvalidDataException($"Resource probe failed: {result.Status}: {result.Message}");
            if (result.Status == ImageProcessingStatus.Unmet && result.OutputPath is not null)
                throw new InvalidDataException("Unmet must not produce an output.");
            if (result.OutputPath is { } target)
            {
                if (new FileInfo(target).Length > 300L * 1024 * 1024)
                    throw new InvalidDataException("Refusing to decode an oversized output.");
                using var image = new MagickImage(target);
                if (result.FinalSize is not { } size ||
                    image.Width != size.Width || image.Height != size.Height ||
                    new FileInfo(target).Length > request.Compression.TargetBytes)
                    throw new InvalidDataException("Output violates the processing contract.");
            }
        }
        timer.Stop();
        process.Refresh();
        var endPrivate = process.PrivateMemorySize64;
        var endWorking = process.WorkingSet64;
        await Task.Delay(cooldownMs);
        process.Refresh();
        samples.Add(new
        {
            Iteration = index + 1, RequestedWorkers = workers,
            coordinator.EffectiveWorkerCount, PeakActiveWorkers = peakActive,
            Summary = summary,
            Results = results.Select(result => new
            {
                Status = result.Status.ToString(), result.OutputSizeBytes,
                result.FinalSize, result.Quality, result.UsedAutomaticResize, result.UsedPngQuantization
            }).ToArray(),
            Milliseconds = timer.Elapsed.TotalMilliseconds,
            WorkingSetBytes = endWorking, PrivateBytes = endPrivate,
            CooldownPrivateBytes = process.PrivateMemorySize64,
            ManagedBytes = GC.GetTotalMemory(false)
        });
    }
    await Task.Delay(1000);
}
finally
{
    stopSampling.Cancel();
    await sampler;
}
process.Refresh();
await File.WriteAllTextAsync(reportPath, JsonSerializer.Serialize(new
{
    Source = Path.GetFileName(source), SourceBytes = new FileInfo(source).Length,
    RequestedWorkers = workers, AutomaticResize = automaticResize, Quantization = quantize,
    TargetBytes = targetBytes, CooldownMs = cooldownMs, CancelAfterMs = cancelAfterMs,
    Format = format.ToString(), SampledPeakPrivateBytes = sampledPeakPrivate,
    process.PeakWorkingSet64, FinalPrivateBytes = process.PrivateMemorySize64, Samples = samples
}, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine(reportPath);
