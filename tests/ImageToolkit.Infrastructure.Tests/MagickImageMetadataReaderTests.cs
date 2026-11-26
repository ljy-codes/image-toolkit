using ImageMagick;
using ImageToolkit.Domain.Models;
using ImageToolkit.Domain.Options;
using ImageToolkit.Infrastructure.Imaging;

namespace ImageToolkit.Infrastructure.Tests;

public sealed class MagickImageMetadataReaderTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(
            Path.GetTempPath(),
            "ImageToolkitTests",
            Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Rejects_oversized_image_before_full_decode()
    {
        var source = TestImages.CreateJpeg(
            _directory,
            width: 101,
            height: 10);
        var budget = ImageResourceBudget.Default with
        {
            MaxPixels = 1_000
        };

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => new MagickImageMetadataReader(budget)
                .ReadAsync(source, CancellationToken.None));

        Assert.Contains("像素数", exception.Message);
        Assert.Contains("1,010", exception.Message);
    }

    [Fact]
    public async Task Reports_oriented_dimensions_after_budget_validation()
    {
        var source = TestImages.CreateJpeg(
            _directory,
            width: 400,
            height: 200,
            orientation: OrientationType.RightTop);
        var reader = new MagickImageMetadataReader(
            ImageResourceBudget.Default with
            {
                MaxWidth = 250,
                MaxHeight = 450,
                MaxPixels = 100_000
            });

        var info = await reader.ReadAsync(source, CancellationToken.None);

        Assert.Equal(new PixelSize(200, 400), info.PixelSize);
    }

    [Fact]
    public async Task Header_read_preserves_alpha_information()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "alpha.png");
        using (var image = new MagickImage(MagickColors.Transparent, 40, 30))
        {
            image.Write(path);
        }

        var info = await new MagickImageMetadataReader()
            .ReadAsync(path, CancellationToken.None);

        Assert.True(info.HasAlpha);
        Assert.Equal(new PixelSize(40, 30), info.PixelSize);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
