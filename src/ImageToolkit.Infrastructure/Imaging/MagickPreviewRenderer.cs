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
        MagickImageMetadataReader.ReadHeader(sourcePath, _budget, "预览");
        using var sourceImage = new MagickImage(sourcePath);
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
            var sourceSize = new PixelSize((int)image.Width, (int)image.Height);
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
            image.Resize(new MagickGeometry(
                (uint)Math.Max(1, Math.Round(sourceSize.Width * inputScale)),
                (uint)Math.Max(1, Math.Round(sourceSize.Height * inputScale)))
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

            PixelSize CropSize()
            {
                var crop = MagickGeometryCalculator.CalculateCrop(
                    sourceSize, request.AspectRatio.RatioWidth,
                    request.AspectRatio.RatioHeight, request.AspectRatio.CropAnchor);
                return new PixelSize(crop.Width, crop.Height);
            }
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
