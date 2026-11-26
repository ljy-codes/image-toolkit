using ImageMagick;
using ImageToolkit.Domain.Enums;
using ImageToolkit.Domain.Interfaces;
using ImageToolkit.Domain.Models;
using ImageToolkit.Domain.Options;
using ImageToolkit.Infrastructure.Files;
using ImageToolkit.Infrastructure.Imaging;

namespace ImageToolkit.Infrastructure.Tests;

public sealed class MagickPreviewRendererTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "ImageToolkitTests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Jpeg_preview_uses_decoder_sampling_before_resizing()
    {
        Directory.CreateDirectory(_directory);
        var source = Path.Combine(_directory, "checkerboard.jpg");
        using (var fixture = new MagickImage("pattern:checkerboard",
                   new MagickReadSettings { Width = 2400, Height = 1600 }))
        {
            fixture.Format = MagickFormat.Jpeg;
            fixture.Quality = 92;
            fixture.Write(source);
        }

        Assert.InRange(new FileInfo(source).Length, 1, 314572800);
        var settings = new MagickReadSettings { Width = 600, Height = 400 };
        settings.SetDefine(MagickFormat.Jpeg, "size", "600x400");
        using var sampled = new MagickImage(source, settings);
        // Check the actual decoder output, before any Resize operation.
        Assert.Equal(600u, sampled.Width);
        Assert.Equal(400u, sampled.Height);

        var preview = await new MagickPreviewRenderer().RenderAsync(
            source, ProcessingRequest.Default, 600, 400, CancellationToken.None);
        using var decoded = new MagickImage(preview.Bytes);

        Assert.Equal(new PixelSize(600, 400), preview.Size);
        Assert.True(decoded.Compare(sampled, ErrorMetric.RootMeanSquared) < 0.001,
            "The preview must retain the sampled JPEG decoder output, not a resized full decode.");
    }

    [Theory]
    [InlineData(OrientationType.TopLeft, AspectRatioMode.Original, CropAnchor.Center)]
    [InlineData(OrientationType.RightTop, AspectRatioMode.Original, CropAnchor.Center)]
    [InlineData(OrientationType.LeftBottom, AspectRatioMode.Crop, CropAnchor.Left)]
    [InlineData(OrientationType.RightTop, AspectRatioMode.Crop, CropAnchor.Right)]
    [InlineData(OrientationType.TopLeft, AspectRatioMode.Crop, CropAnchor.Top)]
    [InlineData(OrientationType.TopLeft, AspectRatioMode.Crop, CropAnchor.Bottom)]
    [InlineData(OrientationType.TopRight, AspectRatioMode.Canvas, CropAnchor.Center)]
    [InlineData(OrientationType.RightTop, AspectRatioMode.Canvas, CropAnchor.Center)]
    public async Task Sampled_preview_keeps_final_orientation_crop_and_canvas(
        OrientationType orientation, AspectRatioMode aspectMode, CropAnchor anchor)
    {
        Directory.CreateDirectory(_directory);
        var source = Path.Combine(_directory, "gradient.jpg");
        using (var fixture = new MagickImage("gradient:red-blue",
                   new MagickReadSettings { Width = 1600, Height = 800 }))
        {
            fixture.Format = MagickFormat.Jpeg;
            fixture.Orientation = orientation;
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Orientation, (ushort)orientation);
            fixture.SetProfile(exif);
            fixture.Write(source);
        }

        Assert.InRange(new FileInfo(source).Length, 1, 314572800);
        var request = ProcessingRequest.Default with
        {
            AspectRatio = ProcessingRequest.Default.AspectRatio with
            {
                Mode = aspectMode, RatioWidth = 1, RatioHeight = 1, CropAnchor = anchor
            },
            Background = ProcessingRequest.Default.Background with { Mode = BackgroundMode.White },
            Output = ProcessingRequest.Default.Output with { Format = OutputImageFormat.Png }
        };
        var output = Path.Combine(_directory, "final.png");
        var result = await new MagickImageProcessor(new AtomicFileWriter())
            .ProcessAsync(source, output, request, CancellationToken.None);
        var preview = await new MagickPreviewRenderer()
            .RenderAsync(source, request, 320, 240, CancellationToken.None);

        Assert.Equal(ImageProcessingStatus.Completed, result.Status);
        Assert.InRange(new FileInfo(output).Length, 1, 314572800);
        using var final = new MagickImage(output);
        final.Resize(new MagickGeometry((uint)preview.Size.Width, (uint)preview.Size.Height)
        {
            IgnoreAspectRatio = true
        });
        using var decoded = new MagickImage(preview.Bytes);
        Assert.True(decoded.Compare(final, ErrorMetric.RootMeanSquared) < 0.04,
            "Orientation, crop position and canvas must agree with final processing.");
    }

    [Theory]
    [InlineData(12, 12000, 1, 1000)]
    [InlineData(12000, 12, 1400, 1)]
    [InlineData(40, 30, 40, 30)]
    public async Task Preview_bounds_extreme_aspect_ratios_without_enlarging_small_images(
        int width, int height, int expectedWidth, int expectedHeight)
    {
        var source = TestImages.CreateJpeg(_directory, width: (uint)width, height: (uint)height);
        Assert.InRange(new FileInfo(source).Length, 1, 314572800);

        var preview = await new MagickPreviewRenderer()
            .RenderAsync(source, ProcessingRequest.Default, 1400, 1000, CancellationToken.None);

        Assert.Equal(new PixelSize(expectedWidth, expectedHeight), preview.Size);
    }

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
