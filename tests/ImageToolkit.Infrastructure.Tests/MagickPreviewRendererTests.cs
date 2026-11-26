using ImageMagick;
using ImageToolkit.Domain.Enums;
using ImageToolkit.Domain.Interfaces;
using ImageToolkit.Domain.Models;
using ImageToolkit.Infrastructure.Imaging;

namespace ImageToolkit.Infrastructure.Tests;

public sealed class MagickPreviewRendererTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "ImageToolkitTests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Ai_enabled_preview_uses_background_removal_engine()
    {
        var source = TestImages.CreateJpeg(
            _directory,
            width: 640,
            height: 480);
        var engine = new RecordingBackgroundRemovalEngine();
        var renderer = new MagickPreviewRenderer(engine);
        var request = ProcessingRequest.Default with
        {
            AiBackgroundRemoval = ProcessingRequest.Default.AiBackgroundRemoval with
            {
                Mode = BackgroundRemovalMode.Portrait
            }
        };

        var preview = await renderer.RenderAsync(
            source,
            request,
            320,
            240,
            CancellationToken.None);

        Assert.Equal(1, engine.CallCount);
        Assert.Equal(BackgroundRemovalMode.Portrait, engine.LastMode);
        Assert.Equal(new PixelSize(320, 240), engine.LastInputSize);
        Assert.Equal(new PixelSize(320, 240), preview.Size);
        using var image = new MagickImage(preview.Bytes);
        Assert.Equal(MagickFormat.Png, image.Format);
    }

    [Fact]
    public async Task Canvas_background_is_applied_after_ai_like_final_processing()
    {
        var source = TestImages.CreateJpeg(_directory, width: 640, height: 640);
        var request = ProcessingRequest.Default with
        {
            AiBackgroundRemoval = ProcessingRequest.Default.AiBackgroundRemoval with
            {
                Mode = BackgroundRemovalMode.Portrait
            },
            AspectRatio = ProcessingRequest.Default.AspectRatio with
            {
                Mode = AspectRatioMode.Canvas, RatioWidth = 4, RatioHeight = 3
            },
            Background = ProcessingRequest.Default.Background with { Mode = BackgroundMode.White }
        };
        var preview = await new MagickPreviewRenderer(new TransparentEngine())
            .RenderAsync(source, request, 320, 240, CancellationToken.None);
        using var decoded = new MagickImage(preview.Bytes);
        var rgba = decoded.GetPixels().ToByteArray(PixelMapping.RGBA)!;
        Assert.Equal(new PixelSize(320, 240), preview.Size);
        Assert.Equal(255, rgba[3]);
        Assert.Equal(255, rgba[(120 * 320 + 160) * 4 + 3]);
    }

    private sealed class TransparentEngine : IBackgroundRemovalEngine
    {
        public Task RemoveBackgroundAsync(Stream input, Stream output,
            BackgroundRemovalMode mode, CancellationToken cancellationToken)
        {
            var info = new MagickImageInfo(input);
            using var image = new MagickImage(MagickColors.Transparent, info.Width, info.Height);
            image.Format = MagickFormat.Png;
            image.Write(output);
            return Task.CompletedTask;
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, true);
        }
    }

    private sealed class RecordingBackgroundRemovalEngine :
        IBackgroundRemovalEngine
    {
        public int CallCount { get; private set; }

        public BackgroundRemovalMode LastMode { get; private set; }

        public PixelSize LastInputSize { get; private set; }

        public async Task RemoveBackgroundAsync(
            Stream input,
            Stream output,
            BackgroundRemovalMode mode,
            CancellationToken cancellationToken)
        {
            CallCount++;
            LastMode = mode;
            using var image = new MagickImage(input);
            LastInputSize = new PixelSize(
                (int)image.Width,
                (int)image.Height);
            input.Position = 0;
            await input.CopyToAsync(output, cancellationToken);
        }
    }
}
