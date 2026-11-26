using ImageMagick;
using System.Diagnostics;
using ImageToolkit.Domain.Enums;
using ImageToolkit.Domain.Interfaces;
using ImageToolkit.Domain.Models;
using ImageToolkit.Domain.Options;

namespace ImageToolkit.Infrastructure.Imaging;

public sealed class MagickImageProcessor : IImageProcessor
{
    private readonly IAtomicFileWriter _fileWriter;
    private readonly IBackgroundRemovalEngine? _backgroundRemovalEngine;
    private readonly MagickMetadataProcessor _metadata = new();
    private readonly MagickCompressionEncoder _encoder;
    private readonly ImageResourceBudget _budget;

    public MagickImageProcessor(
        IAtomicFileWriter fileWriter,
        IBackgroundRemovalEngine? backgroundRemovalEngine = null,
        ImageResourceBudget? budget = null)
    {
        _fileWriter = fileWriter ?? throw new ArgumentNullException(nameof(fileWriter));
        _backgroundRemovalEngine = backgroundRemovalEngine;
        _budget = budget ?? ImageResourceBudget.Default;
        _encoder = new MagickCompressionEncoder(_budget);
    }

    public async Task<ImageProcessingResult> ProcessAsync(
        string sourcePath,
        string outputPath,
        ProcessingRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        EnsureOverwriteIsSafe(sourcePath, request);
        MagickImageMetadataReader.ReadHeader(sourcePath, _budget, "处理");
        var stageStarted = Stopwatch.GetTimestamp();
        using var sourceImage = new MagickImage(sourcePath);
        _metadata.ApplyInputOrientation(sourceImage);
        ValidateDimensions(sourceImage, "处理");
        Trace.WriteLine($"image.stage=decode duration.ms={Stopwatch.GetElapsedTime(stageStarted).TotalMilliseconds:F1}");
        MagickImage? aiImage = null;
        var image = sourceImage;
        if (request.AiBackgroundRemoval.Mode != BackgroundRemovalMode.Disabled)
        {
            aiImage = await RemoveBackgroundAsync(
                sourceImage,
                request.AiBackgroundRemoval.Mode,
                cancellationToken).ConfigureAwait(false);
            sourceImage.Dispose();
            image = aiImage;
        }

        try
        {
            ApplyAspectRatio(image, request.AspectRatio, request.Background, _budget);
            ApplyResize(image, request.Resize, _budget);
            ValidateDimensions(image, "处理");

            var format = request.Output.Format == OutputImageFormat.Original
                ? ResolveFormat(outputPath)
                : request.Output.Format;
            ResolveTransparency(image, format, request.Background);
            _metadata.ApplyOutputMetadata(image, request.Metadata);
            stageStarted = Stopwatch.GetTimestamp();
            using var encoded = await _encoder.EncodeAsync(
                image,
                format,
                request,
                cancellationToken).ConfigureAwait(false);
            Trace.WriteLine($"image.stage=encode duration.ms={Stopwatch.GetElapsedTime(stageStarted).TotalMilliseconds:F1}");
            // Full output decoding remains the corruption check. Release the
            // source pixel cache first so validation cannot double its peak.
            image.Dispose();

            if (!encoded.ReachedTarget)
            {
                var targetText = FormatFileSize(request.Compression.TargetBytes);
                var bestText = FormatFileSize(encoded.Length);
                var message =
                    $"未达到目标大小。目标为 {targetText}，最低可达 {bestText}。本次未生成输出文件，原图保持不变。";
                return ImageProcessingResult.Unmet(
                    sourcePath,
                    encoded.Length,
                    encoded.FinalSize,
                    message,
                    new ProcessingDiagnostic(
                        "压缩",
                        message,
                        "编码搜索已达到当前允许的画质、尺寸或格式下限。",
                        request.Compression.TargetBytes,
                        encoded.Length,
                        BuildCompressionSuggestions(format, request)),
                    encoded.Quality,
                    encoded.UsedAutomaticResize,
                    encoded.UsedPngQuantization);
            }

            Func<Stream, Task> write = stream =>
                encoded.CopyToAsync(stream, cancellationToken);
            Func<string, Task<bool>> validate = path =>
                ValidateOutputAsync(path, encoded, format, cancellationToken);

            if (request.Output.Mode == OutputMode.OverwriteOriginal)
            {
                await _fileWriter.ReplaceAsync(
                    outputPath,
                    write,
                    validate,
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _fileWriter.WriteNewAsync(
                    outputPath,
                    write,
                    validate,
                    cancellationToken).ConfigureAwait(false);
            }

            return ImageProcessingResult.Completed(
                sourcePath,
                outputPath,
                encoded.Length,
                encoded.FinalSize,
                encoded.Quality,
                encoded.UsedAutomaticResize,
                encoded.UsedPngQuantization);
        }
        finally
        {
            aiImage?.Dispose();
        }
    }

    private async Task<MagickImage> RemoveBackgroundAsync(
        MagickImage image,
        BackgroundRemovalMode mode,
        CancellationToken cancellationToken)
    {
        if (_backgroundRemovalEngine is null)
        {
            throw new InvalidOperationException(
                "AI 抠图组件未加载，请重新安装应用或关闭 AI 抠图。");
        }

        using var input = TemporaryImageStream.Create();
        image.Format = MagickFormat.Png;
        image.Write(input);
        // The engine can wait for its session lease. Do not hold source pixels
        // while it waits or decodes the already serialized input.
        image.Dispose();
        cancellationToken.ThrowIfCancellationRequested();
        input.Position = 0;
        using var output = TemporaryImageStream.Create();
        try
        {
            await _backgroundRemovalEngine.RemoveBackgroundAsync(
                    input,
                    output,
                    mode,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw CreateAiException(exception);
        }

        output.Position = 0;
        try
        {
            return new MagickImage(output);
        }
        catch (Exception exception)
        {
            throw CreateAiException(exception);
        }
    }

    private static ImageProcessingStageException CreateAiException(
        Exception exception) => AiFailureDiagnostics.CreateException(exception);

    private void ValidateDimensions(
        MagickImage image,
        string operation) =>
        _budget.ValidateDimensions(
            checked((int)image.Width),
            checked((int)image.Height),
            operation);

    private static IReadOnlyList<string> BuildCompressionSuggestions(
        OutputImageFormat format,
        ProcessingRequest request)
    {
        var suggestions = new List<string>();
        if (!request.Compression.AllowAutomaticResize)
        {
            suggestions.Add("允许自动缩小图片尺寸。");
        }

        if (format == OutputImageFormat.Png &&
            !request.Compression.AllowPngQuantization)
        {
            suggestions.Add("启用 PNG 颜色量化。");
        }

        if (format is OutputImageFormat.Png or OutputImageFormat.Bmp or OutputImageFormat.Tiff)
        {
            suggestions.Add("转换为 JPEG 或 WebP。");
        }

        if (suggestions.Count == 0)
        {
            suggestions.Add("提高目标文件大小，或手动降低输出尺寸。");
        }

        return suggestions;
    }

    private static string FormatFileSize(long bytes) =>
        bytes >= 1024 * 1024
            ? $"{bytes / 1024d / 1024d:F2} MB"
            : $"{Math.Max(1, bytes / 1024d):F0} KB";

    private static void EnsureOverwriteIsSafe(
        string sourcePath,
        ProcessingRequest request)
    {
        if (request.Output.Mode != OutputMode.OverwriteOriginal ||
            ResolveFormat(sourcePath) != OutputImageFormat.Tiff)
        {
            return;
        }

        using var images = new MagickImageCollection();
        images.Ping(sourcePath);
        if (images.Count > 1)
        {
            throw new InvalidOperationException(
                "多页 TIFF 不支持覆盖原文件，请改用新文件输出。");
        }
    }

    internal static void ApplyAspectRatio(
        MagickImage image,
        AspectRatioOptions options,
        BackgroundOptions background,
        ImageResourceBudget? budget = null)
    {
        if (options.Mode == AspectRatioMode.Original)
        {
            return;
        }

        var source = new PixelSize((int)image.Width, (int)image.Height);
        if (options.Mode == AspectRatioMode.Crop)
        {
            var crop = MagickGeometryCalculator.CalculateCrop(
                source,
                options.RatioWidth,
                options.RatioHeight,
                options.CropAnchor);
            (budget ?? ImageResourceBudget.Default).ValidateDimensions(
                crop.Width, crop.Height, "裁切");
            // Crop coordinates refer to the oriented pixels, not an EXIF transform's virtual page.
            image.ResetPage();
            image.Crop(new MagickGeometry(
                crop.X,
                crop.Y,
                (uint)crop.Width,
                (uint)crop.Height));
            image.ResetPage();
            return;
        }

        var canvas = MagickGeometryCalculator.CalculateCanvas(
            source,
            options.RatioWidth,
            options.RatioHeight);
        (budget ?? ImageResourceBudget.Default).ValidateDimensions(
            canvas.Width, canvas.Height, "画布");
        image.Extent(
            (uint)canvas.Width,
            (uint)canvas.Height,
            Gravity.Center,
            ResolveBackgroundColor(background));
    }

    internal static void ApplyResize(
        MagickImage image, ResizeOptions options, ImageResourceBudget? budget = null)
    {
        var current = new PixelSize((int)image.Width, (int)image.Height);
        var target = MagickGeometryCalculator.CalculateResize(current, options);
        (budget ?? ImageResourceBudget.Default).ValidateDimensions(
            target.Width, target.Height, "缩放");
        if (target != current)
        {
            image.Resize(new MagickGeometry((uint)target.Width, (uint)target.Height)
            {
                IgnoreAspectRatio = true
            });
        }
    }

    private static void ResolveTransparency(
        MagickImage image,
        OutputImageFormat format,
        BackgroundOptions background)
    {
        if (!image.HasAlpha)
        {
            return;
        }

        var usesSolidBackground = background.Mode is
            BackgroundMode.White or
            BackgroundMode.Black or
            BackgroundMode.Custom;
        if (!usesSolidBackground && format != OutputImageFormat.Jpeg)
        {
            return;
        }

        image.BackgroundColor = ResolveBackgroundColor(background);
        image.Alpha(AlphaOption.Remove);
    }

    private static MagickColor ResolveBackgroundColor(BackgroundOptions options) =>
        options.Mode switch
        {
            BackgroundMode.Black => MagickColors.Black,
            BackgroundMode.Transparent => MagickColors.Transparent,
            BackgroundMode.Custom => new MagickColor(options.CustomColor),
            _ => MagickColors.White
        };

    private static OutputImageFormat ResolveFormat(string outputPath) =>
        Path.GetExtension(outputPath).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => OutputImageFormat.Jpeg,
            ".png" => OutputImageFormat.Png,
            ".webp" => OutputImageFormat.Webp,
            ".bmp" => OutputImageFormat.Bmp,
            ".tif" or ".tiff" => OutputImageFormat.Tiff,
            _ => throw new NotSupportedException("不支持所选输出格式。")
        };

    private static Task<bool> ValidateOutputAsync(
        string path,
        EncodedImageData expected,
        OutputImageFormat format,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(path) || new FileInfo(path).Length != expected.Length ||
            expected.Length == 0)
        {
            return Task.FromResult(false);
        }

        try
        {
            using var image = new MagickImage(path);
            cancellationToken.ThrowIfCancellationRequested();
            var expectedFormat = format switch
            {
                OutputImageFormat.Jpeg => MagickFormat.Jpeg,
                OutputImageFormat.Png => MagickFormat.Png,
                OutputImageFormat.Webp => MagickFormat.WebP,
                OutputImageFormat.Bmp => MagickFormat.Bmp,
                OutputImageFormat.Tiff => MagickFormat.Tiff,
                _ => MagickFormat.Unknown
            };
            return Task.FromResult(
                image.Width == expected.FinalSize.Width &&
                image.Height == expected.FinalSize.Height &&
                image.Format == expectedFormat);
        }
        catch (MagickException)
        {
            return Task.FromResult(false);
        }
    }
}
