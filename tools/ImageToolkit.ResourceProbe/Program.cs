using System.Diagnostics;
using System.Text.Json;
using ImageMagick;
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

if (args is not ["run", var source, var outputDirectory, var reportPath, var formatText, var repeatText])
    throw new ArgumentException("generate <new-directory> | run <source> <new-output-directory> <new-report.json> <Jpeg|Webp|Png> <repeat-count>");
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
        Enabled = true, TargetBytes = 8 * 1024 * 1024, AllowAutomaticResize = false
    }
};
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
        var timer = Stopwatch.StartNew();
        var result = await pipeline.ProcessAsync(source, request, CancellationToken.None);
        if (result.Status is not (ImageProcessingStatus.Completed or ImageProcessingStatus.Unmet))
            throw new InvalidDataException($"Resource probe failed: {result.Status}: {result.Message}");
        if (result.OutputPath is { } target)
        {
            using var image = new MagickImage(target);
            if (image.Width == 0 || image.Height == 0 || new FileInfo(target).Length > request.Compression.TargetBytes)
                throw new InvalidDataException("Output violates the processing contract.");
        }
        timer.Stop();
        process.Refresh();
        samples.Add(new
        {
            Iteration = index + 1, Status = result.Status.ToString(),
            result.OutputSizeBytes, result.FinalSize, result.Quality,
            Milliseconds = timer.Elapsed.TotalMilliseconds,
            process.WorkingSet64, process.PrivateMemorySize64, ManagedBytes = GC.GetTotalMemory(false)
        });
    }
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
    Format = format.ToString(), SampledPeakPrivateBytes = sampledPeakPrivate,
    process.PeakWorkingSet64, Samples = samples
}, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine(reportPath);
