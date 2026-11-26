using ImageMagick;
using ImageToolkit.Domain.Enums;
using ImageToolkit.Domain.Interfaces;
using ImageToolkit.Domain.Models;
using ImageToolkit.Domain.Options;

namespace ImageToolkit.Infrastructure.Imaging;

public sealed class MagickPreviewRenderer : IImagePreviewRenderer
{
    private readonly IBackgroundRemovalEngine? _backgroundRemovalEngine;
    private readonly MagickMetadataProcessor _metadata = new();
    private readonly ImageResourceBudget _budget;

    public MagickPreviewRenderer(
        IBackgroundRemovalEngine? backgroundRemovalEngine = null,
        ImageResourceBudget? budget = null)
    {
        _backgroundRemovalEngine = backgroundRemovalEngine;
        _budget = budget ?? ImageResourceBudget.Default;
        ImageResourceBudgetConfigurator.EnsureInitialized(_budget);
    }

    public async Task<PreviewImage> RenderAsync(
        string sourcePath,
        ProcessingRequest request,
        int maximumWidth,
        int maximumHeight,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumHeight);
        cancellationToken.ThrowIfCancellationRequested();
        var (sourceSize, sourceFormat, swapsAxes) = ReadSourceHeader(sourcePath);
        var aspectSize = request.AspectRatio.Mode switch
        {
            AspectRatioMode.Canvas => MagickGeometryCalculator.CalculateCanvas(
                sourceSize, request.AspectRatio.RatioWidth, request.AspectRatio.RatioHeight),
            AspectRatioMode.Crop => CropSize(),
            _ => sourceSize
        };
        _budget.ValidateDimensions(aspectSize.Width, aspectSize.Height, "预览画布");
        var target = MagickGeometryCalculator.CalculateResize(aspectSize, request.Resize);
        _budget.ValidateDimensions(target.Width, target.Height, "预览缩放");
        var scale = Math.Min(1d, Math.Min(
            maximumWidth / (double)target.Width, maximumHeight / (double)target.Height));
        var previewWidth = Math.Max(1, (int)Math.Round(target.Width * scale));
        var previewHeight = Math.Max(1, (int)Math.Round(target.Height * scale));
        var inputScale = Math.Min(1d, Math.Max(
            previewWidth / (double)aspectSize.Width,
            previewHeight / (double)aspectSize.Height));
        var inputWidth = Math.Max(1, (int)Math.Round(sourceSize.Width * inputScale));
        var inputHeight = Math.Max(1, (int)Math.Round(sourceSize.Height * inputScale));
        var readSettings = new MagickReadSettings();
        if (sourceFormat == MagickFormat.Jpeg)
        {
            // jpeg:size is a decoder hint with discrete sampling sizes, not an exact resize.
            // Pass dimensions before EXIF rotation; keep profiles for AutoOrient below.
            var readWidth = (uint)(swapsAxes ? inputHeight : inputWidth);
            var readHeight = (uint)(swapsAxes ? inputWidth : inputHeight);
            readSettings.Width = readWidth;
            readSettings.Height = readHeight;
            readSettings.SetDefine(MagickFormat.Jpeg, "size",
                FormattableString.Invariant($"{readWidth}x{readHeight}"));
        }

        // Other formats can still require a full decode. Do not assume read dimensions
        // provide decoder sampling for PNG, TIFF, BMP, etc.
        cancellationToken.ThrowIfCancellationRequested();
        using var sourceImage = new MagickImage(sourcePath, readSettings);
        cancellationToken.ThrowIfCancellationRequested();
        _metadata.ApplyInputOrientation(sourceImage);
        _budget.ValidateDimensions(
            checked((int)sourceImage.Width),
            checked((int)sourceImage.Height),
            "预览");
        MagickImage? aiImage = null;
        var image = sourceImage;

        try
        {
            image.Resize(new MagickGeometry((uint)inputWidth, (uint)inputHeight)
            {
                IgnoreAspectRatio = true
            });
            cancellationToken.ThrowIfCancellationRequested();
            if (request.AiBackgroundRemoval.Mode != BackgroundRemovalMode.Disabled)
            {
                aiImage = await RemoveBackgroundAsync(
                    image,
                    request.AiBackgroundRemoval.Mode,
                    cancellationToken).ConfigureAwait(false);
                sourceImage.Dispose();
                image = aiImage;
            }

            // Padding stays after AI so its configured background is preserved.
            MagickImageProcessor.ApplyAspectRatio(
                image, request.AspectRatio, request.Background, _budget);
            image.Resize(new MagickGeometry((uint)previewWidth, (uint)previewHeight)
            {
                IgnoreAspectRatio = true
            });
            cancellationToken.ThrowIfCancellationRequested();
            image.Format = MagickFormat.Png;
            using var stream = new MemoryStream();
            image.Write(stream);
            cancellationToken.ThrowIfCancellationRequested();
            return new PreviewImage(
                stream.ToArray(),
                new PixelSize((int)image.Width, (int)image.Height));
        }
        finally
        {
            aiImage?.Dispose();
        }

        PixelSize CropSize()
        {
            var crop = MagickGeometryCalculator.CalculateCrop(
                sourceSize, request.AspectRatio.RatioWidth,
                request.AspectRatio.RatioHeight, request.AspectRatio.CropAnchor);
            return new PixelSize(crop.Width, crop.Height);
        }
    }

    private (PixelSize Size, MagickFormat Format, bool SwapsAxes) ReadSourceHeader(string path)
    {
        if (new FileInfo(path).Length > 314572800)
        {
            throw new InvalidDataException("预览文件超过 300 MiB 限制。");
        }

        using var header = new MagickImage();
        header.Ping(path);
        var swapsAxes = header.Orientation is
            OrientationType.LeftTop or OrientationType.RightTop or
            OrientationType.RightBottom or OrientationType.LeftBottom;
        var width = checked((int)(swapsAxes ? header.Height : header.Width));
        var height = checked((int)(swapsAxes ? header.Width : header.Height));
        _budget.ValidateDimensions(width, height, "预览");
        return (new PixelSize(width, height), header.Format, swapsAxes);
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
        input.Position = 0;
        using var output = TemporaryImageStream.Create();
        await _backgroundRemovalEngine.RemoveBackgroundAsync(
                input,
                output,
                mode,
                cancellationToken)
            .ConfigureAwait(false);
        output.Position = 0;
        return new MagickImage(output);
    }
}
