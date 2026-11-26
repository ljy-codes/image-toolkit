using ImageMagick;
using ImageToolkit.Domain.Enums;
using ImageToolkit.Domain.Models;
using ImageToolkit.Infrastructure.Imaging;
using Xunit.Abstractions;

namespace ImageToolkit.Infrastructure.Tests;

public sealed class MagickCompressionEncoderTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Final_encoding_does_not_buffer_a_complete_bitmap_on_the_managed_heap()
    {
        using var image = new MagickImage(MagickColors.CornflowerBlue, 2560, 1600);
        var request = ProcessingRequest.Default with
        {
            Compression = ProcessingRequest.Default.Compression with { Enabled = false }
        };

        var before = GC.GetAllocatedBytesForCurrentThread();
        using var result = await new MagickCompressionEncoder()
            .EncodeAsync(image, OutputImageFormat.Bmp, request, CancellationToken.None);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        output.WriteLine($"FinalEncodingAllocatedBytes={allocated}; EncodedBytes={result.Length}");
        Assert.True(allocated < 4 * 1024 * 1024,
            $"Final BMP encoding allocated {allocated:N0} managed bytes for a 12 MiB payload.");
        Assert.True(result.Length >= 2560L * 1600 * 3);
    }

    [Theory]
    [InlineData(OutputImageFormat.Jpeg, MagickFormat.Jpeg)]
    [InlineData(OutputImageFormat.Webp, MagickFormat.WebP)]
    [InlineData(OutputImageFormat.Png, MagickFormat.Png)]
    public async Task Selected_encoding_decodes_and_reaches_a_reachable_target(
        OutputImageFormat format, MagickFormat expectedFormat)
    {
        using var image = new MagickImage("plasma:fractal", 320, 240);
        var request = ProcessingRequest.Default with
        {
            Compression = ProcessingRequest.Default.Compression with
            {
                Enabled = true,
                TargetBytes = 1_000_000
            }
        };

        using var result = await new MagickCompressionEncoder()
            .EncodeAsync(image, format, request, CancellationToken.None);

        Assert.True(result.ReachedTarget);
        Assert.True(result.HasContent);
        Assert.InRange(result.Length, 1, request.Compression.TargetBytes);
        using var content = new MemoryStream();
        await result.CopyToAsync(content, CancellationToken.None);
        Assert.Equal(result.Length, content.Length);
        content.Position = 0;
        using var decoded = new MagickImage(content);
        Assert.Equal(expectedFormat, decoded.Format);
        Assert.Equal(320u, decoded.Width);
        Assert.Equal(240u, decoded.Height);
        Assert.Equal(320u, image.Width);
    }

    [Theory]
    [InlineData(OutputImageFormat.Jpeg, false)]
    [InlineData(OutputImageFormat.Webp, false)]
    [InlineData(OutputImageFormat.Png, false)]
    [InlineData(OutputImageFormat.Png, true)]
    [InlineData(OutputImageFormat.Bmp, false)]
    public async Task Unmet_result_reports_actual_candidate_length_without_output_content(
        OutputImageFormat format, bool quantize)
    {
        using var image = new MagickImage("plasma:fractal", 160, 120);
        using var candidate = new MagickImage(image);
        var request = ProcessingRequest.Default with
        {
            Compression = ProcessingRequest.Default.Compression with
            {
                TargetBytes = 1, AllowAutomaticResize = false,
                AllowPngQuantization = quantize
            }
        };
        using var result = await new MagickCompressionEncoder()
            .EncodeAsync(image, format, request, CancellationToken.None);
        candidate.Format = format switch
        {
            OutputImageFormat.Jpeg => MagickFormat.Jpeg,
            OutputImageFormat.Webp => MagickFormat.WebP,
            OutputImageFormat.Png => MagickFormat.Png,
            _ => MagickFormat.Bmp
        };
        if (result.Quality is { } quality) candidate.Quality = (uint)quality;
        if (result.UsedPngQuantization)
            candidate.Quantize(new QuantizeSettings { Colors = 256, DitherMethod = DitherMethod.Riemersma });
        using var expected = new MemoryStream();
        candidate.Write(expected);

        Assert.False(result.ReachedTarget);
        Assert.False(result.HasContent);
        Assert.Equal(expected.Length, result.Length);
        using var destination = new MemoryStream();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            result.CopyToAsync(destination, CancellationToken.None));
        Assert.Equal(0, destination.Length);
    }

    [Fact]
    public async Task Owned_content_rejects_cancelled_copy_and_copy_after_disposal()
    {
        using var image = new MagickImage(MagickColors.Blue, 80, 60);
        using var result = await new MagickCompressionEncoder()
            .EncodeAsync(image, OutputImageFormat.Jpeg, ProcessingRequest.Default, CancellationToken.None);
        using var destination = new MemoryStream();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => result.CopyToAsync(destination, cancellation.Token));
        Assert.Equal(0, destination.Length);
        result.Dispose();
        Assert.False(result.HasContent);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => result.CopyToAsync(destination, CancellationToken.None));
    }

    [Theory]
    [InlineData(OutputImageFormat.Jpeg, MagickFormat.Jpeg)]
    [InlineData(OutputImageFormat.Webp, MagickFormat.WebP)]
    [InlineData(OutputImageFormat.Png, MagickFormat.Png)]
    public async Task Automatic_resize_produces_a_complete_file_with_the_selected_length(
        OutputImageFormat format, MagickFormat magickFormat)
    {
        using var image = new MagickImage("plasma:fractal", 320, 240);
        using var minimumQualityImage = new MagickImage(image);
        minimumQualityImage.Format = magickFormat;
        minimumQualityImage.Quality = 45;
        using var initial = new MemoryStream();
        minimumQualityImage.Write(initial);
        var request = ProcessingRequest.Default with
        {
            Compression = ProcessingRequest.Default.Compression with
            {
                TargetBytes = initial.Length / 2, AllowAutomaticResize = true,
                MinimumShortEdge = 1, MinimumScaleRatio = 0.25
            }
        };

        using var result = await new MagickCompressionEncoder()
            .EncodeAsync(image, format, request, CancellationToken.None);
        using var content = new MemoryStream();
        await result.CopyToAsync(content, CancellationToken.None);
        content.Position = 0;
        using var decoded = new MagickImage(content);

        Assert.True(result.ReachedTarget);
        Assert.True(result.UsedAutomaticResize);
        Assert.Equal(result.Length, content.Length);
        Assert.InRange(result.Length, 1, request.Compression.TargetBytes);
        Assert.Equal((uint)result.FinalSize.Width, decoded.Width);
        Assert.Equal((uint)result.FinalSize.Height, decoded.Height);
        Assert.Equal(magickFormat, decoded.Format);
    }
}
