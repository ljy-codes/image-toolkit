using System.Diagnostics;
using System.IO;
using System.Text.Json;
using ImageMagick;
using ImageToolkit.Domain.Enums;
using ImageToolkit.Domain.Models;
using ImageToolkit.Domain.Options;
using ImageToolkit.Infrastructure.Files;
using ImageToolkit.Infrastructure.Imaging;

namespace ImageToolkit.App.Services;

internal static class InstallationSmokeTest
{
    public static async Task RunAsync(string directory)
    {
        var root = Path.GetFullPath(directory);
        if (Directory.Exists(root) || File.Exists(root))
            throw new IOException("安装验收目录必须是尚不存在的新目录。");
        Directory.CreateDirectory(root);
        ImageResourceBudgetConfigurator.Apply(ImageResourceBudget.Default);
        var source = Path.Combine(root, "source.png");
        using (var image = new MagickImage("plasma:fractal", 1280, 960))
            image.Write(source);

        var processor = new MagickImageProcessor(new AtomicFileWriter());
        var resolver = new OutputPathResolver();
        var results = new List<object>();
        foreach (var (format, extension) in new[]
        {
            (OutputImageFormat.Jpeg, ".jpg"), (OutputImageFormat.Webp, ".webp"),
            (OutputImageFormat.Png, ".png"), (OutputImageFormat.Tiff, ".tif"),
            (OutputImageFormat.Bmp, ".bmp")
        })
        {
            var request = ProcessingRequest.Default with
            {
                Output = ProcessingRequest.Default.Output with
                {
                    Format = format,
                    Mode = OutputMode.SpecificDirectory,
                    DirectoryPath = root
                },
                Resize = new ResizeOptions(true, 640, 480, true, false),
                Compression = ProcessingRequest.Default.Compression with
                {
                    Enabled = true,
                    TargetBytes = 3 * 1024 * 1024
                }
            };
            var target = resolver.Resolve(source, request.Output, extension);
            ImageProcessingResult result;
            try
            {
                result = await processor.ProcessAsync(source, target, request, CancellationToken.None);
            }
            finally
            {
                resolver.ReleaseReservation(target);
            }
            if (result.Status != ImageProcessingStatus.Completed)
                throw new InvalidDataException($"安装验收处理失败：{format}，{result.Message}");
            using var decoded = new MagickImage(target);
            if (decoded.Width != 640 || decoded.Height != 480 || Path.GetExtension(target) != extension)
                throw new InvalidDataException($"安装验收输出尺寸或格式不正确：{format}");
            results.Add(new { Format = format.ToString(), Bytes = new FileInfo(target).Length });
        }

        using var process = Process.GetCurrentProcess();
        process.Refresh();
        await File.WriteAllTextAsync(Path.Combine(root, "smoke.json"), JsonSerializer.Serialize(new
        {
            Success = true,
            process.PeakWorkingSet64,
            process.PrivateMemorySize64,
            Results = results
        }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
