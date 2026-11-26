using ImageMagick;
using ImageToolkit.Domain.Enums;
using ImageToolkit.Infrastructure.Imaging;

namespace ImageToolkit.Infrastructure.Tests;

public sealed class MagickCompressionEncoderTests
{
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
