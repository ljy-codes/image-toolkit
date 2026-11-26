using System.Windows.Media.Imaging;
using ImageMagick;
using ImageToolkit.App.ViewModels;
using ImageToolkit.Application.Preview;
using ImageToolkit.Domain.Models;
using ImageToolkit.Infrastructure.Imaging;

namespace ImageToolkit.App.Tests;

public sealed class PreviewViewModelTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "ImageToolkitPreviewTests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Tall_original_and_processed_bitmaps_stay_within_preview_bounds()
    {
        var viewModel = await RenderAsync(140, 1200);

        AssertBounded(Assert.IsType<BitmapImage>(viewModel.OriginalImage));
        AssertBounded(Assert.IsType<BitmapImage>(viewModel.ProcessedImage));
    }

    [Fact]
    public async Task Small_original_and_processed_bitmaps_are_not_enlarged()
    {
        var viewModel = await RenderAsync(40, 30);

        foreach (var source in new[] { viewModel.OriginalImage, viewModel.ProcessedImage })
        {
            var bitmap = Assert.IsType<BitmapImage>(source);
            Assert.Equal(40, bitmap.PixelWidth);
            Assert.Equal(30, bitmap.PixelHeight);
            Assert.True(bitmap.IsFrozen);
        }
    }

    [Theory]
    [InlineData(12, 12000)]
    [InlineData(12000, 12)]
    [InlineData(1401, 1001)]
    public async Task Extreme_aspect_ratios_and_boundary_rounding_keep_total_pixels_bounded(
        int width, int height)
    {
        var viewModel = await RenderAsync(width, height);

        AssertBounded(Assert.IsType<BitmapImage>(viewModel.OriginalImage));
        AssertBounded(Assert.IsType<BitmapImage>(viewModel.ProcessedImage));
    }

    [Fact]
    public async Task Frozen_bitmaps_release_the_source_file()
    {
        var viewModel = await RenderAsync(400, 300);
        Assert.IsType<BitmapImage>(viewModel.OriginalImage);

        using var exclusive = new FileStream(
            Path.Combine(_directory, "source.jpg"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.True(exclusive.Length > 0);
    }

    [Fact]
    public async Task Replaced_and_cleared_bitmaps_can_be_collected()
    {
        var previous = await RenderReplaceAndClearAsync();
        for (var attempt = 0; attempt < 3 && previous.Any(reference => reference.IsAlive); attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(10);
        }

        Assert.All(previous, reference => Assert.False(reference.IsAlive));
    }

    private async Task<WeakReference[]> RenderReplaceAndClearAsync()
    {
        var viewModel = await RenderAsync(400, 300);
        var previous = new[]
        {
            new WeakReference(viewModel.OriginalImage),
            new WeakReference(viewModel.ProcessedImage)
        };
        await viewModel.UpdateAsync(Path.Combine(_directory, "source.jpg"),
            ProcessingRequest.Default, CancellationToken.None);
        viewModel.Clear();
        Assert.Null(viewModel.OriginalImage);
        Assert.Null(viewModel.ProcessedImage);
        return previous;
    }

    private async Task<PreviewViewModel> RenderAsync(int width, int height)
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "source.jpg");
        using (var image = new MagickImage(MagickColors.CornflowerBlue, (uint)width, (uint)height))
        {
            image.Format = MagickFormat.Jpeg;
            image.Write(path);
        }

        Assert.InRange(new FileInfo(path).Length, 1, 314572800);
        using var useCase = new BuildPreviewUseCase(new MagickPreviewRenderer());
        var viewModel = new PreviewViewModel(useCase);
        await viewModel.UpdateAsync(path, ProcessingRequest.Default, CancellationToken.None);
        Assert.False(viewModel.IsLoading);
        Assert.DoesNotContain("失败", viewModel.Caption);
        return viewModel;
    }

    private static void AssertBounded(BitmapImage bitmap)
    {
        Assert.InRange(bitmap.PixelWidth, 1, 1400);
        Assert.InRange(bitmap.PixelHeight, 1, 1000);
        Assert.InRange((long)bitmap.PixelWidth * bitmap.PixelHeight, 1, 1400L * 1000);
        Assert.True(bitmap.IsFrozen);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, true);
        }
    }
}
