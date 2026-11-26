using ImageMagick;
using ImageToolkit.Domain.Interfaces;
using ImageToolkit.Domain.Models;
using ImageToolkit.Domain.Options;

namespace ImageToolkit.Infrastructure.Imaging;

public sealed class MagickImageMetadataReader : IImageMetadataReader
{
    private readonly ImageResourceBudget _budget;

    public MagickImageMetadataReader(
        ImageResourceBudget? budget = null)
    {
        _budget = budget ?? ImageResourceBudget.Default;
    }

    public Task<ImageFileInfo> ReadAsync(
        string sourcePath,
        CancellationToken cancellationToken) =>
        Task.Run(
            () => Read(sourcePath, cancellationToken),
            cancellationToken);

    private ImageFileInfo Read(
        string sourcePath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var info = new MagickImageInfo(sourcePath);
        _budget.ValidateDimensions(
            checked((int)info.Width),
            checked((int)info.Height),
            "读取");

        using var image = new MagickImage(sourcePath);
        cancellationToken.ThrowIfCancellationRequested();
        image.AutoOrient();
        _budget.ValidateDimensions(
            checked((int)image.Width),
            checked((int)image.Height),
            "读取");
        var file = new FileInfo(sourcePath);
        return new ImageFileInfo(
            file.FullName,
            file.Name,
            file.Extension,
            file.Length,
            new PixelSize((int)image.Width, (int)image.Height),
            image.HasAlpha);
    }
}
