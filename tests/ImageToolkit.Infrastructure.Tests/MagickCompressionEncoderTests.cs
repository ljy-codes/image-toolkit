using ImageMagick;
using ImageToolkit.Domain.Enums;
using ImageToolkit.Domain.Models;
using ImageToolkit.Infrastructure.Imaging;

namespace ImageToolkit.Infrastructure.Tests;

public sealed class MagickCompressionEncoderTests
{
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

        var result = await new MagickCompressionEncoder()
            .EncodeAsync(image, format, request, CancellationToken.None);

        Assert.True(result.ReachedTarget);
        Assert.InRange(result.Bytes.LongLength, 1, request.Compression.TargetBytes);
        using var decoded = new MagickImage(result.Bytes);
        Assert.Equal(expectedFormat, decoded.Format);
        Assert.Equal(320u, decoded.Width);
        Assert.Equal(240u, decoded.Height);
        Assert.Equal(320u, image.Width);
    }

    [Fact]
    public void Quality_probe_returns_only_encoded_length()
    {
        using var image = new MagickImage(MagickColors.CornflowerBlue, 320, 240);
        var method = typeof(MagickCompressionEncoder).GetMethod(
            "CountEncodedBytes",
            System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Static);

        Assert.NotNull(method);
        var result = method.Invoke(
            null,
            [image, OutputImageFormat.Jpeg, 80, false]);

        Assert.IsType<long>(result);
        Assert.True((long)result > 0);
    }
}
